using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class ConfigurationTransferCheck
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static Assembly binary;
    private static Application app;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            binary = Assembly.LoadFrom(args[0]);
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Run(args[1]);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { if (app != null) app.Shutdown(); }
    }

    private static void Run(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string destination = Directory.CreateDirectory(Path.Combine(root, "destination")).FullName;
        string backup = Path.Combine(root, "configuration.json");
        string favorites = Path.Combine(root, "favorites.json");
        const string command = "printf '%s\\n' '中文'\nls -la";
        WriteJson(source, "layout.json", new { Theme = "石墨青", UiFontSize = 20, MenuFontSize = 18,
            TerminalFont = "Consolas", TerminalFontSize = 22, EditorRatio = 0.37, FileEditorWidth = 1234, FileEditorHeight = 602,
            Terminal = new { Background = 3, ImagePath = Path.Combine(source, "wallpaper.png"), TextColor = "#D6DDE5", Monochrome = true } });
        WriteJson(source, "workspace.json", new
        {
            Devices = new[] { Profile("测试 NAS", "192.0.2.1", "source-secret"), Profile("测试 IPv6", "2001:db8::8", "source-secret") },
            Folders = new[] { Folder("常用", new { Name = "多行检查", Text = command }),
                Folder("空文件夹") }
        });
        WriteJson(destination, "workspace.json", new
        {
            Devices = new[] { Profile("测试 NAS", "192.0.2.1", "local-secret"), Profile("目标端已有设备", "192.0.2.5", "local-secret") },
            Folders = new[] { Folder("常用", new { Name = "本机已有", Text = "uptime" }),
                Folder("目标端文件夹", new { Name = "本机日志", Text = "pwd" }) }
        });

        using (var files = (IDisposable)Create("FirmwareFiles"))
        {
            object catalog = TypeOf("FirmwareCatalog").GetMethod("Load").Invoke(null, null);
            Window from = NewWindow(catalog, files, source);
            FileAction(() => MenuAction(from, "导出配置…"), "导出配置", backup, "已导出配置");
            Check(File.Exists(backup), "configuration export through the real menu");
            string json = File.ReadAllText(backup);
            Check(json.Contains("石墨青") && json.Contains("2001:db8::8") && !json.Contains("secret") &&
                !json.Contains("id_ed25519") && !json.Contains("wallpaper.png"), "only portable settings and device details are exported");
            var fromFavorites = Favorites(from);
            FileAction(() => Click(fromFavorites, "ExportFavorites"), "导出收藏", favorites, "已导出收藏");
            Check(File.Exists(favorites) && !File.ReadAllText(favorites).Contains("192.0.2.1"), "favorite export omits device data");
            from.Close();

            Window to = NewWindow(catalog, files, destination);
            string localPath = Path.Combine(destination, "workspace.json");
            string original = File.ReadAllText(localPath);
            string bad = Path.Combine(root, "bad.json");
            File.WriteAllText(bad, "{ broken");
            FileAction(() => MenuAction(to, "导入配置…"), "导入配置", bad, "导入失败");
            Check(File.ReadAllText(localPath) == original, "corrupted import leaves existing files intact");
            FileAction(() => MenuAction(to, "导入配置…"), "导入配置", favorites, "导入失败");
            Check(File.ReadAllText(localPath) == original, "import rejects a backup of the wrong type");
            FileAction(() => MenuAction(to, "导入配置…"), "导入配置", backup, "导入配置/取消");
            Check(File.ReadAllText(localPath) == original, "cancelling a valid import preserves existing files");

            var toFavorites = Favorites(to);
            FileAction(() => Click(toFavorites, "ImportFavorites"), "导入收藏", favorites, "导入收藏/导入", "收藏已导入");
            Check(Count(localPath, "Devices") == 2 && Count(localPath, "Folders") == 3, "only favorites were merged");
            Check(((ListBox)toFavorites.FindName("Folders")).Items.Count == 3, "favorite lists refresh directly after import");
            original = File.ReadAllText(localPath);
            Check(original.Contains("uptime") && original.Contains("本机日志"), "existing folders and commands are retained");
            FileAction(() => Click(toFavorites, "ImportFavorites"), "导入收藏", favorites, "没有新收藏");
            Check(File.ReadAllText(localPath) == original, "importing identical favorites makes no write");

            FileAction(() => MenuAction(to, "导入配置…"), "导入配置", backup, "导入配置/导入", "配置已导入");
            Check(Count(localPath, "Devices") == 3 && Count(localPath, "Folders") == 3, "configuration merges devices and deduplicates favorites");
            Check((double)to.FindResource("TerminalFontSize") == 22.0, "imported terminal font size is applied immediately");
            string saved = File.ReadAllText(localPath);
            Check(saved.Contains("local-secret") && !saved.Contains("source-secret"), "matching local login settings are preserved");
            var parsed = Json.Deserialize<Dictionary<string, object>>(saved);
            var imported = ((ArrayList)parsed["Folders"]).Cast<Dictionary<string, object>>().First(f => (string)f["Name"] == "常用");
            var lines = ((ArrayList)imported["Commands"]).Cast<Dictionary<string, object>>().Single(f => (string)f["Name"] == "多行检查");
            Check((string)lines["Text"] == command, "saved command text and line breaks are exact");

            string another = Path.Combine(root, "more-favorites.json");
            File.WriteAllText(another, File.ReadAllText(favorites).Replace("多行检查", "新增命令"));
            string newer = saved + Environment.NewLine;
            File.WriteAllText(localPath, newer);
            FileAction(() => Click(toFavorites, "ImportFavorites"), "导入收藏", another, "导入收藏/导入", "导入失败");
            Check(File.ReadAllText(localPath) == newer &&
                !((ListBox)toFavorites.FindName("Commands")).Items.Cast<object>()
                    .Any(item => (string)item.GetType().GetProperty("Name").GetValue(item, null) == "新增命令"),
                "a conflicting save leaves newer disk data and the open favorites list intact");
            to.Close();

            to = NewWindow(catalog, files, destination);
            Check((double)to.FindResource("TerminalFontSize") == 22.0, "preferences survive normal restart");
            to.Close();
            // Simulate exiting after committing the workspace, before the layout file is flushed.
            File.Delete(Path.Combine(destination, "layout.json"));
            to = NewWindow(catalog, files, destination);
            Check((double)to.FindResource("TerminalFontSize") == 22.0, "a committed migration recovers preferences on restart");
            to.Close();
        }
        Console.WriteLine("Configuration and favorites passed through both app entry points, export/import, cancellation, malformed and wrong-type files, deduplication, and restart.");
    }

    private static object Profile(string name, string host, string cipher)
    {
        return new { Id = Guid.NewGuid().ToString("N"), Name = name, Host = host, Port = 22, User = "test",
            Identity = @"C:\synthetic\id_ed25519", Remember = true, PasswordCipher = cipher };
    }

    private static object Folder(string name, params object[] commands) { return new { Name = name, Commands = commands }; }
    private static void WriteJson(string directory, string name, object payload)
    {
        File.WriteAllText(Path.Combine(directory, name), Json.Serialize(payload));
    }

    private static int Count(string path, string key)
    {
        return ((ArrayList)Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path))[key]).Count;
    }

    private static Type TypeOf(string name) { return binary.GetType("RouterFirmwareInstaller." + name, true); }
    private static object Create(string name, params object[] args)
    {
        return Activator.CreateInstance(TypeOf(name), All, null, args, null);
    }

    private static Window NewWindow(object catalog, IDisposable files, string settings)
    {
        var installer = Create("InstallerWindow", catalog, files, settings);
        var window = (Window)installer.GetType().GetProperty("Window").GetValue(installer, null);
        window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static FrameworkElement Favorites(Window window)
    {
        Click(window, "SshButton");
        var ssh = (FrameworkElement)((ContentControl)window.FindName("SshWorkspace")).Content;
        ((RadioButton)ssh.FindName("FavoritesTab")).IsChecked = true;
        window.UpdateLayout();
        return (FrameworkElement)((ContentControl)ssh.FindName("Pane")).Content;
    }

    private static void Click(FrameworkElement scope, string name)
    {
        ((Button)scope.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void MenuAction(Window owner, string label)
    {
        Click(owner, "ConfigurationButton");
        var menu = ((Button)owner.FindName("ConfigurationButton")).ContextMenu;
        Check(menu.IsOpen, "the configuration menu opens from the toolbar");
        var action = menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == label);
        menu.IsOpen = false;
        action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static void FileAction(Action action, string pickerTitle, string path, params string[] alerts)
    {
        var deadline = DateTime.UtcNow.AddSeconds(9);
        uint thread = GetCurrentThreadId();
        string nativeFailure = null;
        var native = new Thread(() =>
        {
            IntPtr dialog = IntPtr.Zero;
            while (DateTime.UtcNow < deadline)
            {
                dialog = NativePicker(thread, pickerTitle);
                if (dialog != IntPtr.Zero)
                {
                    IntPtr edit = IntPtr.Zero;
                    EnumChildWindows(dialog, (handle, state) =>
                    {
                        var kind = new System.Text.StringBuilder(50);
                        GetClassName(handle, kind, kind.Capacity);
                        if (kind.ToString() != "Edit" || !IsWindowVisible(handle)) return true;
                        edit = handle;
                        return false;
                    }, IntPtr.Zero);
                    if (edit != IntPtr.Zero && SetWindowText(edit, path))
                    {
                        PostMessage(dialog, 0x0111, new IntPtr(1), GetDlgItem(dialog, 1));
                        return;
                    }
                }
                Thread.Sleep(60);
            }
            nativeFailure = "Native file picker could not be filled: " + pickerTitle;
            if (dialog != IntPtr.Zero) PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }) { IsBackground = true };
        native.Start();

        int index = 0;
        string missing = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        timer.Tick += (sender, args) =>
        {
            var modal = app.Windows.OfType<Window>().FirstOrDefault(window => window.IsVisible && window.Owner != null);
            if (modal == null) return;
            string[] expected = index == alerts.Length ? new string[0] : alerts[index].Split('/');
            if (expected.Length == 0 || modal.Title != expected[0])
            {
                missing = "Unexpected modal: " + modal.Title;
                modal.Close();
                return;
            }
            index++;
            if (expected.Length == 1) { modal.Close(); return; }
            var button = Descendants(modal).OfType<Button>().Single(candidate => (string)candidate.Content == expected[1]);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        try { action(); }
        finally { timer.Stop(); }
        Check(native.Join(TimeSpan.FromSeconds(10)), "native file picker closed");
        Check(nativeFailure == null, nativeFailure);
        Check(missing == null && index == alerts.Length, missing ?? "Expected alerts: " + String.Join(", ", alerts));
    }

    private static IntPtr NativePicker(uint thread, string title)
    {
        IntPtr result = IntPtr.Zero;
        EnumThreadWindows(thread, (window, state) =>
        {
            var kind = new System.Text.StringBuilder(20);
            GetClassName(window, kind, kind.Capacity);
            if (kind.ToString() != "#32770" || !IsWindowVisible(window)) return true;
            var caption = new System.Text.StringBuilder(100);
            GetWindowText(window, caption, caption.Capacity);
            if (caption.ToString() != title) return true;
            result = window;
            return false;
        }, IntPtr.Zero);
        return result;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var element in Descendants(child)) yield return element;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private delegate bool EnumChildProc(IntPtr window, IntPtr data);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumChildProc action, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder title, int size);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr window, EnumChildProc action, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr window, string text);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window, int id);
}
