using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class FirmwareCatalog
    {
        public string generated { get; set; }
        public FirmwareSource openwrt { get; set; }
        public FirmwareSource istore { get; set; }
        public FirmwareSource immortalwrt { get; set; }

        public static FirmwareCatalog Load()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FirmwareCatalog"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var catalog = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }
                    .Deserialize<FirmwareCatalog>(reader.ReadToEnd());
                catalog.openwrt.Identify("OpenWrt", "downloads.openwrt.org", "https://firmware-selector.openwrt.org/");
                catalog.istore.Identify("iStoreOS", "fw.koolcenter.com", null);
                catalog.immortalwrt.Identify("ImmortalWrt", "downloads.immortalwrt.org", "https://firmware-selector.immortalwrt.org/");
                return catalog;
            }
        }
    }

    internal sealed class FirmwareSource
    {
        private static readonly string[] CommonDevices =
            { "generic", "friendlyarm_nanopi-r4s", "friendlyarm_nanopi-r5s", "friendlyarm_nanopi-r6s",
              "friendlyarm_nanopi-r2s", "rpi-5", "rpi-4", "glinet_gl-mt3000", "xiaomi_mi-router-ax3000t" };
        public string @base { get; set; }
        public string version { get; set; }
        public string site { get; set; }
        public FirmwareDevice[] devices { get; set; }
        internal string Name { get; private set; }
        internal string Selector { get; private set; }
        private string DownloadHost { get; set; }

        internal void Identify(string name, string downloadHost, string selector)
        {
            Name = name;
            DownloadHost = downloadHost;
            Selector = selector;
        }

        public IEnumerable<FirmwareDevice> Search(string input)
        {
            string query = CatalogText.Compact(input);
            if (Regex.IsMatch(query, "^(n100|n150|n200|n305|j4125|n5105|n6005)$"))
                return devices.Where(device => device.target == "x86/64" && (device.id == "generic" || device.id == "x86_64"));
            if (query.Length == 0)
                return devices.OrderBy(CommonRank).ThenBy(device => device.Name);

            string[] terms = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                .Select(CatalogText.Compact).Where(term => term.Length > 0).ToArray();
            return devices.Select(device => new { Device = device, Rank = device.Match(query, terms) })
                .Where(item => item.Rank > 0).OrderByDescending(item => item.Rank)
                .ThenByDescending(item => item.Device.images.Length > 0).ThenBy(item => item.Device.Name)
                .Select(item => item.Device);
        }

        private static int CommonRank(FirmwareDevice device)
        {
            if (device.id == "generic" && device.target != "x86/64") return CommonDevices.Length;
            int rank = Array.IndexOf(CommonDevices, device.id);
            return rank < 0 ? CommonDevices.Length : rank;
        }

        public Uri ImageUri(FirmwareDevice device, FirmwareImage image)
        {
            if (!Regex.IsMatch(image.name, @"\A[A-Za-z0-9_.+-]+\z")) throw new InvalidDataException("镜像文件名无效。");
            var url = new Uri(image.url ?? @base + device.target + "/" + Uri.EscapeDataString(image.name));
            if (url.Scheme != Uri.UriSchemeHttps || url.Host != DownloadHost)
                throw new InvalidDataException("该镜像不在受信任的发布目录中。");
            return url;
        }
    }

    internal sealed class FirmwareDevice
    {
        private string[] searchNames;
        private string[] searchFields;
        public string id { get; set; }
        public string[] names { get; set; }
        public string[] aliases { get; set; }
        public string[] boards { get; set; }
        public string[] tags { get; set; }
        public string[] variants { get; set; }
        public string target { get; set; }
        public string abi { get; set; }
        public string arch { get; set; }
        public string guide { get; set; }
        public string source { get; set; }
        public Dictionary<string, string> guides { get; set; }
        public string installNote { get; set; }
        public string listedVersion { get; set; }
        public FirmwareImage[] images { get; set; }

        internal string Name { get { return String.Join(" / ", names); } }
        internal bool IsX86 { get { return target.StartsWith("x86/", StringComparison.Ordinal); } }

        public override string ToString()
        {
            if (variants != null && variants.Length > 0) return Name + "  ·  " + String.Join(" / ", variants);
            return Name;
        }

        public int Match(string query, string[] terms)
        {
            if (searchFields == null)
            {
                searchNames = new[] { id }.Concat(names).Concat(aliases ?? new string[0])
                    .Concat(boards ?? new string[0]).Select(CatalogText.Compact).ToArray();
                searchFields = searchNames.Concat(new[] { target, abi, arch }.Concat(tags ?? new string[0])
                    .Select(CatalogText.Compact)).ToArray();
            }
            if (searchNames.Contains(query)) return 4;
            if (searchNames.Any(name => name.StartsWith(query, StringComparison.Ordinal))) return 3;
            if (searchFields.Any(value => value.Contains(query))) return 2;
            return terms.All(term => searchFields.Any(value => value.Contains(term))) ? 1 : 0;
        }

        public string Guide(string boot, FirmwareSource selectedSource)
        {
            string bootGuide;
            if (guides != null && guides.TryGetValue(boot, out bootGuide)) return bootGuide;
            if (selectedSource.site != null) return guide ?? source ?? selectedSource.site;
            if (IsX86 && selectedSource.Name == "OpenWrt") return "https://openwrt.org/docs/guide-user/installation/openwrt_x86";
            return selectedSource.Selector + "?id=" + Uri.EscapeDataString(id) +
                "&target=" + Uri.EscapeDataString(target) + "&version=" + Uri.EscapeDataString(selectedSource.version);
        }

        public IEnumerable<FirmwareImage> StartupImages(string boot, bool istore)
        {
            if (IsX86)
            {
                if (boot.Length == 0) return Enumerable.Empty<FirmwareImage>();
                return images.Where(image => image.IsDiskImage &&
                    image.type == (boot == "uefi" ? "combined-efi" : "combined"));
            }

            if (istore)
            {
                bool hasCardProcedure = Regex.IsMatch(id, @"\A(r(2s|3s|4s|4s-1g|5s|6s|76s)|rpi[45])\z");
                return hasCardProcedure ? images.Where(image => image.IsDiskImage &&
                    (image.type == "board-image" || image.type == "factory")) : Enumerable.Empty<FirmwareImage>();
            }

            if (target.StartsWith("bcm27xx/", StringComparison.Ordinal))
                return images.Where(image => image.IsDiskImage && image.type == "factory");
            if (target == "rockchip/armv8" && Regex.IsMatch(id, @"\Afriendlyarm_nanopi-r(2s|4s|4s-enterprise|5s|6s)\z"))
                return images.Where(image => image.IsDiskImage && (image.type == "sysupgrade" || image.type == "sdcard"));
            return Enumerable.Empty<FirmwareImage>();
        }
    }

    internal sealed class FirmwareImage
    {
        public string name { get; set; }
        public string sha256 { get; set; }
        public string type { get; set; }
        public string filesystem { get; set; }
        public string url { get; set; }
        public string version { get; set; }
        public long size { get; set; }

        internal bool IsDiskImage
        {
            get { return Regex.IsMatch(name, @"\.img(?:\.gz)?\z", RegexOptions.IgnoreCase) &&
                    Regex.IsMatch(sha256, @"\A[a-f0-9]{64}\z", RegexOptions.IgnoreCase); }
        }

        public override string ToString() { return name; }
    }

    internal static class CatalogText
    {
        public static string Compact(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            value = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
                .Replace("树莓派", "raspberrypi").Replace("友善电子", "friendlyarm")
                .Replace("friendlyelec", "friendlyarm").Replace("小米", "xiaomi").Replace("红米", "redmi");
            return new string(value.Where(Char.IsLetterOrDigit).ToArray());
        }
    }
}
