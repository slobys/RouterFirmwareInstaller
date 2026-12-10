using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class InstallerUpdates
    {
        private const string Repository = "slobys/RouterFirmwareInstaller";
        private const string Binary = "RouterFirmwareInstaller.exe";
        private const string Manifest = "SHA256SUMS.txt";
        private const int MaximumBinary = 100 * 1024 * 1024;
        private const string StageBinary = "payload.exe";
        private static readonly Regex Digest = new Regex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
        private static readonly HttpClient Network = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly HttpClient client;
        private readonly Version current;

        public InstallerUpdates() : this(Network, Assembly.GetExecutingAssembly().GetName().Version) { }

        internal InstallerUpdates(HttpClient client, Version current)
        {
            this.client = client;
            this.current = Normalize(current);
        }

        public async Task<AvailableUpdate> CheckAsync()
        {
            const int limit = 256 * 1024;
            var json = await ReadTextAsync("https://api.github.com/repos/" + Repository + "/releases/latest", limit);
            var release = new JavaScriptSerializer { MaxJsonLength = limit }.Deserialize<Release>(json);
            Version version;
            if (release == null || release.draft || release.prerelease || !ReadVersion(release.tag_name, out version))
                return null;
            if (version <= current) return null;
            var assets = release.assets ?? new Asset[0];
            var package = assets.FirstOrDefault(asset => asset != null && asset.name == Binary && asset.state == "uploaded");
            var manifest = assets.FirstOrDefault(asset => asset != null && asset.name == Manifest && asset.state == "uploaded");
            if (package == null || manifest == null || package.size < 1024 || package.size > MaximumBinary)
                throw new IOException("新版发布包或校验文件尚未就绪。");
            return new AvailableUpdate(version, release.tag_name, package.size, package.digest);
        }

        public async Task<PreparedUpdate> PrepareAsync(AvailableUpdate update)
        {
            string root = "https://github.com/" + Repository + "/releases/download/" + Uri.EscapeDataString(update.Tag) + "/";
            string manifest = await ReadTextAsync(root + Manifest, 64 * 1024);
            string hash = ReadChecksum(manifest);
            if (!String.IsNullOrEmpty(update.GitHubDigest) &&
                !String.Equals(update.GitHubDigest, "sha256:" + hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("发布包的 SHA256 校验信息不一致。");

            string directory = Path.Combine(Path.GetTempPath(), "luzhou-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string payload = Path.Combine(directory, StageBinary);
            try
            {
                using (var output = new FileStream(payload, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    if (await DownloadAsync(root + Binary, output, update.Size) != update.Size)
                        throw new IOException("更新包下载不完整。");
                await Task.Run(() => VerifyPackage(payload, hash, update.Version));
                return new PreparedUpdate(payload, hash, update.Version);
            }
            catch
            {
                TryDelete(payload);
                throw;
            }
        }

        public static void StartInstall(PreparedUpdate update)
        {
            string directory = Path.GetDirectoryName(update.Payload);
            string target = Assembly.GetExecutingAssembly().Location;
            string helper = Path.Combine(directory, "update-worker.exe");
            try
            {
                VerifyPackage(update.Payload, update.Hash, update.Version);
                File.Copy(target, helper);
                using (var current = Process.GetCurrentProcess())
                using (var worker = Process.Start(new ProcessStartInfo(helper)
                {
                    Arguments = "--apply-update " + current.Id.ToString(CultureInfo.InvariantCulture) + " " + Quote(target) + " " +
                        Quote(update.Hash) + " " + Quote(update.Version.ToString()),
                    WorkingDirectory = directory,
                    UseShellExecute = false, CreateNoWindow = true
                }))
                    if (worker == null) throw new IOException("无法启动更新程序。");
            }
            catch
            {
                TryDelete(helper);
                TryDelete(update.Payload);
                throw;
            }
        }

        internal static int Apply(string[] args)
        {
            string staged = null, backup = null;
            try
            {
                int parentId;
                Version version;
                string target = Path.GetFullPath(args[2]);
                string filename = Path.GetFileName(target);
                string workerDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                if (!Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out parentId) ||
                    !Digest.IsMatch(args[3]) || !ReadVersion(args[4], out version) ||
                    !filename.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(workerDirectory).StartsWith("luzhou-update-", StringComparison.Ordinal))
                    throw new IOException("更新任务参数无效。");
                string payload = Path.Combine(workerDirectory, StageBinary);
                Process waitingFor = null;
                try { waitingFor = Process.GetProcessById(parentId); }
                catch (ArgumentException) { }
                using (var parent = waitingFor)
                {
                    if (parent != null && !parent.HasExited &&
                        !String.Equals(parent.MainModule.FileName, target, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("更新程序与当前客户端不匹配。");
                    if (parent != null && !parent.WaitForExit(60000)) throw new IOException("客户端仍在运行，更新未安装。");
                }
                var old = FileVersionInfo.GetVersionInfo(target);
                if (!String.Equals(old.ProductName, "路舟", StringComparison.Ordinal) ||
                    Normalize(new Version(old.FileMajorPart, old.FileMinorPart, old.FileBuildPart, old.FilePrivatePart)) >= version)
                    throw new IOException("无法识别待更新的客户端版本。");
                string prefix = Path.Combine(Path.GetDirectoryName(target), ".luzhou-" + Guid.NewGuid().ToString("N"));
                staged = prefix + ".tmp";
                backup = prefix + ".bak";
                File.Copy(payload, staged);
                VerifyPackage(staged, args[3], version);
                File.Replace(staged, target, backup);
                try
                {
                    using (var restarted = Process.Start(new ProcessStartInfo(target)
                    {
                        UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(target)
                    }))
                        if (restarted == null) throw new IOException("无法重新打开路舟。");
                }
                catch
                {
                    File.Replace(backup, target, null);
                    throw;
                }
                TryDelete(backup);
                TryDelete(payload);
                return 0;
            }
            catch (Exception error)
            {
                InstallerDialog.ReportFatal("更新未完成", error.Message,
                    backup != null && File.Exists(backup) ? "原版备份位于 " + backup : null);
                return 1;
            }
            finally { if (staged != null) TryDelete(staged); }
        }

        private async Task<string> ReadTextAsync(string uri, int limit)
        {
            using (var output = new MemoryStream())
            {
                await DownloadAsync(uri, output, limit);
                return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF');
            }
        }

        private async Task<long> DownloadAsync(string uri, Stream output, long limit)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.UserAgent.ParseAdd("Luzhou/0.8");
                using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                {
                    response.EnsureSuccessStatusCode();
                    if (response.Content.Headers.ContentLength > limit) throw new IOException("更新文件超出预期大小。");
                    long total = 0;
                    var buffer = new byte[81920];
                    using (var source = await response.Content.ReadAsStreamAsync())
                    using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(2)))
                    {
                        int count;
                        while ((count = await source.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) != 0)
                        {
                            total += count;
                            if (total > limit) throw new IOException("更新文件超出预期大小。");
                            await output.WriteAsync(buffer, 0, count, timeout.Token);
                        }
                    }
                    return total;
                }
            }
        }

        internal static string ReadChecksum(string manifest)
        {
            var hashes = Regex.Matches(manifest, @"(?m)^([0-9a-fA-F]{64})[ \t]+\*?(?:\./)?RouterFirmwareInstaller\.exe[ \t]*\r?$");
            if (hashes.Count != 1) throw new IOException("找不到唯一的更新包 SHA256 校验值。");
            return hashes[0].Groups[1].Value;
        }

        private static void VerifyPackage(string path, string hash, Version version)
        {
            if (!String.Equals(FileHash(path), hash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("更新包 SHA256 校验失败。");
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!String.Equals(info.ProductName, "路舟", StringComparison.Ordinal) ||
                new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) != version)
                throw new IOException("下载文件的产品或版本与发布信息不一致。");
        }

        private static string FileHash(string path)
        {
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        private static bool ReadVersion(string tag, out Version version)
        {
            version = null;
            if (tag == null || !Regex.IsMatch(tag, @"\Av?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") ||
                !Version.TryParse(tag.TrimStart('v'), out version)) return false;
            version = Normalize(version);
            return true;
        }

        private static Version Normalize(Version value)
        {
            return new Version(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Quote(string value) { return "\"" + value + "\""; }

        private sealed class Release
        {
            public string tag_name { get; set; }
            public bool prerelease { get; set; }
            public bool draft { get; set; }
            public Asset[] assets { get; set; }
        }

        private sealed class Asset
        {
            public string name { get; set; }
            public string state { get; set; }
            public long size { get; set; }
            public string digest { get; set; }
        }
    }

    internal sealed class PreparedUpdate
    {
        public readonly string Payload;
        public readonly string Hash;
        public readonly Version Version;

        public PreparedUpdate(string payload, string hash, Version version)
        {
            Payload = payload;
            Hash = hash;
            Version = version;
        }
    }

    internal sealed class AvailableUpdate
    {
        public readonly Version Version;
        public readonly string Tag;
        public readonly long Size;
        public readonly string GitHubDigest;
        public string DisplayVersion { get { return Version.ToString(Version.Revision == 0 ? 3 : 4); } }

        public AvailableUpdate(Version version, string tag, long size, string gitHubDigest)
        {
            Version = version;
            Tag = tag;
            Size = size;
            GitHubDigest = gitHubDigest;
        }
    }
}
