using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace RouterFirmwareInstaller
{
    public sealed class WindowsFileIconConverter : IValueConverter
    {
        private const uint IconHandle = 0x100;
        private const uint LinkOverlay = 0x8000;
        private const uint UseFileAttributes = 0x10;
        private const uint NormalFile = 0x80;
        private static readonly Dictionary<string, BitmapSource> Icons = new Dictionary<string, BitmapSource>(StringComparer.Ordinal);

        private enum StockIcon
        {
            Document = 0, AssociatedDocument = 1, Folder = 3, Disc = 60,
            Image = 72, Video = 73, Software = 82, Archive = 105
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var entry = value as SshRemoteEntry;
            if (entry == null) return null;

            string key = entry.IsLink ? entry.Icon + ":link" : entry.Icon;
            lock (Icons)
            {
                BitmapSource icon;
                if (!Icons.TryGetValue(key, out icon))
                {
                    uint flags = IconHandle | (entry.IsLink ? LinkOverlay : 0u);
                    icon = LoadIcon(entry.Icon, flags) ?? LoadStockIcon(StockIcon.Document, flags);
                    Icons[key] = icon;
                }
                return icon;
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }

        private static BitmapSource LoadIcon(string kind, uint flags)
        {
            switch (kind)
            {
                case "Folder": return LoadStockIcon(StockIcon.Folder, flags);
                case "Document": return LoadExtensionIcon(".txt", flags);
                case "Code": return LoadExtensionIcon(".cmd", flags);
                case "Settings": return LoadExtensionIcon(".ini", flags);
                case "Data": return LoadStockIcon(StockIcon.AssociatedDocument, flags);
                case "Picture": return LoadStockIcon(StockIcon.Image, flags);
                case "Media": return LoadStockIcon(StockIcon.Video, flags);
                case "Archive": return LoadStockIcon(StockIcon.Archive, flags);
                case "Disk": return LoadStockIcon(StockIcon.Disc, flags);
                case "Package": return LoadStockIcon(StockIcon.Software, flags);
                default: return LoadStockIcon(StockIcon.Document, flags);
            }
        }

        private static BitmapSource LoadStockIcon(StockIcon id, uint flags)
        {
            var info = new StockIconInfo { Size = (uint)Marshal.SizeOf(typeof(StockIconInfo)) };
            if (SHGetStockIconInfo(id, flags, ref info) < 0) return null;
            return TakeBitmap(info.Icon);
        }

        private static BitmapSource LoadExtensionIcon(string extension, uint flags)
        {
            // Ask the Shell about a representative extension without looking at any actual path.
            FileIconInfo info;
            if (SHGetFileInfo(extension, NormalFile, out info, (uint)Marshal.SizeOf(typeof(FileIconInfo)),
                flags | UseFileAttributes) == IntPtr.Zero) return null;
            return TakeBitmap(info.Icon);
        }

        private static BitmapSource TakeBitmap(IntPtr icon)
        {
            if (icon == IntPtr.Zero) return null;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            finally { DestroyIcon(icon); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StockIconInfo
        {
            public uint Size;
            public IntPtr Icon;
            public int SystemImageIndex, IconIndex;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FileIconInfo
        {
            public IntPtr Icon;
            public int IconIndex;
            public uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetStockIconInfo(StockIcon id, uint flags, ref StockIconInfo info);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attributes, out FileIconInfo info, uint size, uint flags);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);
    }
}
