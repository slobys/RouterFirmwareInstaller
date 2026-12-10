using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace RouterFirmwareInstaller
{
    internal sealed class LuciPluginInstaller : OfflinePluginInstaller
    {
        private readonly string id, name, version, downloads;

        public LuciPluginInstaller(SshRemoteFiles remote, string directory, string id, string name, string version, string downloads)
            : base(remote, directory, id, "LuciPluginOffline")
        {
            this.id = id;
            this.name = name;
            this.version = version;
            this.downloads = downloads;
        }

        public override string Name { get { return name; } }
        public override string LuciName { get { return id == "passwall2" ? "PassWall 2" : name; } }
        public override string PackageVersion { get { return version; } }
        public override string DownloadDescription { get { return downloads; } }
        public override string InstallNote
        {
            get { return "首次安装后代理保持关闭。若安装需要切换至 dnsmasq-full，DNS/DHCP 可能短暂重启。"; }
        }
        public override string UnsupportedDescription
        {
            get { return "该设备暂无匹配的离线安装组合。请核对固件版本、架构、LuCI 和防火墙依赖。"; }
        }

        protected override bool Supports(Target target)
        {
            return !String.IsNullOrEmpty(target.Profile) && Assets(target).Length > 0;
        }

        protected override Asset[] Assets(Target target)
        {
            int separator = target.Profile.IndexOf('-');
            string arch = target.Profile.Substring(separator + 1);
            bool stock = target.Profile.StartsWith("stock-", StringComparison.Ordinal);
            if (id == "passwall2" && (arch == "x86_64" || arch == "aarch64_generic") && (stock || target.Profile.StartsWith("existing-", StringComparison.Ordinal)))
            {
                return Rows("PassWall2Packages")
                    .Where(fields => fields[0] == "all" || fields[0] == arch || (stock && fields[0] == target.Profile))
                    .Select(fields => new Asset(fields[1], fields[2], fields[3])).ToArray();
            }
            bool openWrtPackages = stock || target.Profile.StartsWith("existing-", StringComparison.Ordinal);
            return Rows("LuciPluginPackages").Where(fields => fields[0] == id &&
                (fields[1] == "release-" + arch || (openWrtPackages && fields[1] == "userspace-" + arch) || fields[1] == target.Profile))
                .Select(fields => new Asset(fields[2], fields[3], fields[4], fields[5])).ToArray();
        }

        private static string[][] Rows(string resource)
        {
            using (var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)))
                return reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !line.StartsWith("#", StringComparison.Ordinal)).Select(line => line.Split('\t')).ToArray();
        }
    }
}
