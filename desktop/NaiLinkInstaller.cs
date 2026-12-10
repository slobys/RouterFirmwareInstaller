using System.Linq;

namespace RouterFirmwareInstaller
{
    internal sealed class NaiLinkInstaller : OfflinePluginInstaller
    {
        public const string Version = "0.6.92";
        private const string Release = "https://github.com/slobys/NaiLink/releases/download/openwrt-v" + Version + "/";
        private const string OpenWrt = "https://downloads.openwrt.org/releases/25.12.6/";

        public NaiLinkInstaller(SshRemoteFiles remote, string settingsDirectory)
            : base(remote, settingsDirectory, "nailink", "NaiLinkOffline") { }

        public override string Name { get { return "NaiLink"; } }
        public override string PackageVersion { get { return Version + "-1"; } }
        public override string DownloadDescription { get { return "内置 dae 和依赖"; } }

        protected override bool Supports(Target target)
        {
            return target.Profile == "stock-x86_64" || target.Profile == "stock-aarch64_generic" ||
                target.Profile == "istore-r4s-known" || target.Profile == "istore-r4s-native";
        }

        protected override Asset[] Assets(Target target)
        {
            bool x86 = target.Profile == "stock-x86_64";
            string arch = x86 ? "x86_64" : "aarch64_generic";
            string kmods = OpenWrt + (x86 ? "targets/x86/64/kmods/6.12.112-1-b4125196ecec75391093e1e2edeba490/" :
                "targets/rockchip/armv8/kmods/6.12.112-1-5eacf764ba9415e5d7ff4aecb2e45c4d/");
            string rules = OpenWrt + "packages/" + arch + "/packages/";
            var assets = new[]
            {
                new Asset(Release, "daed-router-" + Version + "-" + arch + ".apk",
                    x86 ? "c460d963675cfd90b7036aa50b8618af7e26c38b2ae7c89ff5cd6a0baa01516f" : "48df133e6db4d641dea5cb8529e2cf48b9ccc371abb40a7db3411ccee0acb1e5"),
                new Asset(Release, "luci-app-daed-router-" + Version + ".apk", "53ef5359d4147149450ffbcc5caeec646b28f467f08b08e75682aafb8eae61bb"),
                new Asset(Release, "daed-check", "68cb4db28387a80066fe82a930a2d85f30f9b8b40683d00d85d1653dc62c0994"),
                new Asset(Release, x86 ? "btf-probe-x86_64" : "btf-probe-arm64",
                    x86 ? "c827094abe19170d359e4f7cf93d236df880674e813e7e9b3d57a02200eecf3e" : "4fdb69620cf1143e2437df1c7d902c50d3442a100cc5a467adb68db57a5123c8", "btf-probe"),
                new Asset(Release, x86 ? "nailink-btf-openwrt-25.12.6-x86-64.btf" : "nailink-btf-openwrt-25.12.6-rockchip-armv8.btf",
                    x86 ? "a08d2ee4e097193b01e267615035468dfbe87818c887e30670b9aa5d9e0a8c2c" : "c101048fd3294c88f4a3259a4e1c9594334e7f2789878708cbc03c0e45b60f4d", "kernel.btf"),
                new Asset(kmods, "kmod-sched-core-6.12.112-r1.apk",
                    x86 ? "114e5e95883b9c42a8739b1bc353565a444d9a16e101c203922b68395df0e2d5" : "5c8f3cd783c2a57fc061a0ba1c227ced0fc952264da6e56eee04fe76804a969a"),
                new Asset(kmods, "kmod-sched-bpf-6.12.112-r1.apk",
                    x86 ? "59b409488968975a4fbbfd4694bbdf0f59c6816eda1d1a56c7eeb549cccdd1ff" : "713dcde6a619961ca6614ec1a19c13ddaf4df3170bb6d7cc510df3c6a254bf36"),
                new Asset(kmods, "kmod-veth-6.12.112-r1.apk",
                    x86 ? "f55e0f08e507560cc21bc2d06140461376781fb5df7ea2c3f49637823f9dea40" : "a29e6491da870dda7453afe1125f57c5131e651538c7b57695ced89a5a33f2c4"),
                new Asset(rules, "v2ray-geoip-202610050438-r1.apk",
                    x86 ? "51a543e1b2b3ba4f58dceb4d5be2ce41e091296e8f01deb572884a2608924ce8" : "417d4c5a2b1bd19d66187ed1877f643f212c84effe5b9a1fdd4d05ea7510288f"),
                new Asset(rules, "v2ray-geosite-20261009101206-r1.apk",
                    x86 ? "1815594e7359c9f470b7fee8c49d6d70411d1e39689b78167ca699dfe895bcf1" : "74c953694674e133cb03b7c7b48b6677aafb616a090a8bf5f24f655cb8e12fbd")
            };
            return target.Profile == "istore-r4s-native"
                ? assets.Where(asset => asset.Name != "kernel.btf" && !asset.Name.StartsWith("kmod-", System.StringComparison.Ordinal)).ToArray()
                : assets;
        }

    }
}
