using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class FirstBootSettings
    {
        private readonly string password;
        private readonly string address;
        private readonly string mask;
        private readonly uint dhcpStart;
        private readonly uint dhcpLimit;
        private string pppoeUser;
        private string pppoePassword;

        internal bool IsEmpty { get { return address.Length == 0 && password.Length == 0 && !HasPppoe; } }
        internal bool HasPassword { get { return password.Length > 0; } }
        internal bool HasPppoe { get { return pppoeUser != null; } }
        internal string ManageUrl { get { return address.Length == 0 ? "" : "http://" + address + "/"; } }

        internal SecureString SshPassword()
        {
            if (!HasPassword) return null;
            var secret = new SecureString();
            foreach (char character in password) secret.AppendChar(character);
            secret.MakeReadOnly();
            return secret;
        }

        private FirstBootSettings(string address, string mask, uint dhcpStart, uint dhcpLimit, string password)
        {
            this.address = address;
            this.mask = mask;
            this.dhcpStart = dhcpStart;
            this.dhcpLimit = dhcpLimit;
            this.password = password;
        }

        internal static FirstBootSettings Parse(string cidr, string password, string confirmation)
        {
            if (password != confirmation) throw new FormatException("两次输入的后台密码不一致。");
            if (password.Length > 0 && (password.Length < 8 || Encoding.UTF8.GetByteCount(password) > 128 ||
                                        password.Any(Char.IsControl)))
                throw new FormatException("后台密码需要至少 8 个字符，最多 128 个 UTF-8 字节，且不能包含控制字符。");

            cidr = cidr.Trim();
            if (cidr.Length == 0) return new FirstBootSettings("", "", 0, 0, password);

            string[] parts = cidr.Split('/');
            string[] octets = parts[0].Split('.');
            int prefix = 24;
            if (octets.Length != 4 || parts.Length > 2 || (parts.Length == 2 &&
                (!Int32.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix < 1 || prefix > 30)))
                throw new FormatException("请输入有效的 IPv4 地址和前缀，例如 192.168.8.1/24。");

            uint ip = 0;
            foreach (string part in octets)
            {
                byte octet;
                if (!Byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out octet))
                    throw new FormatException("请输入有效的 IPv4 地址，例如 192.168.8.1。");
                ip = (ip << 8) | octet;
            }
            uint first = ip >> 24;
            if (first == 0 || first == 127 || first >= 224 || (ip >> 16) == 0xA9FE)
                throw new FormatException("该 IPv4 地址属于保留范围，请选择可用的局域网地址。");

            uint netmask = UInt32.MaxValue << (32 - prefix);
            uint broadcastOffset = ~netmask;
            uint routerOffset = ip & broadcastOffset;
            if (routerOffset == 0 || routerOffset == broadcastOffset)
                throw new FormatException("管理地址不能使用网段的网络地址或广播地址。");

            uint lower = routerOffset - 1;
            uint upper = broadcastOffset - routerOffset - 1;
            uint start = upper >= lower ? routerOffset + 1 : 1;
            uint limit = Math.Min(150, Math.Max(lower, upper));
            if (broadcastOffset > 249 && (routerOffset < 100 || routerOffset > 249)) { start = 100; limit = 150; }
            return new FirstBootSettings(IPv4(ip), IPv4(netmask), start, limit, password);
        }

        private static string IPv4(uint value)
        {
            return String.Join(".", new[] { value >> 24, (value >> 16) & 255, (value >> 8) & 255, value & 255 }
                .Select(octet => octet.ToString(CultureInfo.InvariantCulture)));
        }

        internal void SetPppoe(string username, string broadbandPassword)
        {
            if (String.IsNullOrWhiteSpace(username) || String.IsNullOrWhiteSpace(broadbandPassword))
                throw new FormatException("请填写运营商提供的宽带账号和拨号密码。");
            if (Encoding.UTF8.GetByteCount(username) > 128 || Encoding.UTF8.GetByteCount(broadbandPassword) > 128 ||
                username.Any(Char.IsControl) || broadbandPassword.Any(Char.IsControl))
                throw new FormatException("宽带账号和密码每项最多 128 个 UTF-8 字节，不能包含控制字符。");
            pppoeUser = username;
            pppoePassword = broadbandPassword;
        }

        private static string ShellValue(string value)
        {
            return "'" + value.Replace("'", "'\\''") + "'";
        }

        internal byte[] Script()
        {
            var script = new StringBuilder("#!/bin/sh\n");
            if (HasPassword)
            {
                string hash = Sha512Crypt.Create(password);
                script.Append("grep -q '^root:' /etc/shadow || exit 1\n" +
                              "shadow=$(mktemp /etc/.router-shadow.XXXXXX) || exit 1\n" +
                              "if ! sed 's|^root:[^:]*:|root:").Append(hash).Append(":|' /etc/shadow > \"$shadow\" ||\n" +
                              "   ! chmod 600 \"$shadow\" || ! mv -f \"$shadow\" /etc/shadow; then\n" +
                              "    rm -f \"$shadow\"\n    exit 1\nfi\n");
            }
            if (address.Length > 0)
            {
                script.Append("[ \"$(uci -q get network.lan)\" = interface ] || exit 1\n" +
                              "lan_proto=$(uci -q get network.lan.proto)\n" +
                              "case \"$lan_proto\" in static|dhcp) ;; *) exit 1 ;; esac\n" +
                              "uci -q set network.lan.ipaddr='").Append(address).Append("' || exit 1\n" +
                              "uci -q set network.lan.netmask='").Append(mask).Append("' || exit 1\n" +
                              "if [ \"$lan_proto\" = dhcp ]; then uci -q set network.lan.proto=static || exit 1; fi\n" +
                              "uci -q commit network || exit 1\n" +
                              "if [ \"$(uci -q get dhcp.lan)\" = dhcp ]; then\n" +
                              "    uci -q set dhcp.lan.start='").Append(dhcpStart.ToString(CultureInfo.InvariantCulture)).Append("' || exit 1\n" +
                              "    uci -q set dhcp.lan.limit='").Append(dhcpLimit.ToString(CultureInfo.InvariantCulture)).Append("' || exit 1\n" +
                              "    uci -q commit dhcp || exit 1\nfi\n");
            }
            if (HasPppoe)
            {
                script.Append("wan_type=$(uci -q get network.wan)\n" +
                              "wan_device=$(uci -q get network.wan.device || uci -q get network.wan.ifname)\n" +
                              "assign_wan=0\n" +
                              "if [ -z \"$wan_device\" ] && [ \"$(uname -m)\" = x86_64 ]; then\n" +
                              "    used_ports=$(uci -q show network | sed -n '/\\.\\(device\\|ports\\|ifname\\)=/s/^[^=]*=//p' | tr \"'\\n\" '  ')\n" +
                              "    for link in /sys/class/net/*; do\n" +
                              "        [ -d \"$link/device\" ] && [ \"$(cat \"$link/type\")\" = 1 ] &&\n" +
                              "            [ ! -e \"$link/phy80211\" ] && [ ! -e \"$link/wireless\" ] && [ ! -L \"$link/master\" ] || continue\n" +
                              "        port=${link##*/}\n" +
                              "        case \" $used_ports \" in *\" $port \"*) continue ;; esac\n" +
                              "        if [ -n \"$wan_device\" ]; then wan_device=; break; fi\n" +
                              "        wan_device=$port\n" +
                              "    done\n" +
                              "    [ -n \"$wan_device\" ] && assign_wan=1\n" +
                              "fi\n" +
                              "for plugin in /usr/lib/pppd/*/pppoe.so; do [ -f \"$plugin\" ] && break; done\n" +
                              "if { [ \"$wan_type\" != interface ] && { [ -n \"$wan_type\" ] || [ \"$assign_wan\" != 1 ]; }; } ||\n" +
                              "   [ -z \"$wan_device\" ] ||\n" +
                              "   [ ! -x /usr/sbin/pppd ] || [ ! -f \"$plugin\" ]; then\n" +
                              "    logger -t router-installer 'PPPoE preset requires an unambiguous WAN port and the PPPoE driver'\n" +
                              "    exit 1\nfi\n" +
                              "apply_router_pppoe() {\n" +
                              "    if [ \"$assign_wan\" = 1 ]; then\n" +
                              "        uci -q set network.wan=interface && uci -q set \"network.wan.device=$wan_device\" || return 1\n" +
                              "    fi\n" +
                              "    uci -q set network.wan.proto=pppoe &&\n" +
                              "    uci -q set network.wan.auto=1 &&\n" +
                              "    uci -q set network.wan.username=").Append(ShellValue(pppoeUser)).Append(" &&\n" +
                              "    uci -q set network.wan.password=").Append(ShellValue(pppoePassword)).Append(" &&\n" +
                              "    uci -q commit network\n" +
                              "}\n" +
                              "if ! apply_router_pppoe; then\n" +
                              "    uci -q revert network.wan\n" +
                              "    logger -t router-installer 'Could not save the PPPoE preset'\n" +
                              "    exit 1\nfi\n");

                // Defaults run during boot. Reconcile netifd once it is available without cycling WAN.
                script.Append("(\n" +
                              "    ubus -t 45 wait_for network || exit 0\n" +
                              "    [ \"$(uci -q get network.wan.proto)\" = pppoe ] || exit 0\n" +
                              "    state=$(ubus -t 3 call network.interface.wan status 2>/dev/null) &&\n" +
                              "        [ \"$(printf '%s' \"$state\" | jsonfilter -e '@.proto' -e '@.up')\" = \"pppoe\ntrue\" ] && exit 0\n" +
                              "    ubus -t 5 call network reload && ubus -t 5 call network.interface.wan up ||\n" +
                              "        logger -t router-installer 'Could not apply the PPPoE preset'\n" +
                              ") </dev/null >/dev/null 2>&1 &\n");
            }
            script.Append("exit 0\n#\n"); // The remainder of the allocated block is a shell comment.
            return Encoding.UTF8.GetBytes(script.ToString());
        }
    }

    internal static class Sha512Crypt
    {
        // SHA512-crypt for Linux /etc/shadow. The base64 alphabet and output
        // permutation differ from RFC 4648 base64.
        private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
        private const int Rounds = 20000;

        internal static string Create(string password)
        {
            var random = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
            return Hash(password, new string(random.Select(value => Alphabet[value & 63]).ToArray()));
        }

        internal static string Hash(string value, string saltText)
        {
            byte[] password = Encoding.UTF8.GetBytes(value);
            byte[] salt = Encoding.ASCII.GetBytes(saltText);
            try
            {
                using (var sha = SHA512.Create())
                {
                    byte[] alternate = sha.ComputeHash(Concat(password, salt, password));
                    byte[] digest;
                    using (var initial = new MemoryStream())
                    {
                        Put(initial, password);
                        Put(initial, salt);
                        Put(initial, Repeat(alternate, password.Length));
                        for (int count = password.Length; count > 0; count >>= 1)
                            Put(initial, (count & 1) != 0 ? alternate : password);
                        digest = sha.ComputeHash(initial.ToArray());
                    }

                    byte[] p = Repeat(sha.ComputeHash(Repeat(password, password.Length * password.Length)), password.Length);
                    byte[] s = Repeat(sha.ComputeHash(Repeat(salt, salt.Length * (16 + digest[0]))), salt.Length);
                    for (int i = 0; i < Rounds; i++)
                    {
                        bool odd = (i & 1) != 0;
                        digest = sha.ComputeHash(Concat(odd ? p : digest, i % 3 == 0 ? null : s, i % 7 == 0 ? null : p, odd ? digest : p));
                    }

                    var result = new StringBuilder("$6$rounds=" + Rounds.ToString(CultureInfo.InvariantCulture) + "$" + saltText + "$");
                    for (int i = 0; i < 21; i += 3)
                    {
                        Append(result, digest[i], digest[i + 21], digest[i + 42], 4);
                        Append(result, digest[i + 22], digest[i + 43], digest[i + 1], 4);
                        Append(result, digest[i + 44], digest[i + 2], digest[i + 23], 4);
                    }
                    Append(result, 0, 0, digest[63], 2);
                    return result.ToString();
                }
            }
            finally { Array.Clear(password, 0, password.Length); }
        }

        private static byte[] Repeat(byte[] value, int length)
        {
            var output = new byte[length];
            for (int i = 0; i < length; i += value.Length)
                Buffer.BlockCopy(value, 0, output, i, Math.Min(value.Length, length - i));
            return output;
        }

        private static byte[] Concat(params byte[][] values)
        {
            var output = new byte[values.Sum(value => value == null ? 0 : value.Length)];
            int offset = 0;
            foreach (byte[] value in values)
            {
                if (value == null) continue;
                Buffer.BlockCopy(value, 0, output, offset, value.Length);
                offset += value.Length;
            }
            return output;
        }

        private static void Put(Stream stream, byte[] data) { stream.Write(data, 0, data.Length); }

        private static void Append(StringBuilder output, byte high, byte middle, byte low, int count)
        {
            int value = (high << 16) | (middle << 8) | low;
            for (int i = 0; i < count; i++, value >>= 6) output.Append(Alphabet[value & 63]);
        }
    }

    internal static class FirstBootImage
    {
        private const int Sector = 512;
        private const int ScriptBlock = 4096;
        private const int TemplateBytes = 16 * 1024 * 1024;
        private static readonly byte[] ScriptSlot = Encoding.ASCII.GetBytes("ROUTER_FIRMWARE_PRESET_V1\n");
        private static readonly Lazy<Dictionary<string, FirstBootProfile>> Profiles =
            new Lazy<Dictionary<string, FirstBootProfile>>(LoadProfiles);

        private static Dictionary<string, FirstBootProfile> LoadProfiles()
        {
            using (var data = Assembly.GetExecutingAssembly().GetManifestResourceStream("FirstBootProfiles"))
            using (var gzip = new GZipStream(data, CompressionMode.Decompress))
            using (var reader = new StreamReader(gzip, Encoding.UTF8))
                return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }
                    .Deserialize<FirstBootProfile[]>(reader.ReadToEnd())
                    .ToDictionary(row => row.sha256, StringComparer.OrdinalIgnoreCase);
        }

        private static FirstBootProfile Find(FirmwareImage image)
        {
            FirstBootProfile profile;
            return image != null && image.sha256 != null && Profiles.Value.TryGetValue(image.sha256, out profile) &&
                profile.name == image.name ? profile : null;
        }

        internal static bool Supports(FirmwareImage image)
        {
            return Find(image) != null;
        }

        internal static bool SupportsPppoe(FirmwareImage image)
        {
            var profile = Find(image);
            return profile != null && profile.pppoe;
        }

        internal static string Create(FileStream original, FirmwareImage firmware, string output, FirstBootSettings settings, CancellationToken cancellation)
        {
            var profile = Find(firmware);
            if (profile == null || settings.IsEmpty) throw new InvalidOperationException("所选镜像没有可用的首次启动预设。");
            if (settings.HasPppoe && !profile.pppoe) throw new InvalidOperationException("所选镜像没有可用的 PPPoE 预设。");
            using (var sha = SHA256.Create())
                if (!String.Equals(BitConverter.ToString(sha.ComputeHash(original)).Replace("-", ""), profile.sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("制作预设前，官方镜像重新校验失败。");

            cancellation.ThrowIfCancellationRequested();
            original.Position = 0;
            using (var image = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var gzip = new GZipStream(original, CompressionMode.Decompress, true)) CopyDisk(gzip, image, profile.rawSize, cancellation);
                byte[] script = PadScript(settings.Script());
                cancellation.ThrowIfCancellationRequested();
                if (profile.method == "overlay") WriteOverlay(image, profile, script);
                else if (profile.method == "backup") WriteBootBackup(image, profile, script);
                else throw new InvalidDataException("首次启动配置方式无效。");
                image.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            return FirmwareFiles.HashFile(output);
        }

        private static void CopyDisk(Stream source, Stream output, long size, CancellationToken cancellation)
        {
            var buffer = new byte[1024 * 256];
            int count;
            while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if (output.Length + count > size) throw new InvalidDataException("原始镜像布局超出此预设的验证范围。");
                output.Write(buffer, 0, count);
            }
            if (output.Length != size) throw new InvalidDataException("原始镜像解压长度与已核对的版本不符。");
        }

        private static void WriteOverlay(FileStream image, FirstBootProfile profile, byte[] script)
        {
            if (profile.offset < Sector || profile.length < TemplateBytes ||
                Encoding.ASCII.GetString(ReadAt(image, profile.offset, 8)) != "RESET000")
                throw new InvalidDataException("镜像的配置分区状态与官方空白布局不符。");
            byte[] overlay = Overlay(script);
            image.Position = profile.offset;
            image.Write(overlay, 0, overlay.Length);
        }

        private static byte[] Overlay(byte[] script)
        {
            var template = new byte[TemplateBytes];
            using (var packed = Assembly.GetExecutingAssembly().GetManifestResourceStream("FirstBootOverlay"))
            using (var gzip = new GZipStream(packed, CompressionMode.Decompress))
            {
                ReadAll(gzip, template);
                if (gzip.ReadByte() != -1) throw new InvalidDataException("内置配置分区大小不符。");
            }
            int slot = -1;
            for (int i = 0; i < template.Length; i += ScriptBlock)
            {
                if (template[i] != ScriptSlot[0] || !template.Skip(i).Take(ScriptSlot.Length).SequenceEqual(ScriptSlot)) continue;
                if (slot >= 0) throw new InvalidDataException("内置配置分区有重复写入位置。");
                slot = i;
            }
            if (slot < 0) throw new InvalidDataException("内置配置分区没有找到写入位置。");
            Array.Copy(script, 0, template, slot, script.Length);
            return template;
        }

        private static byte[] PadScript(byte[] script)
        {
            if (script.Length >= ScriptBlock) throw new InvalidDataException("首次启动脚本超出了预留空间。");
            var padded = new byte[ScriptBlock];
            Array.Copy(script, padded, script.Length);
            // Keep padding inside the last shell comment of the allocated file.
            for (int i = script.Length - 1; i < ScriptBlock - 1; i++) padded[i] = (byte)' ';
            padded[ScriptBlock - 1] = (byte)'\n';
            return padded;
        }

        private static void WriteBootBackup(FileStream image, FirstBootProfile profile, byte[] script)
        {
            var archive = CreateBootArchive(script);
            if (profile.offset < Sector || profile.length < archive.Length || profile.offset + profile.length > image.Length ||
                profile.slots == null || profile.slots.Length != (archive.Length + Sector - 1) / Sector ||
                profile.slots.Distinct().Count() != profile.slots.Length || profile.patches == null)
                throw new InvalidDataException("启动配置归档与预设布局不匹配。");

            foreach (var patch in profile.patches)
            {
                byte[] bytes = Convert.FromBase64String(patch.data);
                WriteInBoot(image, profile, patch.offset, bytes, 0, bytes.Length);
            }
            for (int i = 0; i < profile.slots.Length; i++)
                WriteInBoot(image, profile, profile.slots[i], archive, i * Sector, Math.Min(Sector, archive.Length - i * Sector));
        }

        private static void WriteInBoot(FileStream image, FirstBootProfile profile, long offset, byte[] data, int start, int count)
        {
            if (offset < 0 || offset % Sector != 0 || offset > profile.length - count)
                throw new InvalidDataException("预设数据超出了启动分区。");
            image.Position = profile.offset + offset;
            image.Write(data, start, count);
        }

        internal static byte[] CreateBootArchive(byte[] paddedScript)
        {
            // A fixed-size ustar inside a gzip stored block lets the app reuse
            // both the directory entry and the disk extents validated at build time.
            var tar = new byte[Sector + ScriptBlock + Sector * 2];
            PutAscii(tar, 0, "etc/uci-defaults/zz-router-installer");
            PutAscii(tar, 100, "0000600");
            PutAscii(tar, 108, "0000000");
            PutAscii(tar, 116, "0000000");
            PutAscii(tar, 124, Convert.ToString(ScriptBlock, 8).PadLeft(11, '0'));
            PutAscii(tar, 136, "00000000000");
            PutAscii(tar, 148, "        ");
            tar[156] = (byte)'0';
            PutAscii(tar, 257, "ustar");
            PutAscii(tar, 263, "00");
            PutAscii(tar, 265, "root");
            PutAscii(tar, 297, "root");
            PutAscii(tar, 148, Convert.ToString(tar.Take(Sector).Sum(value => (int)value), 8).PadLeft(6, '0') + "\0 ");
            Array.Copy(paddedScript, 0, tar, Sector, ScriptBlock);

            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(new byte[] { 0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 255, 1 });
                writer.Write((ushort)tar.Length);
                writer.Write(unchecked((ushort)~tar.Length));
                writer.Write(tar);
                writer.Write(Crc32(tar));
                writer.Write((uint)tar.Length);
                return buffer.ToArray();
            }
        }

        private static void PutAscii(byte[] output, int offset, string text)
        {
            Encoding.ASCII.GetBytes(text, 0, text.Length, output, offset);
        }

        private static uint Crc32(byte[] data)
        {
            uint crc = UInt32.MaxValue;
            foreach (byte value in data)
            {
                crc ^= value;
                for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320U);
            }
            return ~crc;
        }

        private static byte[] ReadAt(FileStream stream, long offset, int count)
        {
            var buffer = new byte[count];
            stream.Position = offset;
            ReadAll(stream, buffer);
            return buffer;
        }

        private static void ReadAll(Stream stream, byte[] buffer)
        {
            for (int position = 0; position < buffer.Length; )
            {
                int count = stream.Read(buffer, position, buffer.Length - position);
                if (count == 0) throw new EndOfStreamException("镜像数据不完整。");
                position += count;
            }
        }
    }

    internal sealed class FirstBootProfile
    {
        public string name { get; set; }
        public string sha256 { get; set; }
        public string method { get; set; }
        public bool pppoe { get; set; }
        public long rawSize { get; set; }
        public long offset { get; set; }
        public long length { get; set; }
        public long[] slots { get; set; }
        public BootPatch[] patches { get; set; }
    }

    internal sealed class BootPatch
    {
        public long offset { get; set; }
        public string data { get; set; }
    }
}
