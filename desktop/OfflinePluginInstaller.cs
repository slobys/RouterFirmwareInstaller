using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal abstract class OfflinePluginInstaller
    {
        private static readonly string RemovalScript = ReadScript("OfflineOpenWrt") + "\n" + ReadScript("OfflinePluginRemove");
        private readonly SshRemoteFiles remote;
        private readonly string cache, slug, script;

        protected OfflinePluginInstaller(SshRemoteFiles remote, string settingsDirectory, string slug, string resource)
        {
            this.remote = remote;
            this.slug = slug;
            script = ReadScript("OfflineOpenWrt") + "\nplugin=" + slug + "\n" + ReadScript(resource);
            cache = Path.Combine(settingsDirectory ?? Path.GetDirectoryName(SshSession.StoragePath), "plugins", slug);
        }

        public abstract string Name { get; }
        public virtual string LuciName { get { return Name; } }
        public abstract string PackageVersion { get; }
        public abstract string DownloadDescription { get; }
        public virtual string InstallNote { get { return ""; } }
        public virtual string UnsupportedDescription { get { return "该固件构建暂无匹配的离线依赖。"; } }
        protected abstract bool Supports(Target target);
        protected abstract Asset[] Assets(Target target);

        internal sealed class Target
        {
            public string Identity, Taints, Description, Installed, Profile, Problem;
            public bool SupportsInstall;
        }

        protected sealed class Asset
        {
            public readonly Uri Url;
            public readonly string Name, Hash;
            public Asset(string prefix, string filename, string hash, string uploadName = null)
            {
                Url = new Uri(prefix + filename);
                Name = uploadName ?? filename;
                Hash = hash;
            }
        }

        public async Task<Target> ProbeAsync(CancellationToken cancellation)
        {
            var lines = (await RunAsync(cancellation, "probe")).Replace("\r", "").Split('\n');
            if (lines.Length < 5 || !Regex.IsMatch(lines[0], "^[a-f0-9]{64}$"))
                throw new IOException("路由器返回的固件探测结果无效。");
            var target = new Target { Identity = lines[0], Taints = lines[1], Description = lines[2],
                Installed = lines[3], Profile = lines[4], Problem = lines.Length > 5 ? lines[5] : "" };
            target.SupportsInstall = Supports(target);
            return target;
        }

        public async Task<string> RemoveAsync(Target target, IProgress<string> progress, Action beginRemove,
            CancellationToken cancellation)
        {
            progress.Report("正在检查卸载是否会影响共享依赖…");
            var args = new[] { "plan", slug, target.Identity, target.Taints, "" };
            string plan = (await remote.RunMaintenanceAsync(RemovalScript, cancellation, args)).Trim();
            if (!Regex.IsMatch(plan, "^READY [a-f0-9]{64}$")) throw new IOException("路由器没有确认卸载预检通过。");
            cancellation.ThrowIfCancellationRequested();
            beginRemove();
            args[0] = "remove";
            args[4] = plan.Substring(6);
            string result = (await remote.RunMaintenanceAsync(RemovalScript, CancellationToken.None, args)).Trim();
            if (!Regex.IsMatch(result, "^REMOVED (-|/root/luzhou-plugin-backups/" + slug + "\\.[a-zA-Z0-9]{8}/config\\.tar\\.gz)$"))
                throw new IOException("路由器没有确认完成卸载。");
            return result == "REMOVED -" ? null : result.Substring(8);
        }

        public async Task InstallAsync(Target target, int? proxyPort, IProgress<string> progress,
            Action beginInstall, CancellationToken cancellation)
        {
            if (!target.SupportsInstall || !String.IsNullOrEmpty(target.Installed))
                throw new InvalidOperationException("当前设备不符合 " + Name + " 离线首装条件。");
            var assets = Assets(target);
            var local = new List<string>();
            using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
            {
                if (proxyPort.HasValue) handler.Proxy = new WebProxy("http://127.0.0.1:" + proxyPort.Value);
                using (var client = new HttpClient(handler))
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("RouterFirmwareInstaller");
                    for (int i = 0; i < assets.Length; ++i)
                    {
                        var asset = assets[i];
                        progress.Report("电脑下载和校验 " + (i + 1) + "/" + assets.Length + " · " + asset.Name);
                        local.Add(await DownloadAsync(client, asset, cancellation));
                    }
                }
            }

            string stage = (await RunAsync(cancellation, "create", local.Sum(path => new FileInfo(path).Length).ToString(System.Globalization.CultureInfo.InvariantCulture))).Trim();
            if (!Regex.IsMatch(stage, "^/tmp/luzhou-" + slug + "\\.[a-zA-Z0-9]{8}$"))
                throw new IOException("路由器返回的暂存路径无效。");
            string manifestDir = Path.Combine(cache, "transfer-" + Guid.NewGuid().ToString("N"));
            string manifest = Path.Combine(manifestDir, "SHA256SUMS");
            ExceptionDispatchInfo failure = null;
            try
            {
                Directory.CreateDirectory(manifestDir);
                File.WriteAllText(manifest, String.Join("\n", assets.Select(asset => asset.Hash + "  " + asset.Name)) + "\n", Encoding.ASCII);
                for (int i = 0; i < local.Count; ++i)
                {
                    progress.Report("通过 SSH 上传 " + (i + 1) + "/" + local.Count + " · " + assets[i].Name);
                    await remote.UploadAsync(stage, local[i], null, cancellation);
                }
                await remote.UploadAsync(stage, manifest, null, cancellation);
                string[] args = { "preflight", stage, target.Identity, target.Taints, Digest(manifest), assets[0].Name };
                progress.Report("正在预检设备、内核和离线依赖…");
                if ((await RunAsync(cancellation, args)).Trim() != "READY")
                    throw new IOException("路由器没有确认预检通过。");
                cancellation.ThrowIfCancellationRequested();
                beginInstall();
                args[0] = "install";
                if ((await RunAsync(CancellationToken.None, args)).Trim() != "INSTALLED " + PackageVersion)
                    throw new IOException("安装后无法确认 " + Name + " 版本。");
            }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }

            using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                try { await RunAsync(cleanup.Token, "clean", stage); }
                catch (IOException) { }
                catch (OperationCanceledException) { }
            }
            File.Delete(manifest);
            if (Directory.Exists(manifestDir)) Directory.Delete(manifestDir);
            if (failure != null) failure.Throw();
        }

        private async Task<string> DownloadAsync(HttpClient client, Asset asset, CancellationToken cancellation)
        {
            string directory = Path.Combine(cache, asset.Hash);
            Directory.CreateDirectory(directory);
            string destination = Path.Combine(directory, asset.Name);
            if (File.Exists(destination) && Digest(destination) == asset.Hash) return destination;
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(4));
                    await FetchWithRetryAsync(client, asset, temporary, deadline.Token);
                }
                if (Digest(temporary) != asset.Hash)
                    throw new IOException("下载内容与已核验的版本摘要不符 · " + asset.Name);
                try
                {
                    if (File.Exists(destination)) File.Replace(temporary, destination, null);
                    else File.Move(temporary, destination);
                }
                catch (IOException)
                {
                    if (!File.Exists(destination) || Digest(destination) != asset.Hash) throw;
                }
                return destination;
            }
            catch (OperationCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                throw new IOException("下载超时 · " + asset.Name + "。请检查电脑的代理和网络后重试。");
            }
            finally { File.Delete(temporary); }
        }

        private static async Task FetchWithRetryAsync(HttpClient client, Asset asset, string temporary, CancellationToken cancellation)
        {
            Exception failure = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    await FetchAsync(client, asset.Url, temporary, cancellation);
                    return;
                }
                catch (HttpRequestException error) { failure = error; }
                catch (IOException error) { failure = error; }
                File.Delete(temporary);
                if (attempt < 2) await Task.Delay(500 * (attempt + 1), cancellation);
            }
            throw new IOException("电脑下载失败 · " + asset.Name + "。 " + failure.Message, failure);
        }

        private static async Task FetchAsync(HttpClient client, Uri url, string temporary, CancellationToken cancellation)
        {
            const long maximum = 64L * 1024 * 1024;
            for (int redirect = 0; redirect <= 5; redirect++)
            {
                bool allowedHost = new[] { "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com",
                    "downloads.openwrt.org", "downloads.immortalwrt.org", "downloads.sourceforge.net" }.Contains(url.Host, StringComparer.OrdinalIgnoreCase) ||
                    url.Host.EndsWith(".dl.sourceforge.net", StringComparison.OrdinalIgnoreCase);
                if (url.Scheme != "https" || !url.IsDefaultPort || !String.IsNullOrEmpty(url.UserInfo) || !allowedHost)
                    throw new IOException("下载地址超出已核验的软件源。");
                using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation))
                {
                    int status = (int)response.StatusCode;
                    if (status >= 300 && status < 400 && response.Headers.Location != null)
                    {
                        url = new Uri(url, response.Headers.Location);
                        continue;
                    }
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > maximum) throw new IOException("安装文件超过预期大小。");
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, true))
                    {
                        var buffer = new byte[32768];
                        int count;
                        while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation)) != 0)
                        {
                            if (output.Length + count > maximum) throw new IOException("安装文件超过预期大小。");
                            await output.WriteAsync(buffer, 0, count, cancellation);
                        }
                    }
                    return;
                }
            }
            throw new IOException("安装文件下载重定向次数过多。");
        }

        private Task<string> RunAsync(CancellationToken cancellation, params string[] args)
        {
            return remote.RunMaintenanceAsync(script, cancellation, args);
        }

        private static string Digest(string path)
        {
            using (var input = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        private static string ReadScript(string resource)
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)))
                return reader.ReadToEnd().Replace("\r\n", "\n");
        }
    }
}
