using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class InstallerLayout
    {
        private readonly string path;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 16384 };
        private Placement placement;
        private string appliedImportId;
        public bool ShowSsh { get; set; }
        public string SshTab { get; set; }
        public string SshDeviceId { get; set; }
        public double EditorRatio { get; set; }
        public double[] FileColumns { get; set; }
        public int[] FileColumnOrder { get; set; }
        public string Theme { get; set; }
        public string TerminalFont { get; set; }
        public int TerminalFontSize { get; set; }
        public int MenuFontSize { get; set; }
        public int UiFontSize { get; set; }
        public TerminalAppearance Terminal { get; set; }
        public Size FileEditorSize { get; private set; }
        public bool FileEditorMaximized { get; private set; }

        public InstallerLayout(string directory)
        {
            path = Path.Combine(directory ?? Path.GetDirectoryName(SshSession.StoragePath), "layout.json");
            EditorRatio = 0.4;
            TerminalFontSize = 18;
            MenuFontSize = 14;
            UiFontSize = UiTypography.DefaultFontSize;
            Terminal = new TerminalAppearance();
            FileEditorSize = new Size(960, 680);
            try
            {
                if (!File.Exists(path) || new FileInfo(path).Length > serializer.MaxJsonLength) return;
                var saved = serializer.Deserialize<Settings>(File.ReadAllText(path, Encoding.UTF8));
                if (saved == null) return;
                placement = saved.Window;
                appliedImportId = saved.AppliedImportId;
                ShowSsh = saved.ShowSsh;
                SshTab = saved.SshTab;
                SshDeviceId = saved.SshDeviceId;
                if (saved.EditorRatio > 0 && saved.EditorRatio < 1) EditorRatio = saved.EditorRatio;
                FileColumns = saved.FileColumns;
                FileColumnOrder = saved.FileColumnOrder;
                Theme = saved.Theme;
                TerminalFont = saved.TerminalFont;
                if (saved.Terminal != null) Terminal = saved.Terminal;
                if (saved.TerminalFontSize >= 12 && saved.TerminalFontSize <= 30) TerminalFontSize = saved.TerminalFontSize;
                if (saved.MenuFontSize >= 12 && saved.MenuFontSize <= 22) MenuFontSize = saved.MenuFontSize;
                if (saved.UiFontSize >= UiTypography.MinimumFontSize && saved.UiFontSize <= UiTypography.MaximumFontSize)
                    UiFontSize = saved.UiFontSize;
                if (ValidFileEditorSize(saved.FileEditorWidth, saved.FileEditorHeight))
                    FileEditorSize = new Size(saved.FileEditorWidth, saved.FileEditorHeight);
                FileEditorMaximized = saved.FileEditorMaximized;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (OverflowException) { }
            catch (InvalidOperationException) { }
        }

        public PortablePreferences ExportPreferences()
        {
            return new PortablePreferences { Theme = Theme, UiFontSize = UiFontSize, MenuFontSize = MenuFontSize,
                TerminalFont = TerminalFont, TerminalFontSize = TerminalFontSize, TerminalBackground = Terminal.Background,
                TerminalTextColor = Terminal.TextColor, TerminalMonochrome = Terminal.Monochrome,
                EditorRatio = EditorRatio, FileColumns = FileColumns, FileColumnOrder = FileColumnOrder,
                FileEditorWidth = FileEditorSize.Width, FileEditorHeight = FileEditorSize.Height,
                FileEditorMaximized = FileEditorMaximized };
        }

        public void ApplyImported(SshWorkspaceData workspace)
        {
            var prefs = workspace.ImportedPreferences;
            if (String.IsNullOrEmpty(workspace.ImportId) || workspace.ImportId == appliedImportId ||
                prefs == null || !prefs.IsValid()) return;
            Theme = prefs.Theme;
            UiFontSize = prefs.UiFontSize;
            MenuFontSize = prefs.MenuFontSize;
            TerminalFont = prefs.TerminalFont;
            TerminalFontSize = prefs.TerminalFontSize;
            Terminal = new TerminalAppearance { Background = prefs.TerminalBackground, ImagePath = Terminal.ImagePath,
                TextColor = prefs.TerminalTextColor, Monochrome = prefs.TerminalMonochrome };
            EditorRatio = prefs.EditorRatio;
            FileColumns = prefs.FileColumns;
            FileColumnOrder = prefs.FileColumnOrder;
            FileEditorSize = new Size(prefs.FileEditorWidth, prefs.FileEditorHeight);
            FileEditorMaximized = prefs.FileEditorMaximized;
            appliedImportId = workspace.ImportId;
        }

        public sealed class PortablePreferences
        {
            public string Theme { get; set; }
            public int UiFontSize { get; set; }
            public int MenuFontSize { get; set; }
            public string TerminalFont { get; set; }
            public int TerminalFontSize { get; set; }
            public int TerminalBackground { get; set; }
            public string TerminalTextColor { get; set; }
            public bool TerminalMonochrome { get; set; }
            public double EditorRatio { get; set; }
            public double[] FileColumns { get; set; }
            public int[] FileColumnOrder { get; set; }
            public double FileEditorWidth { get; set; }
            public double FileEditorHeight { get; set; }
            public bool FileEditorMaximized { get; set; }

            public bool IsValid()
            {
                return (Theme == null || InstallerTheme.Names.Contains(Theme)) &&
                    UiFontSize >= UiTypography.MinimumFontSize && UiFontSize <= UiTypography.MaximumFontSize &&
                    MenuFontSize >= 12 && MenuFontSize <= 22 && TerminalFontSize >= 12 && TerminalFontSize <= 30 &&
                    (TerminalFont == null || (TerminalFont.Length <= 256 && !TerminalFont.Any(Char.IsControl))) &&
                    TerminalBackground >= 0 && TerminalBackground <= 3 &&
                    (TerminalTextColor == null || TerminalAppearance.IsTextColor(TerminalTextColor)) &&
                    EditorRatio > 0 && EditorRatio < 1 && ValidFileEditorSize(FileEditorWidth, FileEditorHeight) &&
                    (FileColumns == null || (FileColumns.Length <= 6 && FileColumns.All(width => width == -1 || (width >= 0 && width <= 32768)))) &&
                    (FileColumnOrder == null || (FileColumnOrder.Length <= 6 &&
                        FileColumnOrder.OrderBy(index => index).SequenceEqual(Enumerable.Range(0, FileColumnOrder.Length))));
            }
        }

        public void Restore(IntPtr handle)
        {
            long width = (long)placement.Right - placement.Left;
            long height = (long)placement.Bottom - placement.Top;
            if (width < 320 || width > 32768 || height < 240 || height > 32768) return;
            var restore = placement;
            restore.Length = Marshal.SizeOf(typeof(Placement));
            restore.ShowCommand = restore.ShowCommand == 3 || (restore.Flags & 2) != 0 ? 3 : 1;
            restore.Flags = 0;
            SetWindowPlacement(handle, ref restore);
        }

        public void SaveFileEditor(Window editor, Window owner, Size openingSize)
        {
            Rect normalBounds = editor.WindowState == WindowState.Normal ? Rect.Empty : editor.RestoreBounds;
            double width = normalBounds.IsEmpty ? editor.Width : normalBounds.Width;
            double height = normalBounds.IsEmpty ? editor.Height : normalBounds.Height;
            bool resized = ValidFileEditorSize(width, height) &&
                (Math.Abs(width - openingSize.Width) >= 1 || Math.Abs(height - openingSize.Height) >= 1);
            bool maximized = editor.WindowState == WindowState.Minimized
                ? FileEditorMaximized : editor.WindowState == WindowState.Maximized;
            if (!resized && maximized == FileEditorMaximized) return;

            if (resized) FileEditorSize = new Size(width, height);
            FileEditorMaximized = maximized;
            Save(owner);
        }

        private static bool ValidFileEditorSize(double width, double height)
        {
            return width >= 200 && width <= 32768 && height >= 150 && height <= 32768;
        }

        public static Size WorkAreaFor(Window owner)
        {
            IntPtr handle = new WindowInteropHelper(owner).Handle;
            if (handle != IntPtr.Zero)
            {
                const uint nearestMonitor = 2;
                IntPtr monitor = MonitorFromWindow(handle, nearestMonitor);
                var info = new MonitorInfo { Length = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
                {
                    var dpi = VisualTreeHelper.GetDpi(owner);
                    return new Size((info.Work.Right - info.Work.Left) / dpi.DpiScaleX,
                        (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY);
                }
            }
            return SystemParameters.WorkArea.Size;
        }

        public void Save(Window window)
        {
            var current = new Placement { Length = Marshal.SizeOf(typeof(Placement)) };
            if (GetWindowPlacement(new WindowInteropHelper(window).Handle, ref current)) placement = current;
            var saved = new Settings { Window = placement, AppliedImportId = appliedImportId, ShowSsh = ShowSsh, SshTab = SshTab, SshDeviceId = SshDeviceId,
                EditorRatio = EditorRatio, FileColumns = FileColumns, FileColumnOrder = FileColumnOrder, Theme = Theme,
                TerminalFont = TerminalFont, TerminalFontSize = TerminalFontSize, MenuFontSize = MenuFontSize,
                UiFontSize = UiFontSize, Terminal = Terminal, FileEditorWidth = FileEditorSize.Width,
                FileEditorHeight = FileEditorSize.Height, FileEditorMaximized = FileEditorMaximized };
            string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(staged, serializer.Serialize(saved), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(staged, path, null);
                else File.Move(staged, path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private sealed class Settings
        {
            public Placement Window { get; set; }
            public string AppliedImportId { get; set; }
            public bool ShowSsh { get; set; }
            public string SshTab { get; set; }
            public string SshDeviceId { get; set; }
            public double EditorRatio { get; set; }
            public double[] FileColumns { get; set; }
            public int[] FileColumnOrder { get; set; }
            public string Theme { get; set; }
            public string TerminalFont { get; set; }
            public int TerminalFontSize { get; set; }
            public int MenuFontSize { get; set; }
            public int UiFontSize { get; set; }
            public TerminalAppearance Terminal { get; set; }
            public double FileEditorWidth { get; set; }
            public double FileEditorHeight { get; set; }
            public bool FileEditorMaximized { get; set; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Placement
        {
            public int Length, Flags, ShowCommand;
            public int MinX, MinY, MaxX, MaxY;
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr handle, ref Placement placement);
        [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr handle, ref Placement placement);

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorRect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Length;
            public MonitorRect Bounds, Work;
            public uint Flags;
        }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    }
}
