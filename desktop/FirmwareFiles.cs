using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal sealed class FirmwareFiles : IDisposable
    {
        private readonly string directory;
        private readonly HttpClient client;
        public FirmwareLibrary Library { get; private set; }

        public FirmwareFiles() : this(null, new HttpClientHandler { AllowAutoRedirect = false }) { }

        internal FirmwareFiles(string libraryDirectory, HttpMessageHandler downloadHandler)
        {
            directory = Path.Combine(Path.GetTempPath(), "RouterFirmware-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            Library = new FirmwareLibrary(libraryDirectory);
            client = new HttpClient(downloadHandler);
            client.Timeout = TimeSpan.FromMinutes(2);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RouterFirmwareInstaller/0.1");
        }

        public async Task<string> PrepareAsync(FirmwareSource source, FirmwareDevice device, FirmwareImage image,
            string localFile, IProgress<int> progress, CancellationToken cancellation)
        {
            Uri url = source.ImageUri(device, image);
            if (localFile != null) return await PrepareLocalAsync(image, localFile, progress, cancellation);

            var record = Describe(source, device, image);
            var cached = Library.Find(record);
            if (cached != null)
            {
                try { return await PrepareSavedAsync(cached, progress, cancellation); }
                catch (InvalidDataException) { }
                catch (FileNotFoundException) { }
            }

            cancellation.ThrowIfCancellationRequested();
            string stage = Library.CreateStage();
            try
            {
                using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation))
                {
                    response.EnsureSuccessStatusCode();
                    using (var stream = await response.Content.ReadAsStreamAsync())
                        await CopyVerifiedAsync(stream, response.Content.Headers.ContentLength, Path.Combine(stage, image.name),
                            image, progress, cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
                string saved = Library.Store(record, stage);
                progress.Report(100);
                return saved;
            }
            finally { FirmwareLibrary.CleanStage(stage, image.name); }
        }

        public SavedFirmware FindSaved(FirmwareSource source, FirmwareDevice device, FirmwareImage image)
        {
            return Library.Find(Describe(source, device, image));
        }

        private static SavedFirmware Describe(FirmwareSource source, FirmwareDevice device, FirmwareImage image)
        {
            return new SavedFirmware
            {
                Source = source.Name, DeviceId = device.id, DeviceName = device.Name, Target = device.target,
                Release = source.version, Image = image, DownloadedUtc = DateTime.UtcNow
            };
        }

        public async Task<string> PrepareSavedAsync(SavedFirmware image, IProgress<int> progress, CancellationToken cancellation)
        {
            string path = Library.GetImagePath(image);
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true))
                await VerifyAsync(input, input.Length, null, image.Image, progress, cancellation);
            progress.Report(100);
            return path;
        }

        private async Task<string> PrepareLocalAsync(FirmwareImage image, string localFile, IProgress<int> progress, CancellationToken cancellation)
        {
            string output = Path.Combine(directory, image.name);
            string partial = output + ".part";
            try
            {
                using (var input = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true))
                    await CopyVerifiedAsync(input, input.Length, partial, image, progress, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (File.Exists(output)) File.Replace(partial, output, null);
                else File.Move(partial, output);
                progress.Report(100);
                return output;
            }
            finally
            {
                if (File.Exists(partial)) File.Delete(partial);
            }
        }

        private static async Task CopyVerifiedAsync(Stream input, long? length, string partial, FirmwareImage image,
            IProgress<int> progress, CancellationToken cancellation)
        {
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 128, true))
                await VerifyAsync(input, length, file, image, progress, cancellation);
        }

        private static async Task VerifyAsync(Stream input, long? length, Stream output, FirmwareImage image,
            IProgress<int> progress, CancellationToken cancellation)
        {
            const long maxBytes = 2L * 1024 * 1024 * 1024;
            if (length.HasValue && (length.Value <= 0 || length.Value > maxBytes || (image.size > 0 && length.Value != image.size)))
                throw new InvalidDataException("文件长度与所选镜像不符。");
            var buffer = new byte[1024 * 128];
            long written = 0;
            int reported = -1;
            using (var sha = SHA256.Create())
            {
                int count;
                while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0)
                {
                    written += count;
                    if (written > maxBytes || (length.HasValue && written > length.Value) || (image.size > 0 && written > image.size))
                        throw new InvalidDataException("下载或读取的数据超过镜像大小。");
                    if (output != null) await output.WriteAsync(buffer, 0, count, cancellation);
                    sha.TransformBlock(buffer, 0, count, null, 0);
                    if (length > 0)
                    {
                        int percentage = (int)Math.Min(99, written * 100 / length.Value);
                        if (percentage != reported) { progress.Report(percentage); reported = percentage; }
                    }
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                if (written == 0 || (length.HasValue && written != length.Value) || (image.size > 0 && written != image.size) ||
                    !String.Equals(ToHex(sha.Hash), image.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 校验失败，文件与所选官方镜像不符。");
            }
        }

        public async Task<StagedImage> PrepareFirstBootAsync(string imagePath, FirmwareImage firmware,
            FirstBootSettings settings, CancellationToken cancellation)
        {
            string path = Path.Combine(directory, "router-firstboot-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".img");
            try
            {
                string digest = await Task.Run(() =>
                {
                    using (var input = File.OpenRead(imagePath))
                        return FirstBootImage.Create(input, firmware, path, settings, cancellation);
                }, cancellation);
                return new StagedImage(path, digest, true);
            }
            catch
            {
                if (File.Exists(path)) File.Delete(path);
                throw;
            }
        }

        public Task<StagedImage> PrepareRawAsync(string imagePath, string digest, long capacity, CancellationToken cancellation)
        {
            return Task.Run(() =>
            {
                if (imagePath.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                {
                    RawMedia.CheckLength(new FileInfo(imagePath).Length, capacity);
                    return new StagedImage(imagePath, digest, false);
                }
                string path = Path.Combine(directory, "router-raw-" + Guid.NewGuid().ToString("N") + ".img");
                try
                {
                    using (var input = File.OpenRead(imagePath))
                    {
                        RawMedia.CheckImage(input, digest);
                        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var sha = SHA256.Create())
                        {
                            var buffer = new byte[RawMedia.BufferSize];
                            long length = 0;
                            int count;
                            while ((count = gzip.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                length += count;
                                if (length > capacity) throw new IOException("目标介质容量小于解压后的镜像。");
                                if (length > RawMedia.MaxSize) throw new InvalidDataException("解压后的镜像超过大小上限。");
                                output.Write(buffer, 0, count);
                                sha.TransformBlock(buffer, 0, count, null, 0);
                            }
                            RawMedia.CheckLength(length, capacity);
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            return new StagedImage(path, ToHex(sha.Hash), true);
                        }
                    }
                }
                catch
                {
                    if (File.Exists(path)) File.Delete(path);
                    throw;
                }
            }, cancellation);
        }

        internal static string HashFile(string path)
        {
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create()) return ToHex(sha.ComputeHash(file));
        }

        private static string ToHex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }

        public void Dispose()
        {
            client.Dispose();
            try
            {
                foreach (string path in Directory.GetFiles(directory)) File.Delete(path);
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class StagedImage : IDisposable
    {
        internal string Path { get; private set; }
        internal string Digest { get; private set; }

        private readonly bool temporary;

        internal StagedImage(string path, string digest, bool temporary) { Path = path; Digest = digest; this.temporary = temporary; }

        public void Dispose()
        {
            if (!temporary) return;
            try { File.Delete(Path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
