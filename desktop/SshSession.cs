using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal sealed class SshTarget
    {
        public string Host { get; private set; }
        public int Port { get; private set; }
        public string User { get; private set; }
        public string Identity { get; private set; }
        public string Display { get { return User + "@" + (Host.Contains(":") ? "[" + Host + "]" : Host) + ":" + Port; } }

        public static SshTarget Parse(string host, string port, string user, string identity)
        {
            host = host.Trim().TrimEnd('.');
            if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
                host = host.Substring(1, host.Length - 2);
            IPAddress address;
            if (host.Contains(":") && IPAddress.TryParse(host, out address))
                host = address.ToString();
            else
            {
                try { host = new IdnMapping().GetAscii(host).ToLowerInvariant(); }
                catch (ArgumentException) { throw new FormatException("请输入有效的路由器 IP 地址或主机名。"); }
                if (host.Length > 253 || !host.Split('.').All(label =>
                    Regex.IsMatch(label, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")))
                    throw new FormatException("请输入有效的路由器 IP 地址或主机名。");
            }
            int number;
            if (!Int32.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number) || number < 1 || number > 65535)
                throw new FormatException("端口应在 1 到 65535 之间。");
            user = user.Trim();
            if (!Regex.IsMatch(user, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,63}\z"))
                throw new FormatException("请输入设备允许 SSH 登录的用户名。");
            return new SshTarget { Host = host, Port = number, User = user, Identity = identity };
        }
    }

    internal sealed class SshShellDirectory
    {
        // Field 22 follows the parenthesized process name, which may itself contain spaces or parentheses.
        public const string ReadStartTime = "rfi_start() { IFS= read -r record < \"$1/stat\" || return 1; " +
            "record=${record##*) }; set -f; set -- $record; printf '%s' \"${20}\"; }; ";
        public readonly string Pid;
        public readonly string StartTime;

        private SshShellDirectory(string pid, string startTime)
        {
            Pid = pid;
            StartTime = startTime;
        }

        public static SshShellDirectory Parse(string value)
        {
            var fields = value.Trim().Split(' ');
            int pid;
            ulong start;
            return fields.Length == 2 && Int32.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out pid) &&
                pid > 0 && UInt64.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out start)
                ? new SshShellDirectory(fields[0], fields[1]) : null;
        }
    }

    internal sealed class SshTransientConnectionException : IOException
    {
        public SshTransientConnectionException(string message) : base(message) { }
    }

    internal sealed class SshSession : IDisposable
    {
        internal const int ConnectTimeoutSeconds = 15;
        private const string PipeEnvironment = "ROUTER_FIRMWARE_SSH_PIPE";
        private const int DirectInputLimit = 512;
        private const string CommonOptions = "-F none -o GlobalKnownHostsFile=none -o UpdateHostKeys=no -o CheckHostIP=no";
        // Redirected OpenSSH streams may allocate a PTY with zero dimensions. Some stty variants
        // fail without printing a size in that case.
        private const string TerminalSizeSetup = "if [ -t 0 ] && command -v stty >/dev/null 2>&1; then " +
            "case \"$(stty size 2>/dev/null)\" in ''|'0 '*|*' 0') stty rows 24 cols 80 2>/dev/null ;; esac; fi; ";
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly SemaphoreSlim input = new SemaphoreSlim(1, 1);
        private readonly string pipeName = "RouterFirmwareSsh." + Guid.NewGuid().ToString("N");
        private readonly string marker = "ROUTER_SSH_READY_" + Guid.NewGuid().ToString("N");
        private readonly SshTarget target;
        private readonly string directory;
        private readonly bool ownsHostKeys;
        private Process process;
        private SshScript pendingScript;
        private bool disposed;

        public SshSession(SshTarget target, string directory = null) : this(target, directory, null) { }

        internal SshSession(SshTarget target, string directory, string sessionHostKeys)
        {
            this.target = target;
            this.directory = directory ?? StoragePath;
            ownsHostKeys = sessionHostKeys == null;
            SessionHostKeys = sessionHostKeys ?? "session-host-keys-" + Guid.NewGuid().ToString("N");
        }

        internal string SessionHostKeys { get; private set; }

        internal static string StoragePath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RouterFirmwareInstaller", "ssh"); }
        }

        private static ProcessStartInfo StartInfo(string executable, string arguments, string directory)
        {
            string path = Path.Combine(Environment.SystemDirectory, "OpenSSH", executable);
            if (!File.Exists(path)) throw new InvalidOperationException("Windows 未启用 OpenSSH 客户端。请在「设置 → 系统 → 可选功能」中添加 OpenSSH 客户端。");
            return new ProcessStartInfo(path, arguments)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
            };
        }

        private static string MaterializeAskpass(string directory)
        {
            byte[] payload;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("SshAskpass"))
            using (var buffer = new MemoryStream())
            {
                resource.CopyTo(buffer);
                payload = buffer.ToArray();
            }
            string digest;
            using (var sha = SHA256.Create()) digest = BitConverter.ToString(sha.ComputeHash(payload)).Replace("-", "");
            string name = "askpass-" + digest.Substring(0, 16) + ".exe";
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temporary, payload);
                    try { File.Move(temporary, path); }
                    catch (IOException) { if (!File.Exists(path)) throw; }
                }
                finally { File.Delete(temporary); }
            }
            if (!File.ReadAllBytes(path).SequenceEqual(payload))
                throw new IOException("本地 SSH 登录组件校验失败。");
            return @".\" + name;
        }

        public Task<int> RunAsync(Func<string, CancellationToken, Task<string>> prompt, Action<string> output,
            Action<string> diagnostic, Action ready)
        {
            // The random line separates login output from the remote shell becoming usable.
            string command = TerminalSizeSetup + SshShellDirectory.ReadStartTime + "start=$(rfi_start \"/proc/$$\" 2>/dev/null); " +
                "if [ -n \"$start\" ]; then printf '\\n%s %s %s\\n' '" + marker + "' \"$$\" \"$start\"; " +
                "else printf '\\n%s\\n' '" + marker + "'; fi; " + InteractiveShell();
            return RunProcessAsync(CreateConnection(command, false), prompt, child =>
                Task.WhenAll(TransferSafeAsync(() => ReadTerminalAsync(child.StandardOutput, output, () =>
                {
                    if (!stop.IsCancellationRequested) ready();
                })), TransferSafeAsync(() => ReadDiagnosticsAsync(child.StandardError, diagnostic))), CancellationToken.None);
        }

        private string InteractiveShell()
        {
            string fallbackHost = target.Host.Contains(":") ? "[" + target.Host + "]" : target.Host;
            // The client edits commands locally. Readline would redraw wrapped input before we can filter the transport echo.
            return "if command -v bash >/dev/null 2>&1; then PS1='\\u@\\h:\\w\\$ ' exec bash --noediting -il; fi; " +
                // The sh login shell sources this descriptor after its profiles. Leave a preexisting ENV in charge.
                "if [ -n \"${ENV-}\" ] || [ ! -d /proc/self/fd ]; then exec /bin/sh -il; fi; " +
                "ENV=/proc/self/fd/3 exec /bin/sh -il 3<<'RFI_TERMINAL_ENV'\n" +
                "unset ENV\n" +
                "case \"${PS1-}\" in\n" +
                "'$'|'$ ') __rfi_prompt_end='$' ;;\n" +
                "'#'|'# ') __rfi_prompt_end='#' ;;\n" +
                "''|'\\s-\\v\\$ ') if [ \"$(id -u 2>/dev/null)\" = 0 ]; then __rfi_prompt_end='#'; else __rfi_prompt_end='$'; fi ;;\n" +
                "*) return ;;\n" +
                "esac\n" +
                "__rfi_prompt_host=$(uname -n 2>/dev/null)\n" +
                "__rfi_prompt_host=${__rfi_prompt_host%%.*}\n" +
                "case \"$__rfi_prompt_host\" in ''|*[!a-zA-Z0-9_-]*) __rfi_prompt_host='" + fallbackHost + "' ;; esac\n" +
                "__rfi_prompt_path() {\n" +
                "  if [ -n \"${HOME-}\" ]; then\n" +
                "    case \"$PWD\" in\n" +
                "      \"$HOME\"|\"${HOME%/}\") printf '~'; return ;;\n" +
                "      \"${HOME%/}/\"*) printf '~/%s' \"${PWD#\"${HOME%/}/\"}\"; return ;;\n" +
                "    esac\n" +
                "  fi\n" +
                "  printf '%s' \"$PWD\"\n" +
                "}\n" +
                "PS1='" + target.User + "@${__rfi_prompt_host}:$(__rfi_prompt_path)'\"$__rfi_prompt_end \"\n" +
                "unset __rfi_prompt_end\nRFI_TERMINAL_ENV\n";
        }

        public bool PreserveAnsiColors { get; set; }
        public SshShellDirectory ShellDirectory { get; private set; }

        private ProcessStartInfo CreateConnection(string command, bool files)
        {
            if (process != null || disposed) throw new InvalidOperationException("此 SSH 会话已经使用。");
            if (target.Identity != null && !File.Exists(target.Identity)) throw new IOException("找不到所选的 SSH 私钥。");
            string authentication = target.Identity == null ? "-o PubkeyAuthentication=no" :
                "-o IdentitiesOnly=yes -o IdentityAgent=none -i " + Quote(target.Identity);
            string mode = files ? " -T -o NumberOfPasswordPrompts=1" : " -tt -o NumberOfPasswordPrompts=3";
            // Only the opening connection may accept a new key. Its file channels require that same key.
            string trust = " -o UserKnownHostsFile=" + SessionHostKeys + " -o StrictHostKeyChecking=" + (ownsHostKeys ? "accept-new" : "yes");
            var info = StartInfo("ssh.exe", CommonOptions + trust +
                mode + " -e none -o ClearAllForwardings=yes -o ForwardAgent=no" +
                " -o ConnectTimeout=" + ConnectTimeoutSeconds + " -o ServerAliveInterval=15 -o ServerAliveCountMax=3" +
                " -o KbdInteractiveAuthentication=no -o LogLevel=INFO " +
                authentication + " -p " + target.Port + " -l " + target.User + " -- " + target.Host + " " + Quote(command),
                directory);
            info.EnvironmentVariables["SSH_ASKPASS"] = MaterializeAskpass(directory);
            info.EnvironmentVariables["SSH_ASKPASS_REQUIRE"] = "force";
            info.EnvironmentVariables["DISPLAY"] = ":0";
            info.EnvironmentVariables.Remove("SSH_ASKPASS_PROMPT");
            info.EnvironmentVariables[PipeEnvironment] = pipeName;
            info.EnvironmentVariables["TERM"] = "dumb";
            return info;
        }

        private async Task<int> RunProcessAsync(ProcessStartInfo info, Func<string, CancellationToken, Task<string>> prompt,
            Func<Process, Task> streams, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var prompts = ListenAsync(prompt);
            ExceptionDispatchInfo failure = null;
            int exitCode = 255;
            try
            {
                process = Process.Start(info);
                using (cancellation.Register(Stop))
                {
                    await streams(process);
                    await Task.Run(() => process.WaitForExit());
                    exitCode = process.ExitCode;
                }
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Stop(); }
            try { await prompts; }
            catch (ObjectDisposedException) { if (!stop.IsCancellationRequested) throw; }
            catch (OperationCanceledException) { if (!stop.IsCancellationRequested) throw; }
            cancellation.ThrowIfCancellationRequested();
            if (failure != null) failure.Throw();
            return exitCode;
        }

        public async Task RunFileAsync(string command, Stream input, Stream output, long outputLimit, Action<long> progress,
            Func<string, CancellationToken, Task<string>> prompt, CancellationToken cancellation)
        {
            string frame = "RFI_FILE_" + Guid.NewGuid().ToString("N") + "\n";
            var info = CreateConnection("printf '%s\\n' '" + frame.TrimEnd('\n') + "'; " + command, true);
            var errors = new StringBuilder();
            bool gotFrame = false;
            int result = await RunProcessAsync(info, prompt, child =>
                Task.WhenAll(TransferSafeAsync(async () =>
                {
                    using (var destination = child.StandardInput.BaseStream)
                    {
                        if (input != null) await CopyAsync(input, destination, Int64.MaxValue, progress, cancellation);
                    }
                }), TransferSafeAsync(async () =>
                {
                    var source = child.StandardOutput.BaseStream;
                    var markerBytes = Encoding.ASCII.GetBytes(frame);
                    var buffer = new byte[32768];
                    int matched = 0;
                    int skipped = 0;
                    int count;
                    while ((count = await source.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0)
                    {
                        for (int index = 0; index < count; index++)
                        {
                            matched = buffer[index] == markerBytes[matched] ? matched + 1 : buffer[index] == markerBytes[0] ? 1 : 0;
                            if (matched == markerBytes.Length)
                            {
                                gotFrame = true;
                                int remaining = count - index - 1;
                                if (remaining > outputLimit) throw new IOException("目录响应超出大小限制。");
                                await output.WriteAsync(buffer, index + 1, remaining, cancellation);
                                if (input == null && progress != null) progress(remaining);
                                await CopyAsync(source, output, outputLimit, input == null ? progress : null, cancellation, remaining);
                                return;
                            }
                            if (++skipped > 65536) throw new IOException("远端启动输出过长，无法接收文件数据。");
                        }
                    }
                }), ReadDiagnosticsAsync(child.StandardError, text =>
                {
                    if (errors.Length < 1200) errors.Append(text);
                })), cancellation);
            if (result != 0 || !gotFrame)
            {
                string detail = errors.ToString().Trim();
                string message = detail.Length > 0 ? detail : "远端文件操作失败（SSH 退出码 " + result + "）。";
                if (!gotFrame && result == 255 && IsTransientConnectionFailure(detail))
                    throw new SshTransientConnectionException(message);
                throw new IOException(message);
            }
        }

        internal static bool IsTransientConnectionFailure(string diagnostic)
        {
            if (String.IsNullOrWhiteSpace(diagnostic)) return true;
            string detail = diagnostic.ToLowerInvariant();
            if (detail.Contains("host key") || detail.Contains("permission denied")) return false;
            return detail.Contains("kex_exchange_identification:") || detail.Contains("banner exchange:") ||
                detail.Contains("connection closed") || detail.Contains("connection reset") ||
                detail.Contains("connection timed out") || detail.Contains("operation timed out") ||
                detail.Contains("connection refused") || detail.Contains("broken pipe");
        }

        private async Task TransferSafeAsync(Func<Task> transfer)
        {
            try { await transfer(); }
            catch { Stop(); throw; }
        }

        private static async Task CopyAsync(Stream source, Stream output, long limit, Action<long> progress, CancellationToken cancellation, long total = 0)
        {
            var buffer = new byte[65536];
            int count;
            while ((count = await source.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0)
            {
                if (count > limit - total) throw new IOException("目录响应超出大小限制。");
                await output.WriteAsync(buffer, 0, count, cancellation);
                total += count;
                if (progress != null) progress(total);
            }
        }

        private async Task ListenAsync(Func<string, CancellationToken, Task<string>> prompt)
        {
            var security = new PipeSecurity();
            var user = WindowsIdentity.GetCurrent().User;
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            while (!stop.IsCancellationRequested)
            {
                using (var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 0, security))
                using (stop.Token.Register(pipe.Dispose))
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(stop.Token);
                        string question = await Task.Run(() => new BinaryReader(pipe, Utf8, true).ReadString());
                        string reply = await prompt(question, stop.Token);
                        if (stop.IsCancellationRequested) return;
                        await Task.Run(() =>
                        {
                            var writer = new BinaryWriter(pipe, Utf8, true);
                            writer.Write(reply != null);
                            if (reply != null) writer.Write(reply);
                            writer.Flush();
                        });
                    }
                    catch (IOException) { if (stop.IsCancellationRequested) return; }
                }
            }
        }

        private async Task ReadTerminalAsync(StreamReader reader, Action<string> output, Action ready)
        {
            var filter = new SshText(PreserveAnsiColors, true);
            var beforeShell = new StringBuilder();
            var chars = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(chars, 0, chars.Length)) > 0)
            {
                string text = filter.Clean(chars, count);
                if (beforeShell == null)
                {
                    var script = pendingScript;
                    if (script == null) output(text);
                    else if (script.ReadEcho(text, output)) pendingScript = null;
                    continue;
                }
                beforeShell.Append(text);
                string pending = beforeShell.ToString();
                int separator = 0;
                if (!pending.StartsWith(marker, StringComparison.Ordinal))
                {
                    separator = pending.IndexOf("\n" + marker, StringComparison.Ordinal);
                    if (separator >= 0) separator++;
                }
                int end = separator < 0 ? -1 : pending.IndexOf('\n', separator + marker.Length);
                if (end >= 0)
                {
                    ShellDirectory = SshShellDirectory.Parse(pending.Substring(separator + marker.Length, end - separator - marker.Length));
                    output(pending.Substring(0, separator));
                    beforeShell = null;
                    ready();
                    output(pending.Substring(end + 1));
                }
                else if (beforeShell.Length > 8192)
                {
                    int flush = pending.Length - marker.Length - 64;
                    output(pending.Substring(0, flush));
                    beforeShell.Remove(0, flush);
                }
            }
            if (beforeShell != null) output(beforeShell.ToString());
        }

        private static async Task ReadDiagnosticsAsync(StreamReader reader, Action<string> output)
        {
            var filter = new SshText();
            string line;
            while ((line = await reader.ReadLineAsync()) != null)
            {
                // OpenSSH announces the first key written to the disposable session file.
                if (line.StartsWith("Warning: Permanently added ", StringComparison.Ordinal) &&
                    line.EndsWith(" to the list of known hosts.", StringComparison.Ordinal)) continue;
                var chars = line.ToCharArray();
                output(filter.Clean(chars, chars.Length) + "\n");
            }
        }

        public async Task SendAsync(string text)
        {
            await input.WaitAsync();
            try
            {
                if (disposed || process == null || stop.IsCancellationRequested || process.HasExited)
                    throw new IOException("SSH 已断开。");
                var bytes = Utf8.GetBytes(text);
                var stream = process.StandardInput.BaseStream;
                await stream.WriteAsync(bytes, 0, bytes.Length);
                await stream.FlushAsync();
            }
            finally { input.Release(); }
        }

        public Task SendInputLineAsync(string text)
        {
            string line = SshScript.Normalize(text);
            if (line.IndexOf('\n') >= 0 || Utf8.GetByteCount(line) > DirectInputLimit)
                throw new FormatException("较长或多行命令请用 Ctrl+Enter 执行。");
            return SendAsync(line + "\n");
        }

        public async Task SendCommandAsync(string text)
        {
            if (pendingScript != null) throw new InvalidOperationException("正在发送上一段命令。可等待远端响应，或点击中断。");
            string command = SshScript.Normalize(text);
            if (CanSendDirectInput(command))
            {
                await SendAsync(command + "\n");
                return;
            }
            var script = new SshScript(command);
            pendingScript = script;
            try { await SendAsync(script.WireText); }
            catch { pendingScript = null; throw; }
        }

        internal static bool CanSendDirectInput(string text)
        {
            return text.IndexOf('\n') < 0 && text.IndexOf('\t') < 0 && Utf8.GetByteCount(text) <= DirectInputLimit;
        }

        public Task InterruptAsync()
        {
            pendingScript = null;
            return SendAsync("\u0003");
        }

        public void Stop()
        {
            if (stop.IsCancellationRequested) return;
            stop.Cancel();
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        public void Dispose()
        {
            if (disposed) return;
            Stop();
            if (process != null) process.Dispose();
            stop.Dispose();
            disposed = true;
            if (ownsHostKeys)
            {
                try { File.Delete(Path.Combine(directory, SessionHostKeys)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static string Quote(string value)
        {
            // Windows argv quoting. The remote arguments are also quoted separately for sh.
            return "\"" + Regex.Replace(value, @"(\\*)(""|$)", match =>
                match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Value.Length == 0 ? "" : "\\\"")) + "\"";
        }
    }

    internal sealed class SshScript
    {
        private const int MaximumBytes = 65536;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string source;
        private readonly string echoStart;
        private readonly string executionMarker;
        private string tail = "";
        private bool receivingEcho;

        public string WireText { get; private set; }

        public static string Normalize(string text)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.Any(ch => Char.IsControl(ch) && ch != '\n' && ch != '\t'))
                throw new FormatException("命令包含无法发送的控制字符。");
            int length;
            try { length = Utf8.GetByteCount(text); }
            catch (EncoderFallbackException) { throw new FormatException("命令包含无效的 Unicode 字符。"); }
            if (length > MaximumBytes) throw new FormatException("命令超过 64 KiB，请拆成较短的几段。");
            return text;
        }

        public SshScript(string source)
        {
            this.source = source;
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 16);
            string name = "__rfi_" + suffix;
            string marker = "ROUTER_SSH_RUN_" + suffix;
            echoStart = name + "=";
            executionMarker = "\n" + marker + "\n";

            // Short ASCII lines fit in both canonical terminal input and BusyBox line editing.
            // POSIX printf decodes the bytes and the final dot preserves trailing line breaks.
            byte[] bytes = Utf8.GetBytes(source);
            var wire = new StringBuilder(bytes.Length * 5 + 192);
            wire.Append(echoStart).Append("$(command printf '%b'");
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i % 96 == 0)
                {
                    if (i != 0) wire.Append('\'');
                    wire.Append(" \\").Append('\n').Append('\'');
                }
                int value = bytes[i];
                wire.Append("\\0").Append((char)('0' + (value >> 6)))
                    .Append((char)('0' + (value >> 3 & 7))).Append((char)('0' + (value & 7)));
            }
            if (bytes.Length > 0) wire.Append('\'');
            wire.Append("\ncommand printf .\n); command printf '\\n%s\\n' '").Append(marker)
                .Append("'; eval \"unset ").Append(name).Append("\n${").Append(name).Append("%.}\"\n");
            WireText = wire.ToString();
        }

        public bool ReadEcho(string text, Action<string> output)
        {
            string input = tail + text;
            int finish = input.IndexOf(executionMarker, StringComparison.Ordinal);
            int begin = receivingEcho ? -1 : input.IndexOf(echoStart, StringComparison.Ordinal);
            if (begin >= 0 && (finish < 0 || begin < finish))
            {
                output(input.Substring(0, begin));
                receivingEcho = true;
            }
            if (finish >= 0)
            {
                if (!receivingEcho) output(input.Substring(0, finish));
                output(source.EndsWith("\n", StringComparison.Ordinal) ? source : source + "\n");
                output(input.Substring(finish + executionMarker.Length));
                return true;
            }
            int boundary = Math.Max(0, input.Length - executionMarker.Length);
            if (!receivingEcho) output(input.Substring(0, boundary));
            tail = input.Substring(boundary);
            return false;
        }
    }

    internal sealed class SshText
    {
        private enum Sequence { Text, Escape, Csi, String, StringEnd, EscapeIntermediate }
        private Sequence sequence;
        private readonly StringBuilder parameters = new StringBuilder(32);
        private readonly bool preserveColors;
        private readonly bool terminalEcho;
        private bool validParameters;
        private bool cursorHidden;
        private int eraseEcho;

        public SshText() { }
        public SshText(bool preserveColors) : this(preserveColors, false) { }
        public SshText(bool preserveColors, bool terminalEcho)
        {
            this.preserveColors = preserveColors;
            this.terminalEcho = terminalEcho;
        }

        public string Clean(char[] input, int count)
        {
            var text = new StringBuilder(count);
            for (int i = 0; i < count; i++)
            {
                char ch = input[i];
                switch (sequence)
                {
                    case Sequence.Text:
                        // The PTY echoes one erased cell as backspace, space, backspace.
                        if (terminalEcho && ReadEraseEcho(ch, text)) break;
                        if (ch == '\u001b') sequence = Sequence.Escape;
                        else if (ch == '\u009b') StartCsi();
                        else if (ch == '\u0090' || ch == '\u009d' || ch == '\u009e' || ch == '\u009f') sequence = Sequence.String;
                        else if (ch == '\n' || ch == '\t' || (cursorHidden && ch == '\r') || !Char.IsControl(ch))
                            text.Append(ch);
                        break;
                    case Sequence.Escape:
                        if (ch == '[') StartCsi();
                        else if (ch == ']' || ch == 'P' || ch == 'X' || ch == '^' || ch == '_') sequence = Sequence.String;
                        else sequence = ch >= ' ' && ch <= '/' ? Sequence.EscapeIntermediate : Sequence.Text;
                        break;
                    case Sequence.Csi:
                        if (ch == '\u001b') sequence = Sequence.Escape;
                        else if (ch >= '@' && ch <= '~')
                        {
                            if (validParameters) FinishCsi(ch, text);
                            sequence = Sequence.Text;
                        }
                        else if (validParameters)
                        {
                            if (((ch >= '0' && ch <= '9') || ch == ';' || (ch == '?' && parameters.Length == 0)) &&
                                parameters.Length < 96) parameters.Append(ch);
                            else validParameters = false;
                        }
                        break;
                    case Sequence.EscapeIntermediate:
                        if (ch == '\u001b') sequence = Sequence.Escape;
                        else if (ch >= '0' && ch <= '~') sequence = Sequence.Text;
                        break;
                    case Sequence.String:
                        if (ch == '\a' || ch == '\u009c') sequence = Sequence.Text;
                        else if (ch == '\u001b') sequence = Sequence.StringEnd;
                        break;
                    case Sequence.StringEnd:
                        sequence = ch == '\\' ? Sequence.Text : Sequence.String;
                        break;
                }
            }
            return text.ToString();
        }

        private bool ReadEraseEcho(char ch, StringBuilder text)
        {
            if (eraseEcho == 1 && ch == ' ')
            {
                eraseEcho = 2;
                return true;
            }
            if (eraseEcho == 2)
            {
                eraseEcho = 0;
                if (ch == '\b')
                {
                    text.Append('\b');
                    return true;
                }
                text.Append(' ');
            }
            eraseEcho = ch == '\b' ? 1 : 0;
            return eraseEcho != 0;
        }

        private void StartCsi()
        {
            sequence = Sequence.Csi;
            validParameters = preserveColors || terminalEcho;
            parameters.Clear();
        }

        private void FinishCsi(char command, StringBuilder text)
        {
            if (parameters.Length > 0 && parameters[0] == '?')
            {
                if (!terminalEcho || parameters.ToString() != "?25" || (command != 'h' && command != 'l')) return;
                cursorHidden = command == 'l';
            }
            else if (command == 'm' ? !preserveColors : !cursorHidden || "ABCDGJK".IndexOf(command) < 0)
                return;
            text.Append("\u001b[").Append(parameters).Append(command);
        }
    }
}
