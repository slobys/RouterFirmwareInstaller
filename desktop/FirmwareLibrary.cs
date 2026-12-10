using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class SavedFirmware
    {
        public string Source { get; set; }
        public string DeviceId { get; set; }
        public string Target { get; set; }
        public string DeviceName { get; set; }
        public string Release { get; set; }
        public FirmwareImage Image { get; set; }
        public DateTime DownloadedUtc { get; set; }
        [ScriptIgnore]
        public long Bytes { get; set; }

        internal bool Matches(FirmwareSource source, FirmwareDevice device)
        {
            return Source == source.Name && DeviceId == device.id && Target == device.target;
        }

        internal bool MatchesImage(FirmwareImage image)
        {
            return Image.name == image.name && String.Equals(Image.sha256, image.sha256, StringComparison.OrdinalIgnoreCase);
        }

        [ScriptIgnore]
        public string Heading
        {
            get { return Source + "  ·  " + (String.IsNullOrEmpty(Image.version) ? Release : Image.version) + "  ·  " + DeviceName; }
        }

        [ScriptIgnore]
        public string Details
        {
            get { return Image.name + "  ·  " + FormatSize(Bytes); }
        }

        internal static string FormatSize(long bytes)
        {
            return bytes >= 1073741824 ? (bytes / 1073741824d).ToString("0.00", CultureInfo.CurrentCulture) + " GiB" :
                (bytes / 1048576d).ToString("0.0", CultureInfo.CurrentCulture) + " MiB";
        }
    }

    internal sealed class FirmwareLibrary
    {
        private const string Manifest = "firmware.json";
        private static readonly Regex FolderName = new Regex(@"\A[a-f0-9]{64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ImageName = new Regex(@"\A[A-Za-z0-9_.+-]+\.img(?:\.gz)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private readonly string directory;

        public FirmwareLibrary(string directory)
        {
            this.directory = Path.GetFullPath(directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RouterFirmwareInstaller", "firmware"));
        }

        private static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = 32768 }; }

        private static bool Valid(SavedFirmware item)
        {
            return item != null && !String.IsNullOrWhiteSpace(item.Source) && !String.IsNullOrWhiteSpace(item.Target) &&
                !String.IsNullOrWhiteSpace(item.DeviceId) && !String.IsNullOrWhiteSpace(item.DeviceName) && item.Image != null &&
                item.Image.name != null && ImageName.IsMatch(item.Image.name) && item.Image.sha256 != null &&
                item.Image.IsDiskImage && item.Image.size >= 0 && item.Image.size <= 2L * 1024 * 1024 * 1024;
        }

        private string EntryFolder(SavedFirmware item)
        {
            if (!Valid(item)) throw new InvalidDataException("已下载镜像信息无效。");
            using (var sha = SHA256.Create())
            {
                string identity = String.Join("\n", item.Source, item.Target, item.DeviceId, item.Image.name, item.Image.sha256.ToLowerInvariant());
                string key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "").ToLowerInvariant();
                return Path.Combine(directory, key);
            }
        }

        private static bool RegularPath(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }

        private SavedFirmware Read(string folder)
        {
            try
            {
                if (!Directory.Exists(folder) || !RegularPath(folder)) return null;
                var manifest = new FileInfo(Path.Combine(folder, Manifest));
                if (!manifest.Exists || manifest.Length > 32768 || !RegularPath(manifest.FullName)) return null;
                var item = Serializer().Deserialize<SavedFirmware>(File.ReadAllText(manifest.FullName, Encoding.UTF8));
                if (!Valid(item) || !String.Equals(folder, EntryFolder(item), StringComparison.OrdinalIgnoreCase)) return null;
                string path = Path.Combine(folder, item.Image.name);
                var image = new FileInfo(path);
                if (!image.Exists || !RegularPath(path)) return null;
                item.Bytes = image.Length;
                return item;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        public SavedFirmware[] List()
        {
            if (!Directory.Exists(directory)) return new SavedFirmware[0];
            try
            {
                return Directory.GetDirectories(directory).Where(folder => FolderName.IsMatch(Path.GetFileName(folder)))
                    .Select(Read).Where(item => item != null).OrderByDescending(item => item.DownloadedUtc).ToArray();
            }
            catch (IOException) { return new SavedFirmware[0]; }
            catch (UnauthorizedAccessException) { return new SavedFirmware[0]; }
        }

        public SavedFirmware Find(SavedFirmware image) { return Read(EntryFolder(image)); }

        public string GetImagePath(SavedFirmware item)
        {
            var folder = EntryFolder(item);
            if (Read(folder) == null) throw new FileNotFoundException("已下载的镜像文件不存在。");
            return Path.Combine(folder, item.Image.name);
        }

        public string CreateStage()
        {
            Directory.CreateDirectory(directory);
            return Directory.CreateDirectory(Path.Combine(directory, "." + Guid.NewGuid().ToString("N"))).FullName;
        }

        public string Store(SavedFirmware item, string stage)
        {
            string folder = EntryFolder(item);
            string metadata = Path.Combine(stage, Manifest);
            File.WriteAllText(metadata, Serializer().Serialize(item), new UTF8Encoding(false));
            try { Directory.Move(stage, folder); }
            catch (IOException)
            {
                if (!Directory.Exists(folder) || !RegularPath(folder)) throw;
                MoveVerifiedFile(Path.Combine(stage, item.Image.name), Path.Combine(folder, item.Image.name));
                MoveVerifiedFile(metadata, Path.Combine(folder, Manifest));
            }
            return Path.Combine(folder, item.Image.name);
        }

        private static void MoveVerifiedFile(string from, string to)
        {
            if (File.Exists(to))
            {
                if (!RegularPath(to)) throw new IOException("镜像缓存文件位置已变更。");
                File.Replace(from, to, null);
            }
            else File.Move(from, to);
        }

        public void Remove(SavedFirmware item)
        {
            string folder = EntryFolder(item);
            string path = GetImagePath(item);
            File.Delete(path);
            File.Delete(Path.Combine(folder, Manifest));
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }

        public static void CleanStage(string stage, string name)
        {
            if (!Directory.Exists(stage)) return;
            try
            {
                File.Delete(Path.Combine(stage, name));
                File.Delete(Path.Combine(stage, Manifest));
                Directory.Delete(stage);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
