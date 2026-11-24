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

        public FirmwareFiles()
        {
            directory = Path.Combine(Path.GetTempPath(), "RouterFirmware-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            client.Timeout = TimeSpan.FromMinutes(2);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RouterFirmwareInstaller/0.1");
        }

        public async Task<string> PrepareAsync(FirmwareSource source, FirmwareDevice device, FirmwareImage image,
            string localFile, IProgress<int> progress, CancellationToken cancellation)
        {
            Uri url = source.ImageUri(device, image);
            string output = Path.Combine(directory, image.name);
            if (localFile == null && File.Exists(output))
            {
                if (String.Equals(await Task.Run(() => HashFile(output), cancellation), image.sha256, StringComparison.OrdinalIgnoreCase))
                {
                    progress.Report(100);
                    return output;
                }
                File.Delete(output);
            }
            string partial = output + ".part";
            try
            {
                if (localFile == null)
                {
                    using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var stream = await response.Content.ReadAsStreamAsync())
                            await CopyVerifiedAsync(stream, response.Content.Headers.ContentLength, partial, image, progress, cancellation);
                    }
                }
                else
                {
                    using (var input = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true))
                        await CopyVerifiedAsync(input, input.Length, partial, image, progress, cancellation);
                }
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
            const long maxBytes = 2L * 1024 * 1024 * 1024;
            if (length.HasValue && (length.Value <= 0 || length.Value > maxBytes || (image.size > 0 && length.Value != image.size)))
                throw new InvalidDataException("文件长度与所选镜像不符。");
            var buffer = new byte[1024 * 128];
            long written = 0;
            int reported = -1;
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true))
            using (var sha = SHA256.Create())
            {
                int count;
                while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation)) > 0)
                {
                    written += count;
                    if (written > maxBytes || (length.HasValue && written > length.Value) || (image.size > 0 && written > image.size))
                        throw new InvalidDataException("下载或读取的数据超过镜像大小。");
                    await file.WriteAsync(buffer, 0, count, cancellation);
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
