using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal static class RawMedia
    {
        internal const int BufferSize = 1024 * 1024;
        internal const long MaxSize = 8L * 1024 * 1024 * 1024;

        internal static void CheckLength(long length, long capacity)
        {
            if (length < 512 || length > MaxSize || length % 512 != 0)
                throw new InvalidDataException("镜像长度无效，无法按 512 字节扇区写入。");
            if (length > capacity) throw new IOException("目标介质容量小于解压后的镜像。");
        }

        internal static void CheckImage(Stream image, string digest)
        {
            image.Position = 0;
            using (var sha = SHA256.Create())
                if (!MatchesDigest(sha.ComputeHash(image), digest))
                    throw new InvalidDataException("写入前镜像校验失败，请重新准备镜像。");
            image.Position = 0;
        }

        private static bool MatchesDigest(byte[] hash, string digest)
        {
            return String.Equals(BitConverter.ToString(hash).Replace("-", ""), digest, StringComparison.OrdinalIgnoreCase);
        }

        internal static void ClearPartitionMetadata(Stream target, long capacity, Action flush)
        {
            if (capacity < 512 || capacity % 512 != 0) throw new IOException("无法确定目标介质的扇区范围。");
            // Clear the old MBR, the usual GPT entry areas, and the backup GPT at the end.
            var zeros = new byte[(int)Math.Min(capacity, BufferSize)];
            target.Position = 0;
            target.Write(zeros, 0, zeros.Length);
            long tail = Math.Max(zeros.Length, capacity - zeros.Length);
            if (tail < capacity)
            {
                target.Position = tail;
                target.Write(zeros, 0, (int)(capacity - tail));
            }
            flush();
            target.Position = 0;
        }

        internal static void WriteAndVerify(Stream image, Stream target, long capacity, string digest,
            Action flush, Action<string, int> report)
        {
            long length = image.Length;
            CheckLength(length, capacity);
            image.Position = 0;
            target.Position = 0;
            var buffer = new byte[BufferSize];
            int percentage = 0;
            report("write", 0);
            for (long position = 0; position < length;)
            {
                int count = (int)Math.Min(buffer.Length, length - position);
                ReadBlock(image, buffer, count);
                target.Write(buffer, 0, count);
                position += count;
                Report(report, "write", position, length, ref percentage);
            }
            if (capacity - length >= 512)
            {
                // A backup GPT from the old layout may sit beyond the new image.
                target.Position = capacity - 512;
                ReadBlock(target, buffer, 512);
                if (Encoding.ASCII.GetString(buffer, 0, 8) == "EFI PART")
                {
                    Array.Clear(buffer, 0, 512);
                    target.Position = capacity - 512;
                    target.Write(buffer, 0, 512);
                }
            }
            flush();
            target.Position = 0;
            percentage = 0;
            report("verify", 0);
            using (var sha = SHA256.Create())
            {
                for (long position = 0; position < length;)
                {
                    int count = (int)Math.Min(buffer.Length, length - position);
                    ReadBlock(target, buffer, count);
                    sha.TransformBlock(buffer, 0, count, null, 0);
                    position += count;
                    Report(report, "verify", position, length, ref percentage);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                if (!MatchesDigest(sha.Hash, digest))
                    throw new IOException("介质读回校验失败。请重插后重新制作，或更换介质。");
            }
        }

        private static void ReadBlock(Stream stream, byte[] buffer, int count)
        {
            for (int read = 0; read < count;)
            {
                int step = stream.Read(buffer, read, count - read);
                if (step == 0) throw new EndOfStreamException("读取提前结束，介质可能已断开。");
                read += step;
            }
        }

        private static void Report(Action<string, int> report, string phase, long position, long length, ref int last)
        {
            int current = (int)(position * 100 / length);
            if (current == last) return;
            last = current;
            report(phase, current);
        }
    }

    internal sealed class MediaJob
    {
        public string Pipe { get; set; }
        public int Parent { get; set; }
        public string Image { get; set; }
        public string Digest { get; set; }
        public MediaDisk Disk { get; set; }
    }

    internal sealed class MediaReport
    {
        public string Phase { get; set; }
        public int Percent { get; set; }
        public string Error { get; set; }
    }

    internal static class MediaWorker
    {
        internal static Task StartAsync(string image, string digest, MediaDisk disk, IProgress<MediaReport> progress)
        {
            return Task.Run(() => Start(image, digest, disk, progress));
        }

        private static void Start(string image, string digest, MediaDisk disk, IProgress<MediaReport> progress)
        {
            var json = new JavaScriptSerializer();
            var job = new MediaJob
            {
                Pipe = "RouterFirmware-" + Guid.NewGuid().ToString("N"), Parent = Process.GetCurrentProcess().Id,
                Image = image, Digest = digest, Disk = disk
            };
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            using (var identity = WindowsIdentity.GetCurrent())
                security.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            using (var pipe = new NamedPipeServerStream(job.Pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 4096, 0, security))
            {
                string token = Convert.ToBase64String(Encoding.UTF8.GetBytes(json.Serialize(job)));
                string executable = Assembly.GetExecutingAssembly().Location;
                using (var worker = Process.Start(new ProcessStartInfo(executable, "--write-media " + token)
                {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(executable)
                }))
                {
                    if (worker == null) throw new IOException("Windows 未启动写入服务。");
                    var waiting = pipe.BeginWaitForConnection(null, null);
                    var timer = Stopwatch.StartNew();
                    using (var signal = waiting.AsyncWaitHandle)
                    {
                        while (!signal.WaitOne(200))
                            if (worker.HasExited || timer.Elapsed > TimeSpan.FromSeconds(20))
                                throw new IOException("无法连接 Windows 写入服务。");
                        pipe.EndWaitForConnection(waiting);
                    }
                    uint client;
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out client) || client != worker.Id)
                        throw new IOException("无法核对写入服务身份。");

                    bool done = false;
                    bool changed = false;
                    string error = null;
                    try
                    {
                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                var status = json.Deserialize<MediaReport>(line);
                                if (status.Phase == "failed") { error = status.Error; break; }
                                if (status.Phase == "done") { done = true; break; }
                                if (status.Phase == "clear" || status.Phase == "write") changed = true;
                                progress.Report(status);
                            }
                        }
                    }
                    catch (IOException) { error = "与写入服务的连接中断。"; }
                    worker.WaitForExit();
                    if (!done || worker.ExitCode != 0)
                        throw new IOException((error ?? "写入服务异常退出。") + (changed ? " 请重新制作此介质。" : ""));
                }
            }
        }

        internal static int Run(string token)
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
                var json = new JavaScriptSerializer();
                var job = json.Deserialize<MediaJob>(Encoding.UTF8.GetString(Convert.FromBase64String(token)));
                Guid pipeId;
                const string prefix = "RouterFirmware-";
                if (job == null || job.Disk == null || job.Pipe == null || !job.Pipe.StartsWith(prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(job.Pipe.Substring(prefix.Length), "N", out pipeId)) return 1;
                using (var pipe = new NamedPipeClientStream(".", job.Pipe, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification))
                {
                    pipe.Connect(12000);
                    uint server;
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out server) || server != job.Parent) return 1;
                    using (var output = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true })
                    {
                        Action<string, int> progress = (phase, percent) =>
                            output.WriteLine(json.Serialize(new MediaReport { Phase = phase, Percent = percent }));
                        try
                        {
                            // Only open a local image file. Disk paths come from the Windows storage provider.
                            if (job.Image == null || job.Image.Length < 5 || !Char.IsLetter(job.Image[0]) ||
                                job.Image[1] != ':' || job.Image[2] != '\\' || job.Image.IndexOf(':', 2) != -1 ||
                                !String.Equals(Path.GetExtension(job.Image), ".img", StringComparison.OrdinalIgnoreCase))
                                throw new IOException("无法打开本机写入镜像。");
                            progress("check", 0);
                            using (var input = new FileStream(job.Image, FileMode.Open, FileAccess.Read, FileShare.Read,
                                RawMedia.BufferSize, FileOptions.SequentialScan))
                            {
                                RawMedia.CheckLength(input.Length, job.Disk.Size);
                                RawMedia.CheckImage(input, job.Digest);
                                WindowsMedia.Write(job.Disk, input, job.Digest, progress);
                            }
                            progress("done", 100);
                            return 0;
                        }
                        catch (Exception failure)
                        {
                            output.WriteLine(json.Serialize(new MediaReport { Phase = "failed", Error = failure.Message }));
                            return 1;
                        }
                    }
                }
            }
            catch (Exception) { return 1; }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint process);
    }
}
