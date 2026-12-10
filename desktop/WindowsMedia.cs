using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;

namespace RouterFirmwareInstaller
{
    internal sealed class MediaDisk
    {
        public int Number { get; set; }
        public int Bus { get; set; }
        public long Size { get; set; }
        public int Sector { get; set; }
        public string Path { get; set; }
        public string Identity { get; set; }
        public string Serial { get; set; }
        public string Name { get; set; }
        public string Letters { get; set; }
        public string Display
        {
            get { return String.Format("{0} · {1:0.#} GB · 磁盘 {2}{3}", Name, Size / 1000000000.0, Number, Letters); }
        }

        internal bool Matches(MediaDisk other)
        {
            return SameDevice(other) && Identity == other.Identity && Letters == other.Letters;
        }

        internal bool SameDevice(MediaDisk other)
        {
            return other != null && Number == other.Number && Bus == other.Bus && Size == other.Size &&
                Sector == other.Sector && Serial == other.Serial && String.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);
        }

        internal static MediaDisk[] List()
        {
            var scope = new ManagementScope(@"root\Microsoft\Windows\Storage");
            var disks = new List<MediaDisk>();
            var letters = new Dictionary<int, List<string>>();
            var system = new HashSet<int>();
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(
                "SELECT DiskNumber, DriveLetter, IsBoot, IsSystem FROM MSFT_Partition")))
            using (var result = searcher.Get())
            {
                foreach (ManagementObject row in result)
                using (row)
                {
                    int number = Convert.ToInt32(row["DiskNumber"]);
                    string letter = Convert.ToString(row["DriveLetter"]).Trim('\0', ' ');
                    if (Convert.ToBoolean(row["IsBoot"]) || Convert.ToBoolean(row["IsSystem"]) ||
                        (letter.Length == 1 && String.Equals(letter + ":", Environment.GetEnvironmentVariable("SystemDrive"), StringComparison.OrdinalIgnoreCase)))
                        system.Add(number);
                    if (letter.Length != 1) continue;
                    if (!letters.ContainsKey(number)) letters[number] = new List<string>();
                    letters[number].Add(letter + ":");
                }
            }
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_Disk")))
            using (var result = searcher.Get())
            {
                foreach (ManagementObject row in result)
                using (row)
                {
                    int number = Convert.ToInt32(row["Number"]);
                    int bus = Convert.ToInt32(row["BusType"]);
                    int sector = Convert.ToInt32(row["LogicalSectorSize"]);
                    long size = Convert.ToInt64(row["Size"]);
                    string path = Convert.ToString(row["Path"]);
                    if (!Eligible(bus, sector, size, path) || system.Contains(number) ||
                        new[] { "IsBoot", "IsSystem", "IsOffline", "IsReadOnly", "IsClustered" }
                            .Any(key => !(row[key] is bool) || (bool)row[key])) continue;
                    string name = Convert.ToString(row["FriendlyName"]).Trim();
                    var identity = new[] { "UniqueId", "SerialNumber", "PartitionStyle", "Guid", "Signature" }
                        .Select(key => Convert.ToString(row[key]).Trim()).ToArray();
                    disks.Add(new MediaDisk
                    {
                        Number = number, Bus = bus, Size = size, Sector = sector, Path = path,
                        Identity = String.Join("|", identity), Serial = identity[1],
                        Name = String.IsNullOrWhiteSpace(name) ? (bus == 7 ? "USB 介质" : "SD 卡") : name,
                        Letters = letters.ContainsKey(number) ? " · " + String.Join(" ", letters[number].OrderBy(value => value)) : ""
                    });
                }
            }
            return disks.OrderBy(disk => disk.Number).ToArray();
        }

        internal static bool Eligible(int bus, int sector, long size, string path)
        {
            return (bus == 7 || bus == 12) && sector == 512 && size >= sector && size % sector == 0 &&
                path != null && path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                path.EndsWith("#{53f56307-b6bf-11d0-94f2-00a0c91efb8b}", StringComparison.OrdinalIgnoreCase);
        }

        internal MediaDisk Recheck()
        {
            var current = List().SingleOrDefault(disk => disk.Number == Number);
            if (!Matches(current)) throw new IOException("目标介质已变更或无法安全写入。请刷新列表并重新选择。");
            return current;
        }
    }

    internal static class WindowsMedia
    {
        private const uint ReadWrite = 0xc0000000;
        private const uint DiskGeometry = 0x000700a0;
        private const uint DiskUpdate = 0x00070140;
        private const uint StorageNumber = 0x002d1080;
        private const uint StorageQuery = 0x002d1400;
        private const uint VolumeExtents = 0x00560000;
        private const uint VolumeLock = 0x00090018;
        private const uint VolumeDismount = 0x00090020;

        internal static void Write(MediaDisk expected, FileStream image, string digest, Action<string, int> progress)
        {
            var disk = expected.Recheck();
            RawMedia.CheckLength(image.Length, disk.Size);
            using (var physical = Open(disk.Path, ReadWrite, 0x80000000))
            {
                byte[] number = Query(physical, StorageNumber, null, 12, 12);
                byte[] geometry = Query(physical, DiskGeometry, null, 256, 32);
                byte[] descriptor = Query(physical, StorageQuery, new byte[12], 4096, 36);
                if (BitConverter.ToInt32(number, 0) != 7 || BitConverter.ToInt32(number, 4) != disk.Number ||
                    BitConverter.ToInt32(geometry, 20) != disk.Sector || BitConverter.ToInt64(geometry, 24) != disk.Size ||
                    BitConverter.ToInt32(descriptor, 28) != disk.Bus)
                    throw new IOException("Windows 返回的磁盘信息已变化。请刷新列表并重新选择。");

                var locked = new List<SafeFileHandle>();
                try
                {
                    foreach (string name in Volumes())
                    {
                        using (var probe = CreateFile(name, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                        {
                            if (!probe.IsInvalid && !OnDisk(probe, disk.Number)) continue;
                            if (probe.IsInvalid)
                            {
                                int code = Marshal.GetLastWin32Error();
                                if (code == 21) continue;
                                throw new Win32Exception(code, "无法检查已挂载卷。请刷新列表后重试。");
                            }
                        }
                        var volume = Open(name, ReadWrite, 0);
                        locked.Add(volume);
                        if (!OnDisk(volume, disk.Number)) throw new IOException("检测到卷归属变化。请重新选择目标介质。");
                        Control(volume, VolumeLock, "无法独占目标介质。请关闭使用它的窗口和程序后重试。");
                    }
                    disk.Recheck();
                    foreach (var volume in locked)
                        Control(volume, VolumeDismount, "无法卸载目标介质上的卷。");
                    using (var target = new FileStream(physical, FileAccess.ReadWrite, disk.Sector, false))
                    {
                        Action flush = () =>
                        {
                            target.Flush();
                            if (!FlushFileBuffers(physical)) throw new Win32Exception();
                        };
                        progress("clear", 0);
                        RawMedia.ClearPartitionMetadata(target, disk.Size, flush);
                        RawMedia.WriteAndVerify(image, target, disk.Size, digest, flush, progress);
                        Release(locked);
                        uint ignored;
                        if (!DeviceIoControl(physical, DiskUpdate, null, 0, null, 0, out ignored, IntPtr.Zero))
                            progress("rescan", 100);
                    }
                }
                finally { Release(locked); }
            }
        }

        private static void Release(List<SafeFileHandle> volumes)
        {
            foreach (var volume in volumes) volume.Dispose();
            volumes.Clear();
        }

        private static bool OnDisk(SafeFileHandle volume, int disk)
        {
            var buffer = new byte[1024];
            uint read;
            while (!DeviceIoControl(volume, VolumeExtents, null, 0, buffer, (uint)buffer.Length, out read, IntPtr.Zero))
            {
                int code = Marshal.GetLastWin32Error();
                if (code == 1 || code == 21 || code == 50) return false;
                if ((code != 122 && code != 234) || buffer.Length >= 1024 * 1024)
                    throw new Win32Exception(code, "无法核对卷所属的物理磁盘。");
                buffer = new byte[buffer.Length * 2];
            }
            int count = BitConverter.ToInt32(buffer, 0);
            if (read < 8 || count < 1 || count > (read - 8) / 24)
                throw new IOException("Windows 返回了无效的卷信息。");
            for (int index = 0; index < count; index++)
            {
                if (BitConverter.ToInt32(buffer, 8 + index * 24) != disk) continue;
                if (count != 1) throw new IOException("目标介质包含跨磁盘的卷，无法安全写入。");
                return true;
            }
            return false;
        }

        private static IEnumerable<string> Volumes()
        {
            var name = new StringBuilder(1024);
            IntPtr find = FindFirstVolume(name, (uint)name.Capacity);
            if (find == new IntPtr(-1)) throw new Win32Exception();
            try
            {
                do { yield return name.ToString().TrimEnd('\\'); }
                while (FindNextVolume(find, name, (uint)name.Capacity));
                int code = Marshal.GetLastWin32Error();
                if (code != 18) throw new Win32Exception(code);
            }
            finally { FindVolumeClose(find); }
        }

        private static SafeFileHandle Open(string path, uint access, uint flags)
        {
            var handle = CreateFile(path, access, 3, IntPtr.Zero, 3, flags, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            int code = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(code);
        }

        private static byte[] Query(SafeFileHandle handle, uint code, byte[] input, int size, int minimum)
        {
            byte[] buffer = new byte[size];
            uint read;
            if (!DeviceIoControl(handle, code, input, (uint)(input == null ? 0 : input.Length),
                buffer, (uint)buffer.Length, out read, IntPtr.Zero)) throw new Win32Exception();
            if (read < minimum) throw new IOException("Windows 返回了不完整的磁盘信息。");
            return buffer;
        }

        private static void Control(SafeFileHandle handle, uint code, string message)
        {
            uint read;
            if (!DeviceIoControl(handle, code, null, 0, null, 0, out read, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), message);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, uint inputSize,
            [Out] byte[] output, uint outputSize, out uint bytes, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(SafeFileHandle handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstVolume(StringBuilder name, uint length);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextVolume(IntPtr find, StringBuilder name, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindVolumeClose(IntPtr find);
    }

    internal static class MediaEject
    {
        private const uint RemovedDevice = 0x0d;

        internal static void Eject(MediaDisk written)
        {
            var current = MediaDisk.List().SingleOrDefault(written.SameDevice);
            if (current == null || current.Identity != written.Identity)
                throw new IOException("未找到刚写入的介质，或介质已更换。");

            uint disk = ResolveDisk(current.Path);
            uint veto;
            uint result = Request(disk, out veto);
            if (result == 0) return;
            // Some USB drivers expose eject only on their USB mass-storage function.
            // Walk to it only if every step has exactly one child.
            uint usb;
            if (current.Bus == 7 && (veto == 1 || veto == 8 || veto == 10 || veto == 11) && DedicatedUsbParent(disk, out usb))
            {
                result = Request(usb, out veto);
                if (result == 0) return;
            }
            throw new IOException(EjectError(result, veto));
        }

        internal static uint ResolveDisk(string path)
        {
            var key = new PropertyKey { Format = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Id = 256 };
            var buffer = new byte[2048];
            uint size = (uint)buffer.Length;
            uint type, node;
            if (CM_Get_Device_Interface_PropertyW(path, ref key, out type, buffer, ref size, 0) != 0 ||
                type != 0x12 || size < 2 || CM_Locate_DevNodeW(out node, Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0'), 0) != 0)
                throw new IOException("Windows 无法定位该介质的弹出接口。");
            return node;
        }

        private static bool DedicatedUsbParent(uint node, out uint usb)
        {
            usb = 0;
            for (int depth = 0; depth < 6; depth++)
            {
                uint parent, first, sibling;
                if (CM_Get_Parent(out parent, node, 0) != 0 ||
                    CM_Get_Child(out first, parent, 0) != 0 || first != node ||
                    CM_Get_Sibling(out sibling, node, 0) != RemovedDevice) return false;
                var id = new StringBuilder(256);
                if (CM_Get_Device_IDW(parent, id, (uint)id.Capacity, 0) != 0) return false;
                if (id.ToString().StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase))
                {
                    var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 6 };
                    var buffer = new byte[256];
                    uint type, size = (uint)buffer.Length;
                    if (CM_Get_DevNode_PropertyW(parent, ref key, out type, buffer, ref size, 0) != 0 || type != 0x12) return false;
                    string service = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
                    if (!String.Equals(service, "USBSTOR", StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(service, "UASPStor", StringComparison.OrdinalIgnoreCase)) return false;
                    usb = parent;
                    return true;
                }
                node = parent;
            }
            return false;
        }

        private static uint Request(uint node, out uint veto)
        {
            var name = new StringBuilder(260);
            return CM_Request_Device_EjectW(node, out veto, name, (uint)name.Capacity, 0);
        }

        internal static string EjectError(uint result, uint veto)
        {
            if (result == RemovedDevice || veto == 13) return "Windows 已无法找到该介质。";
            if (veto >= 2 && veto <= 5) return "介质正在使用。请关闭打开该介质的窗口或程序，再试一次。";
            if (veto == 12 || result == 0x33) return "Windows 拒绝了弹出请求。请通过任务栏的安全删除硬件重试。";
            return "Windows 无法弹出此设备。请通过任务栏的安全删除硬件重试。";
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey { public Guid Format; public uint Id; }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_Interface_PropertyW(string path, ref PropertyKey key, out uint type,
            [Out] byte[] buffer, ref uint size, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_Child(out uint child, uint node, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, uint size, uint flags);
        [DllImport("cfgmgr32.dll", ExactSpelling = true)]
        private static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type,
            [Out] byte[] buffer, ref uint size, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint CM_Request_Device_EjectW(uint node, out uint veto, StringBuilder name, uint size, uint flags);
    }
}
