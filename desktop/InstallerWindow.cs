using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

[assembly: AssemblyTitle("路舟")]
[assembly: AssemblyProduct("路舟")]
[assembly: AssemblyDescription("固件制作与 SSH 设备管理")]
[assembly: AssemblyVersion("0.9.7.0")]
[assembly: AssemblyFileVersion("0.9.7.0")]

namespace RouterFirmwareInstaller
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--write-media") return MediaWorker.Run(args[1]);
            if (args.Length == 5 && args[0] == "--apply-update") return InstallerUpdates.Apply(args);
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
            AppContext.SetSwitch("Switch.System.Windows.DoNotUsePresentationDpiCapabilityTier2OrGreater", false);
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            try
            {
                using (var files = new FirmwareFiles())
                    application.Run(new InstallerWindow(FirmwareCatalog.Load(), files).Window);
                return 0;
            }
            catch (Exception error)
            {
                InstallerDialog.ReportFatal("无法启动路舟", error.Message);
                return 1;
            }
        }
    }

    internal sealed class InstallerWindow
    {
        private static readonly string[] CommonIstore = { "r4s", "x86_64", "rpi5", "r4s-1g", "r6s" };
        private readonly FirmwareCatalog catalog;
        private readonly FirmwareFiles files;
        private readonly InstallerLayout layout;
        private readonly InstallerTheme theme;
        private readonly InstallerUpdates updates = new InstallerUpdates();
        private readonly string settingsDirectory;
        private readonly SshWorkspaceStore workspaceStore;
        private readonly TextBox search;
        private readonly ListBox devices;
        private readonly ListBox images;
        private readonly RadioButton[] sourceTabs;
        private readonly CheckBox confirmed;
        private readonly Button download;
        private readonly Button import;
        private readonly Button write;
        private readonly ComboBox media;
        private readonly Border dropZone;
        private readonly Brush accent;
        private readonly Brush muted;
        private readonly Brush ink;
        private readonly Brush error;
        private readonly Brush success;
        private CancellationTokenSource request;
        private string readyImage;
        private bool writing;
        private bool writeComplete;
        private bool ejecting;
        private bool ejected;
        private MediaDisk completedDisk;
        private bool detectingMedia;
        private string mediaProblem;
        private bool updating;
        private int percentage;
        private RadioButton alternateTab;
        private SshWorkspace ssh;
        private bool closingSsh;
        private bool checkingUpdates;
        private bool startupCheckStarted;
        private bool installingUpdate;
        private string writtenSshAddress;
        private string writtenSshName;
        private SecureString writtenSshPassword;

        public Window Window { get; private set; }

        public InstallerWindow(FirmwareCatalog catalog, FirmwareFiles files) : this(catalog, files, null) { }

        internal InstallerWindow(FirmwareCatalog catalog, FirmwareFiles files, string settingsDirectory)
        {
            this.catalog = catalog;
            this.files = files;
            this.settingsDirectory = settingsDirectory;
            layout = new InstallerLayout(settingsDirectory);
            workspaceStore = new SshWorkspaceStore(settingsDirectory);
            layout.ApplyImported(workspaceStore.Data);
            using (var windowMarkup = OpenResource("InstallerLayout")) Window = (Window)XamlReader.Load(windowMarkup);
            theme = new InstallerTheme(Window.Resources);
            theme.Apply(layout.Theme);
            layout.Terminal.Apply(Window, theme.IsDark);
            UiTypography.SetFontResources(Window, layout);
            using (var logo = OpenResource("InstallerLogo"))
            {
                var mark = BitmapFrame.Create(logo, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Get<System.Windows.Controls.Image>("BrandMark").Source = mark;
                Window.Icon = mark;
            }
            accent = (Brush)Window.FindResource("Accent");
            muted = (Brush)Window.FindResource("Muted");
            ink = (Brush)Window.FindResource("Ink");
            error = (Brush)Window.FindResource("Error");
            success = (Brush)Window.FindResource("Success");
            search = Get<TextBox>("SearchBox");
            devices = Get<ListBox>("DeviceList");
            images = Get<ListBox>("ImageList");
            sourceTabs = new[] { Get<RadioButton>("IstoreTab"), Get<RadioButton>("OpenWrtTab"), Get<RadioButton>("ImmortalWrtTab") };
            sourceTabs[0].Tag = catalog.istore;
            sourceTabs[1].Tag = catalog.openwrt;
            sourceTabs[2].Tag = catalog.immortalwrt;
            confirmed = Get<CheckBox>("Confirmed");
            download = Get<Button>("DownloadButton");
            import = Get<Button>("ImportButton");
            write = Get<Button>("WriteButton");
            media = Get<ComboBox>("MediaList");
            dropZone = Get<Border>("PreparePanel");

            BindEvents();
            Label("CatalogStamp").Text = "目录快照  " + catalog.generated.Substring(0, 10);
            RefreshDevices(false);
        }

        private FirmwareSource Source { get { return (FirmwareSource)sourceTabs.First(tab => tab.IsChecked == true).Tag; } }
        private FirmwareDevice Device { get { var row = devices.SelectedItem as DeviceRow; return row == null ? null : row.Device; } }
        private ImageRow SelectedImage { get { return images.SelectedItem as ImageRow; } }
        private FirmwareImage Image { get { var row = SelectedImage; return row == null ? null : row.Image; } }
        private bool Busy { get { return request != null || writing || ejecting; } }
        private string Boot { get { return Get<RadioButton>("UefiOption").IsChecked == true ? "uefi" :
            Get<RadioButton>("BiosOption").IsChecked == true ? "bios" : ""; } }

        internal T Get<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        private TextBlock Label(string name) { return Get<TextBlock>(name); }
        private void Show(string name, bool visible) { Get<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed; }

        private static Stream OpenResource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

        private void BindEvents()
        {
            Window.SourceInitialized += (sender, args) =>
            {
                var handle = new WindowInteropHelper(Window).Handle;
                InstallerTheme.ApplyCaption(Window, Window);
                layout.Restore(handle);
            };
            Window.Loaded += async (sender, args) =>
            {
                if (layout.ShowSsh && ssh == null) OpenSsh(null);
                if (settingsDirectory != null || startupCheckStarted) return;
                startupCheckStarted = true;
                await CheckForUpdatesAsync(Window, null);
            };
            Get<Grid>("LayoutRoot").SizeChanged += (sender, args) =>
            {
                var grid = (ColumnDefinition)Window.FindName("CatalogColumn");
                grid.Width = new GridLength(Math.Max(274, Math.Min(322, Math.Round(args.NewSize.Width * 0.285))));
            };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Busy &&
                    Get<ContentControl>("SshWorkspace").Visibility != Visibility.Visible)
                {
                    search.Focus(); search.SelectAll(); args.Handled = true;
                }
            };
            Window.Closing += async (sender, args) =>
            {
                if (Busy)
                {
                    args.Cancel = true;
                    if (request != null) request.Cancel();
                    SetStatus(request != null ? "正在取消镜像准备。" :
                        ejecting ? "正在请求 Windows 安全弹出。" : "请等待介质写入和校验结束。", muted);
                }
                else if (ssh != null && ssh.HasFileOperations)
                {
                    args.Cancel = true;
                    if (closingSsh) return;
                    closingSsh = true;
                    await ssh.StopFileOperationsAsync();
                    closingSsh = false;
                    await Window.Dispatcher.InvokeAsync(new Action(() => { if (Window.IsLoaded) Window.Close(); }));
                }
                else layout.Save(Window);
            };
            Window.Closed += (sender, args) =>
            {
                ClearWrittenSshPassword();
                if (ssh != null) ssh.Close();
            };
            foreach (var tab in sourceTabs) tab.Checked += (sender, args) => RefreshDevices(false);
            search.TextChanged += (sender, args) => RefreshDevices(true);
            search.PreviewKeyDown += SearchKeyDown;
            Get<Button>("ClearSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            Get<Button>("SearchDevicesButton").Click += (sender, args) => { search.Focus(); search.SelectAll(); };
            Get<Button>("SwitchSource").Click += (sender, args) =>
            {
                if (alternateTab != null) alternateTab.IsChecked = true;
                search.Focus();
            };
            Get<Button>("R4SShortcut").Click += (sender, args) => SearchFor("R4S");
            Get<Button>("X86Shortcut").Click += (sender, args) => SearchFor("x86/64");
            devices.SelectionChanged += (sender, args) => { if (!updating) SelectDevice(); };
            Get<RadioButton>("UefiOption").Checked += (sender, args) => { if (!updating) RefreshImages(); };
            Get<RadioButton>("BiosOption").Checked += (sender, args) => { if (!updating) RefreshImages(); };
            images.SelectionChanged += (sender, args) => { if (!updating) { ResetFirstBoot(); ResetPreparation(); } };
            confirmed.Checked += (sender, args) => UpdateActions();
            confirmed.Unchecked += (sender, args) => UpdateActions();
            media.SelectionChanged += (sender, args) =>
            {
                confirmed.IsChecked = false;
                if (!writing) Show("MediaProgressRow", false);
                UpdateActions();
            };
            Get<Button>("RefreshMedia").Click += async (sender, args) => await RefreshMediaAsync();
            Get<Button>("EjectMedia").Click += async (sender, args) => await EjectCompletedAsync();
            Get<Button>("RepeatWrite").Click += async (sender, args) =>
            {
                if (Busy || !writeComplete) return;
                ResetCompletion();
                media.ItemsSource = null;
                SetStatus("请选择要写入的介质。", muted);
                await RefreshMediaAsync();
            };
            Get<Button>("GuideButton").Click += (sender, args) => OpenGuide();
            Get<Button>("AboutButton").Click += (sender, args) => ShowAbout();
            Get<Button>("ChannelButton").Click += (sender, args) => OpenLink("https://www.youtube.com/@naiyou");
            Get<Button>("TelegramButton").Click += (sender, args) => OpenLink("https://t.me/naiyous");
            var themeButton = Get<Button>("ThemeButton");
            var themeMenu = SshContextMenu.Create(Window, true);
            themeButton.ContextMenu = themeMenu;
            themeMenu.PlacementTarget = themeButton;
            themeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            foreach (string name in InstallerTheme.Names)
            {
                if (name == InstallerTheme.Names[3]) themeMenu.Items.Add(new Separator());
                var preview = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (Color color in InstallerTheme.Preview(name))
                {
                    var chip = new Rectangle { Width = 13, Height = 13, RadiusX = 3, RadiusY = 3,
                        Margin = new Thickness(0, 0, 3, 0), StrokeThickness = 1,
                        Fill = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };
                    chip.SetResourceReference(Shape.StrokeProperty, "ControlStroke");
                    preview.Children.Add(chip);
                }
                preview.Children.Add(new TextBlock { Text = name, Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center });
                var choice = new MenuItem
                {
                    Header = preview, Tag = name, IsCheckable = true,
                    ToolTip = InstallerTheme.IsDarkTheme(name) ? "深色主题" : "浅色主题"
                };
                AutomationProperties.SetName(choice, name);
                choice.Click += (sender, args) =>
                {
                    theme.Apply(name);
                    layout.Terminal.Apply(Window, theme.IsDark);
                    layout.Theme = theme.Name;
                    InstallerTheme.ApplyCaption(Window, Window);
                    if (ssh != null) ssh.RefreshAppearance();
                    layout.Save(Window);
                };
                themeMenu.Items.Add(choice);
            }
            themeMenu.Items.Add(new Separator());
            SshContextMenu.Add(themeMenu, "会话外观…", true, (sender, args) => ShowTerminalAppearance());
            SshContextMenu.Add(themeMenu, "字体设置…", true, (sender, args) => ShowFonts());
            themeMenu.Opened += (sender, args) =>
            {
                foreach (var item in themeMenu.Items.OfType<MenuItem>().Where(item => item.IsCheckable))
                    item.IsChecked = (string)item.Tag == theme.Name;
            };
            themeButton.Click += (sender, args) => themeMenu.IsOpen = !themeMenu.IsOpen;
            var configurationButton = Get<Button>("ConfigurationButton");
            var configurationMenu = SshContextMenu.Create(Window);
            configurationButton.ContextMenu = configurationMenu;
            configurationMenu.PlacementTarget = configurationButton;
            configurationMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            SshContextMenu.Add(configurationMenu, "导入配置…", true, (sender, args) => ImportConfiguration());
            SshContextMenu.Add(configurationMenu, "导出配置…", true,
                (sender, args) => PortableConfiguration.ExportToFile(Window, workspaceStore, layout));
            configurationButton.Click += (sender, args) => configurationMenu.IsOpen = !configurationMenu.IsOpen;
            Get<Button>("SshButton").Click += (sender, args) => OpenSsh(null);
            Get<Button>("FirmwareButton").Click += (sender, args) => SwitchWorkspace(false);
            Get<Button>("ConnectWrittenRouter").Click += (sender, args) => OpenWrittenRouter();
            Get<Button>("FirstBootToggle").Click += (sender, args) =>
            {
                bool expand = Get<StackPanel>("FirstBootFields").Visibility != Visibility.Visible;
                Show("FirstBootFields", expand);
                UpdateActions();
                if (expand)
                {
                    var address = Get<TextBox>("FirstBootAddress");
                    address.Focus();
                    address.BringIntoView();
                }
            };
            Get<TextBox>("FirstBootAddress").TextChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("FirstBootPassword").PasswordChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("FirstBootConfirmation").PasswordChanged += (sender, args) => UpdateActions();
            var pppoe = Get<CheckBox>("FirstBootPppoe");
            pppoe.Checked += (sender, args) => { Show("PppoeCredentials", true); UpdateActions(); };
            pppoe.Unchecked += (sender, args) =>
            {
                Show("PppoeCredentials", false);
                Get<TextBox>("PppoeUser").Clear();
                Get<PasswordBox>("PppoePassword").Clear();
                UpdateActions();
            };
            Get<TextBox>("PppoeUser").TextChanged += (sender, args) => UpdateActions();
            Get<PasswordBox>("PppoePassword").PasswordChanged += (sender, args) => UpdateActions();
            download.Click += async (sender, args) => await PrepareAsync(null);
            Get<Button>("DownloadedImagesButton").Click += async (sender, args) => await ShowDownloadedImagesAsync();
            import.Click += async (sender, args) =>
            {
                var picker = new OpenFileDialog { Title = "选择固件镜像", Filter = "磁盘镜像 (*.img;*.img.gz)|*.img;*.img.gz|所有文件 (*.*)|*.*" };
                if (picker.ShowDialog(Window) == true) await PrepareAsync(picker.FileName);
            };
            write.Click += async (sender, args) => await WriteAsync();
            Get<Button>("CancelButton").Click += (sender, args) => { if (request != null) request.Cancel(); };
            dropZone.DragEnter += HighlightDrop;
            dropZone.DragOver += HighlightDrop;
            dropZone.DragLeave += (sender, args) => SetDropHighlight(false);
            dropZone.Drop += HandleDrop;
            Get<Grid>("ProgressTrack").SizeChanged += (sender, args) => RenderProgress(false);
        }

        private void SearchFor(string query)
        {
            search.Text = query;
            search.Focus();
            search.SelectAll();
        }

        private void SearchKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape) { search.Clear(); args.Handled = true; return; }
            if ((args.Key != Key.Enter && args.Key != Key.Down) || devices.Items.Count == 0) return;
            if (devices.SelectedIndex < 0) devices.SelectedIndex = 0;
            devices.ScrollIntoView(devices.SelectedItem);
            devices.UpdateLayout();
            var item = devices.ItemContainerGenerator.ContainerFromItem(devices.SelectedItem) as ListBoxItem;
            if (item != null) item.Focus();
            args.Handled = true;
        }

        private void RefreshDevices(bool keepSelection)
        {
            var previous = Device;
            var query = search.Text.Trim();
            var source = Source;
            var matches = source.Search(query);
            if (query.Length == 0 && source == catalog.istore)
                matches = matches.OrderBy(device =>
                {
                    int index = Array.IndexOf(CommonIstore, device.id);
                    return index < 0 ? CommonIstore.Length : index;
                });
            var found = matches.Select(device => new DeviceRow(device, source == catalog.istore)).ToArray();
            alternateTab = query.Length > 0 && found.Length == 0 ? sourceTabs.FirstOrDefault(tab =>
                tab.Tag != source && ((FirmwareSource)tab.Tag).Search(query).Any()) : null;
            Show("SearchHint", search.Text.Length == 0);
            Show("SearchShortcut", search.Text.Length == 0);
            Show("ClearSearch", search.Text.Length > 0);
            Label("SearchCount").Text = String.Format(query.Length == 0 ? "全部 {0:N0} 个型号" : "找到 {0:N0} 个型号", found.Length);
            Show("NoMatches", found.Length == 0);
            Show("SwitchSource", alternateTab != null);
            if (alternateTab != null)
                Get<Button>("SwitchSource").Content = "在 " + ((FirmwareSource)alternateTab.Tag).Name + " 查看";
            updating = true;
            try
            {
                devices.ItemsSource = found;
                if (keepSelection) devices.SelectedItem = found.FirstOrDefault(row => row.Device == previous);
            }
            finally { updating = false; }
            if (found.Length != 0) devices.ScrollIntoView(devices.SelectedItem ?? found[0]);
            if (previous != Device || Device == null) SelectDevice();
        }

        private void SelectDevice()
        {
            var device = Device;
            Show("Welcome", device == null);
            Show("SelectionPane", device != null);
            updating = true;
            try
            {
                Get<RadioButton>("UefiOption").IsChecked = false;
                Get<RadioButton>("BiosOption").IsChecked = false;
            }
            finally { updating = false; }
            if (device != null)
            {
                Label("ModelTitle").Text = device.Name;
                var source = Source;
                Get<Button>("GuideButton").Content = source == catalog.immortalwrt ? "官方固件选择器" : "官方安装说明";
                Label("ModelDetails").Text = String.Join("  ·  ", new[] { source.Name,
                    DeviceRow.Platform(device), device.variants == null ? null : String.Join(" / ", device.variants) }
                    .Where(value => !String.IsNullOrWhiteSpace(value)));
                Show("BootPanel", device.IsX86);
            }
            RefreshImages();
        }

        private void RefreshImages() { RefreshImageList(false); }

        private void RefreshImageList(bool keepSelection)
        {
            var device = Device;
            var selected = keepSelection ? Image : null;
            var available = device == null ? new FirmwareImage[0] : device.StartupImages(Boot, Source == catalog.istore).ToArray();
            bool compareFormats = available.Any(image => image.filesystem == "squashfs") &&
                available.Any(image => image.filesystem == "ext4");
            var downloaded = device == null || (device.IsX86 && Boot.Length == 0) ? new SavedFirmware[0] :
                files.Library.List().Where(entry => entry.Matches(Source, device) &&
                    device.SupportsStartupImage(entry.Image, Boot, Source == catalog.istore)).ToArray();
            var candidates = available.Select(image => new ImageRow(image, Source.version, compareFormats, device.IsX86,
                    downloaded.FirstOrDefault(entry => entry.MatchesImage(image))))
                .Concat(downloaded.Where(entry => !available.Any(entry.MatchesImage))
                    .Select(entry => new ImageRow(entry.Image, entry.Release, compareFormats, device.IsX86, entry))).ToArray();
            var restored = selected == null ? null : candidates.FirstOrDefault(row => row.FileName == selected.name &&
                String.Equals(row.Image.sha256, selected.sha256, StringComparison.OrdinalIgnoreCase));
            updating = true;
            try
            {
                images.ItemsSource = candidates;
                if (restored != null) images.SelectedItem = restored;
                else if (candidates.Length == 1) images.SelectedIndex = 0;
            }
            finally { updating = false; }
            Show("ImageList", candidates.Length > 0);
            Show("WritePanel", candidates.Length > 0);
            Label("ImageHeading").Text = candidates.Length == 0 && device != null && !device.IsX86 ? "安装资料" : "启动镜像";
            Label("ImageHelp").Text = device == null ? "" : device.IsX86 && Boot.Length == 0 ? "选择目标机器的启动方式后查看镜像。" :
                candidates.Length == 0 ? "此型号请按官方安装说明准备镜像和介质。" :
                candidates.Length > 1 && !compareFormats ? "选择适合目标设备的镜像。" : "";
            Show("ImageHelp", Label("ImageHelp").Text.Length > 0);
            Label("MediaHint").Text = candidates.Length == 0 || device == null ? "" : device.installNote ?? (device.IsX86 ?
                "介质  ·  USB 闪存盘。写完后用目标机器从 U 盘启动。" : "介质  ·  TF 卡和读卡器。写完后断电插卡，再给设备上电。");
            if (restored == null)
            {
                ResetFirstBoot();
                ResetPreparation();
            }
            else UpdateActions();
        }

        private void ResetFirstBoot()
        {
            // A preset belongs to the selected image and hardware.
            Get<TextBox>("FirstBootAddress").Clear();
            Get<PasswordBox>("FirstBootPassword").Clear();
            Get<PasswordBox>("FirstBootConfirmation").Clear();
            Get<CheckBox>("FirstBootPppoe").IsChecked = false;
            Show("FirstBootBroadband", FirstBootImage.SupportsPppoe(Image));
            Show("FirstBootFields", false);
            Show("FirstBootPane", FirstBootImage.Supports(Image));
        }

        internal bool TryReadFirstBoot(out FirstBootSettings settings, out string problem)
        {
            settings = null;
            problem = null;
            if (!FirstBootImage.Supports(Image)) return true;
            try
            {
                var entered = FirstBootSettings.Parse(Get<TextBox>("FirstBootAddress").Text,
                    Get<PasswordBox>("FirstBootPassword").Password, Get<PasswordBox>("FirstBootConfirmation").Password);
                if (FirstBootImage.SupportsPppoe(Image) && Get<CheckBox>("FirstBootPppoe").IsChecked == true)
                    entered.SetPppoe(Get<TextBox>("PppoeUser").Text, Get<PasswordBox>("PppoePassword").Password);
                if (!entered.IsEmpty) settings = entered;
                return true;
            }
            catch (FormatException failure) { problem = failure.Message; return false; }
        }

        private bool RenderFirstBoot()
        {
            FirstBootSettings settings;
            string problem;
            bool valid = TryReadFirstBoot(out settings, out problem);
            bool expanded = Get<StackPanel>("FirstBootFields").Visibility == Visibility.Visible;
            var toggle = Get<Button>("FirstBootToggle");
            toggle.Tag = expanded ? "Expanded" : null;
            toggle.Content = expanded ? "首次启动设置　收起" :
                !valid ? "首次启动设置　需要修改" : settings != null ? "首次启动设置　已填写" :
                FirstBootImage.SupportsPppoe(Image) ? "首次启动设置 · 内网与宽带拨号" : "首次启动设置 · 内网地址与密码";
            System.Windows.Automation.AutomationProperties.SetName(toggle, toggle.Content.ToString());
            var feedback = Label("FirstBootFeedback");
            feedback.Foreground = valid ? (settings == null ? muted : success) : error;
            feedback.Text = !valid ? problem : settings == null ? "留空的项目使用固件默认值。密码在本机转成带盐哈希。" :
                FirstBootSummary(settings);
            return valid;
        }

        private static string FirstBootSummary(FirstBootSettings settings)
        {
            return String.Join("  ·  ", new[] { settings.ManageUrl.Length == 0 ? null : "新后台 " + settings.ManageUrl,
                settings.HasPassword ? "首次启动时更新后台密码" : null,
                settings.HasPppoe ? "已预设宽带拨号" : null }.Where(line => line != null));
        }

        private void ResetPreparation()
        {
            readyImage = null;
            ResetCompletion();
            media.ItemsSource = null;
            mediaProblem = null;
            Show("MediaProgressRow", false);
            confirmed.IsChecked = false;
            Show("PreparePanel", Image != null);
            Show("PrepareProgressRow", false);
            SetProgress(0, false);
            SetStatus(Device == null ? "选择设备开始制作。" : Image == null ? "选择适用的启动镜像。" : "可以下载镜像，也可以校验本地文件。", muted);
            UpdateActions();
        }

        private void ResetCompletion()
        {
            ClearWrittenSshPassword();
            writtenSshAddress = writtenSshName = null;
            writeComplete = false;
            ejected = false;
            completedDisk = null;
            Show("EjectStatus", false);
        }

        private void ClearWrittenSshPassword()
        {
            if (writtenSshPassword == null) return;
            writtenSshPassword.Dispose();
            writtenSshPassword = null;
        }

        private void UpdateActions()
        {
            bool idle = !Busy;
            bool hasImage = Image != null;
            bool validated = readyImage != null;
            bool selectedMedia = media.SelectedItem is MediaDisk;
            Get<Button>("DownloadedImagesButton").IsEnabled = idle;
            Get<Grid>("CatalogPane").IsEnabled = idle;
            Get<StackPanel>("BootPanel").IsEnabled = idle;
            Get<Border>("FirstBootPane").IsEnabled = idle;
            images.IsEnabled = idle;
            download.IsEnabled = import.IsEnabled = idle && hasImage;
            Show("WriteHint", !writeComplete);
            Show("MediaControls", validated && !writeComplete);
            Show("WriteComplete", writeComplete);
            media.IsEnabled = idle && validated && !writeComplete && !detectingMedia && media.HasItems;
            Get<Button>("RefreshMedia").IsEnabled = idle && validated && !writeComplete && !detectingMedia;
            var eject = Get<Button>("EjectMedia");
            eject.IsEnabled = idle && completedDisk != null && !ejected;
            eject.Content = ejected ? "已安全弹出" : ejecting ? "正在弹出…" : "安全弹出";
            Get<Button>("RepeatWrite").IsEnabled = idle && writeComplete;
            confirmed.IsEnabled = media.IsEnabled && selectedMedia;
            bool presetValid = RenderFirstBoot();
            write.IsEnabled = confirmed.IsEnabled && confirmed.IsChecked == true && presetValid;
            Show("CancelButton", request != null);
            download.Content = request != null ? "正在准备…" : validated ? "重新校验" :
                SelectedImage != null && SelectedImage.Saved != null ? "使用已下载镜像" : "下载并校验";
            download.Style = (Style)Window.FindResource(validated ? typeof(Button) : (object)"Primary");
            import.Content = validated ? "更换本地镜像" : "选择本地文件";
            write.Content = writing ? "制作中…" : "开始写入";
            Label("WriteHint").Text = !validated ? "镜像通过 SHA-256 后可写入。" : !presetValid ? "请修正首次启动设置。" :
                detectingMedia ? "正在检测 U 盘和 TF 卡…" : mediaProblem ??
                (media.HasItems ? "请选择目标 U 盘或 TF 卡，并核对名称和容量。" : "未发现可写的 U 盘或 TF 卡。插入后点刷新。");
            SetStage("TargetStage", Device == null ? "Current" : "Complete");
            SetStage("ImageStage", Device == null ? null : validated ? "Complete" : "Current");
            SetStage("MediaStage", writeComplete ? "Complete" : validated ? "Current" : null);
            SetDropHighlight(false);
        }

        private void SetStage(string name, string state)
        {
            var label = Label(name);
            label.Tag = state;
            ((Border)label.Parent).Tag = state;
            AutomationProperties.SetItemStatus(label, state == "Current" ? "当前步骤" : state == "Complete" ? "已完成" : "");
        }

        private static string GetDroppedFile(DragEventArgs args)
        {
            var paths = args.Data.GetData(DataFormats.FileDrop, false) as string[];
            if (paths == null || paths.Length != 1) return null;
            string path = paths[0];
            return path.EndsWith(".img", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".img.gz", StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        private void SetDropHighlight(bool active)
        {
            bool validated = readyImage != null;
            dropZone.BorderBrush = active ? accent : validated ? success : (Brush)Window.FindResource("Stroke");
            dropZone.Background = (Brush)Window.FindResource(active ? "Hover" : validated ? "ReadySurface" : "Inset");
            Label("DropTitle").Text = active ? "松开后校验此镜像" : validated ? "SHA-256 校验通过" : "已有镜像？拖到这里";
            Label("DropTitle").Foreground = active ? accent : validated ? success : ink;
            Get<Rectangle>("ProgressFill").Fill = validated ? success : accent;
        }

        private void HighlightDrop(object sender, DragEventArgs args)
        {
            bool valid = !Busy && Image != null && GetDroppedFile(args) != null;
            args.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
            SetDropHighlight(valid);
        }

        internal async void HandleDrop(object sender, DragEventArgs args)
        {
            args.Handled = true;
            SetDropHighlight(false);
            if (Busy || Image == null) return;
            string path = GetDroppedFile(args);
            if (path == null) { SetStatus("请选择一个 .img 或 .img.gz 文件。", error); return; }
            await PrepareAsync(path);
        }

        private void SetStatus(string message, Brush brush)
        {
            var status = Label("StatusText");
            status.Text = message;
            status.ToolTip = message;
            status.Foreground = brush;
            Get<Ellipse>("StatusDot").Fill = brush;
            var peer = UIElementAutomationPeer.FromElement(status);
            if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void SetProgress(int percent, bool animate)
        {
            percentage = Math.Max(0, Math.Min(100, percent));
            Label("PercentLabel").Text = percentage + "%";
            RenderProgress(animate);
        }

        private void RenderProgress(bool animate)
        {
            var fill = Get<Rectangle>("ProgressFill");
            double width = Get<Grid>("ProgressTrack").ActualWidth * percentage / 100;
            if (animate && SystemParameters.ClientAreaAnimation)
                fill.BeginAnimation(FrameworkElement.WidthProperty,
                    new DoubleAnimation(fill.Width, width, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            else { fill.BeginAnimation(FrameworkElement.WidthProperty, null); fill.Width = width; }
        }

        internal async Task PrepareAsync(string path)
        {
            if (Busy || Image == null || Device == null) return;
            var row = SelectedImage;
            bool useSaved = path == null && row.Saved != null;
            ResetPreparation();
            request = new CancellationTokenSource();
            var current = request;
            Show("PrepareProgressRow", true);
            SetStatus(path == null && !useSaved ? "正在从官方目录下载并校验镜像…" : "正在校验本地镜像…", muted);
            UpdateActions();
            try
            {
                var progress = new Progress<int>(value => { if (request == current) SetProgress(value, true); });
                readyImage = useSaved ? await files.PrepareSavedAsync(row.Saved, progress, current.Token) :
                    await files.PrepareAsync(Source, Device, row.Image, path, progress, current.Token);
                if (path == null && !useSaved) row.SetSaved(files.FindSaved(Source, Device, row.Image));
                SetProgress(100, true);
                SetStatus(useSaved || path != null ? "SHA-256 校验通过。核对硬件后即可制作启动介质。" :
                    "SHA-256 校验通过，镜像已保存到「已下载镜像」。", success);
            }
            catch (OperationCanceledException)
            {
                SetStatus(current.IsCancellationRequested ? "已取消镜像准备。" : "下载超时，请重试。", muted);
                Show("PrepareProgressRow", false);
            }
            catch (Exception failure)
            {
                SetStatus(failure.Message, error);
                Show("PrepareProgressRow", false);
            }
            finally { current.Dispose(); request = null; UpdateActions(); }
            if (readyImage != null) await RefreshMediaAsync();
        }

        private FirmwareDevice FindSavedDevice(SavedFirmware item, out RadioButton tab)
        {
            tab = item == null ? null : sourceTabs.FirstOrDefault(choice => ((FirmwareSource)choice.Tag).Name == item.Source);
            if (tab == null) return null;
            var source = (FirmwareSource)tab.Tag;
            return source.devices.FirstOrDefault(device => item.Matches(source, device) &&
                device.SupportsStartupImage(item.Image, SavedBoot(item), source == catalog.istore));
        }

        private static string SavedBoot(SavedFirmware item) { return item.Image.type == "combined-efi" ? "uefi" : "bios"; }

        private async Task ShowDownloadedImagesAsync()
        {
            if (Busy) return;
            var dialog = Dialog("已下载镜像", 620);
            var content = new StackPanel { Margin = new Thickness(20) };
            var summary = new TextBlock { Margin = new Thickness(2, 0, 0, 8) };
            var list = new ListBox { MinHeight = 160, MaxHeight = 310, ItemTemplate = SavedImageTemplate() };
            AutomationProperties.SetName(list, "已下载的固件版本");
            var surface = new Border { Child = list, Padding = new Thickness(5), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
            surface.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(2, 8, 0, 0) };
            note.SetResourceReference(TextBlock.ForegroundProperty, "Error");
            content.Children.Add(summary);
            content.Children.Add(surface);
            content.Children.Add(note);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var remove = new Button { Content = "删除…", Style = (Style)Window.FindResource("Quiet"), Margin = new Thickness(0, 0, 7, 0) };
            var close = new Button { Content = "关闭", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
            var use = new Button { Content = "使用所选镜像", IsDefault = true, Style = (Style)Window.FindResource("Primary") };
            actions.Children.Add(remove);
            actions.Children.Add(close);
            actions.Children.Add(use);
            content.Children.Add(actions);
            dialog.Content = content;

            Action updateButtons = () =>
            {
                var selected = list.SelectedItem as SavedFirmware;
                RadioButton sourceTab;
                remove.IsEnabled = selected != null;
                use.IsEnabled = FindSavedDevice(selected, out sourceTab) != null;
                use.ToolTip = selected != null && !use.IsEnabled ? "当前设备目录无法确认这个镜像的适用机型。" : null;
            };
            Action refresh = () =>
            {
                var saved = files.Library.List();
                list.ItemsSource = saved;
                summary.Text = saved.Length == 0 ? "下载并校验镜像后，会自动保存在这里。" :
                    saved.Length + " 个镜像  ·  占用 " + SavedFirmware.FormatSize(saved.Sum(item => item.Bytes));
                updateButtons();
            };
            list.SelectionChanged += (sender, args) => updateButtons();
            remove.Click += (sender, args) =>
            {
                var selected = list.SelectedItem as SavedFirmware;
                if (selected == null || !InstallerDialog.Confirm(dialog, "删除已下载镜像", "要删除这个版本的本地镜像吗？",
                    "删除镜像", selected.Image.name)) return;
                note.Visibility = Visibility.Collapsed;
                try
                {
                    string savedPath = files.Library.GetImagePath(selected);
                    files.Library.Remove(selected);
                    if (String.Equals(readyImage, savedPath, StringComparison.OrdinalIgnoreCase)) ResetPreparation();
                    RefreshImageList(true);
                    refresh();
                }
                catch (IOException failure) { note.Text = failure.Message; note.Visibility = Visibility.Visible; }
                catch (UnauthorizedAccessException failure) { note.Text = failure.Message; note.Visibility = Visibility.Visible; }
            };
            use.Click += (sender, args) => { if (use.IsEnabled) dialog.DialogResult = true; };
            refresh();
            if (dialog.ShowDialog() != true) return;
            var chosen = (SavedFirmware)list.SelectedItem;
            RadioButton tab;
            var device = FindSavedDevice(chosen, out tab);
            if (device == null) return;
            tab.IsChecked = true;
            search.Clear();
            devices.SelectedItem = devices.Items.OfType<DeviceRow>().FirstOrDefault(row => row.Device == device);
            if (device.IsX86) Get<RadioButton>(SavedBoot(chosen) == "uefi" ? "UefiOption" : "BiosOption").IsChecked = true;
            RefreshImageList(true);
            var rowToUse = images.Items.OfType<ImageRow>().FirstOrDefault(row => row.Saved != null && row.Saved.MatchesImage(chosen.Image));
            if (rowToUse == null) { SetStatus("该镜像已从本地库移除。", error); return; }
            images.SelectedItem = rowToUse;
            await PrepareAsync(null);
        }

        private static DataTemplate SavedImageTemplate()
        {
            var lines = new FrameworkElementFactory(typeof(StackPanel));
            var heading = new FrameworkElementFactory(typeof(TextBlock));
            heading.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Heading"));
            heading.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            heading.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            lines.AppendChild(heading);
            var details = new FrameworkElementFactory(typeof(TextBlock));
            details.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Details"));
            details.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            details.SetResourceReference(TextBlock.FontSizeProperty, "UiCaptionSize");
            details.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            lines.AppendChild(details);
            return new DataTemplate { VisualTree = lines };
        }

        private async Task RefreshMediaAsync()
        {
            if (detectingMedia || Busy || writeComplete || readyImage == null) return;
            string imagePath = readyImage;
            var previous = media.SelectedItem as MediaDisk;
            detectingMedia = true;
            mediaProblem = null;
            UpdateActions();
            try
            {
                var disks = await Task.Run(() => MediaDisk.List());
                if (readyImage == imagePath)
                {
                    media.ItemsSource = disks;
                    media.SelectedItem = previous == null ? null : disks.FirstOrDefault(previous.Matches);
                    confirmed.IsChecked = false;
                }
            }
            catch (Exception failure)
            {
                if (readyImage == imagePath)
                {
                    media.ItemsSource = null;
                    mediaProblem = "无法读取磁盘列表。请点刷新重试。";
                    SetStatus(failure.Message, error);
                }
            }
            finally
            {
                detectingMedia = false;
                UpdateActions();
            }
            if (readyImage != null && readyImage != imagePath) await RefreshMediaAsync();
        }

        private void SetMediaProgress(string message, Brush color, int percentage, bool indeterminate)
        {
            Show("MediaProgressRow", true);
            var bar = Get<ProgressBar>("MediaProgress");
            bar.IsIndeterminate = indeterminate;
            bar.Value = percentage;
            bar.Foreground = color;
            Label("MediaStatus").Text = message;
            Label("MediaStatus").Foreground = color;
            SetStatus(message, color);
        }

        private void ShowWriteComplete(MediaDisk disk, FirstBootSettings settings)
        {
            media.SelectedItem = null;
            writeComplete = true;
            Label("CompleteDisk").Text = disk.Display;
            Label("CompleteStep").Text = Device.IsX86 ? "已通过读回校验。弹出后，用此介质启动目标机器。" :
                "已通过读回校验。弹出后，按机型说明插卡并启动。";
            string address = settings == null ? "" : settings.ManageUrl;
            Uri management;
            writtenSshAddress = Uri.TryCreate(address, UriKind.Absolute, out management) ? management.Host : null;
            writtenSshName = Device.Name;
            ClearWrittenSshPassword();
            writtenSshPassword = settings == null ? null : settings.SshPassword();
            string synchronization = writtenSshAddress == null && writtenSshPassword != null
                ? "点「启动后连接 SSH」，填写路由器地址即可使用本次预设密码。" : null;
            if (writtenSshAddress != null)
            {
                try
                {
                    EnsureSsh();
                    if (ssh.SyncWrittenRouter(writtenSshAddress, writtenSshName, writtenSshPassword))
                    {
                        ClearWrittenSshPassword();
                        synchronization = "已同步到 SSH 设备，路由器启动后即可连接。";
                    }
                    else synchronization = "SSH 设备未能写入配置，请查看 SSH 页的提示。";
                }
                catch (IOException) { synchronization = "SSH 设备同步失败，可在 SSH 页手动添加。"; }
                catch (UnauthorizedAccessException) { synchronization = "SSH 设备同步失败，可在 SSH 页手动添加。"; }
                catch (System.Security.Cryptography.CryptographicException) { synchronization = "未能保存 SSH 密码。"; }
                catch (FormatException) { synchronization = "内网地址无法同步到 SSH 设备。"; }
            }
            string broadband = settings != null && settings.HasPppoe ? "将光猫接到 WAN 口，路由器启动后会尝试拨号。" : null;
            Label("CompleteAddress").Text = String.Join("\n", new[] { address.Length > 0 ? "启动后访问 " + address : null, synchronization, broadband }
                .Where(line => line != null));
            Show("CompleteAddress", address.Length > 0 || synchronization != null || broadband != null);
            Show("MediaProgressRow", false);
            UpdateActions();
            SetStatus("写入完成，已通过读回校验。", success);
        }

        private void SetEjectStatus(string message, Brush color)
        {
            Show("EjectStatus", true);
            Label("EjectStatus").Text = message;
            Label("EjectStatus").Foreground = color;
            SetStatus(message, color);
        }

        private async Task EjectCompletedAsync()
        {
            if (Busy || !writeComplete || completedDisk == null || ejected) return;
            var disk = completedDisk;
            ejecting = true;
            UpdateActions();
            SetEjectStatus("正在请求 Windows 安全弹出…", muted);
            try
            {
                await Task.Run(() => MediaEject.Eject(disk));
                ejected = true;
                SetEjectStatus("已安全弹出，可以拔出介质。", success);
            }
            catch (Exception failure) { SetEjectStatus(failure.Message, error); }
            finally { ejecting = false; UpdateActions(); }
        }

        private async Task WriteAsync()
        {
            FirstBootSettings settings;
            string problem;
            var disk = media.SelectedItem as MediaDisk;
            if (!write.IsEnabled || Busy || disk == null || readyImage == null || Image == null ||
                !TryReadFirstBoot(out settings, out problem)) return;
            writing = true;
            UpdateActions();
            bool rescan = false;
            try
            {
                SetMediaProgress("正在准备写入镜像…", accent, 0, true);
                StagedImage staged;
                request = new CancellationTokenSource();
                UpdateActions();
                try
                {
                    staged = settings == null ? await files.PrepareRawAsync(readyImage, Image.sha256, disk.Size, request.Token) :
                        await files.PrepareFirstBootAsync(readyImage, Image, settings, request.Token);
                    if (request.IsCancellationRequested)
                    {
                        staged.Dispose();
                        request.Token.ThrowIfCancellationRequested();
                    }
                }
                finally { request.Dispose(); request = null; UpdateActions(); }
                using (staged)
                {
                    RawMedia.CheckLength(new FileInfo(staged.Path).Length, disk.Size);
                    SetMediaProgress("等待 Windows 管理员授权…", accent, 0, true);
                    await MediaWorker.StartAsync(staged.Path, staged.Digest, disk, new Progress<MediaReport>(status =>
                    {
                        if (status.Phase == "rescan") { rescan = true; return; }
                        if (status.Phase == "check") SetMediaProgress("正在核对目标介质和镜像…", accent, 0, true);
                        if (status.Phase == "clear") SetMediaProgress("正在清理旧分区…", accent, 0, true);
                        if (status.Phase == "write") SetMediaProgress("正在写入磁盘 " + disk.Number + "  ·  " + status.Percent + "%", accent, status.Percent, false);
                        if (status.Phase == "verify") SetMediaProgress("正在读回校验  ·  " + status.Percent + "%", accent, status.Percent, false);
                    }));
                }
                ShowWriteComplete(disk, settings);
                // The image changes the partition identity. Capture it again before offering eject.
                try { completedDisk = await Task.Run(() => MediaDisk.List().SingleOrDefault(disk.SameDevice)); }
                catch (Exception) { completedDisk = null; }
                if (completedDisk == null)
                    SetEjectStatus("无法重新识别该介质。可在 Windows 任务栏查看安全删除选项。", muted);
                else if (rescan)
                    SetEjectStatus("Windows 未能刷新盘符。可先安全弹出介质。", muted);
            }
            catch (OperationCanceledException) { SetMediaProgress("已取消准备镜像。", muted, 0, false); }
            catch (Win32Exception failure)
            {
                SetMediaProgress(failure.NativeErrorCode == 1223 ? "已取消管理员授权。重新勾选确认即可重试。" : failure.Message, error, 0, false);
            }
            catch (Exception failure) { SetMediaProgress(failure.Message, error, 0, false); }
            finally { confirmed.IsChecked = false; writing = false; UpdateActions(); }
        }

        private void OpenGuide()
        {
            if (Device == null) return;
            OpenLink(Device.Guide(Boot, Source));
        }

        private void OpenLink(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Win32Exception failure) { SetStatus(failure.Message, error); }
        }

        private Window Dialog(string title, double width)
        {
            return InstallerDialog.Create(Window, title, width);
        }

        private void EnsureSsh()
        {
            if (ssh == null)
            {
                EmbeddedSshEditor.EnsureLoaded();
                ssh = new SshWorkspace(Window, layout, settingsDirectory, workspaceStore);
                Get<ContentControl>("SshWorkspace").Content = ssh.View;
            }
        }

        private void ImportConfiguration()
        {
            EnsureSsh();
            if (!ssh.ImportBackup(true)) return;
            layout.ApplyImported(workspaceStore.Data);
            theme.Apply(layout.Theme);
            layout.Terminal.Apply(Window, theme.IsDark);
            UiTypography.SetFontResources(Window, layout);
            InstallerTheme.ApplyCaption(Window, Window);
            ssh.RefreshAppearance();
            layout.Save(Window);
            InstallerDialog.Inform(Window, "配置已导入", "界面设置已应用，SSH 设备和命令收藏已合并。");
        }

        private void OpenSsh(string address)
        {
            EnsureSsh();
            SwitchWorkspace(true);
            ssh.Open(address);
        }

        private void OpenWrittenRouter()
        {
            EnsureSsh();
            SwitchWorkspace(true);
            if (ssh.Open(writtenSshAddress, writtenSshName, writtenSshPassword)) ClearWrittenSshPassword();
        }

        private void ShowTerminalAppearance()
        {
            var appearance = layout.Terminal.Edit(Window, Dialog("会话外观", 420), theme.IsDark);
            if (appearance == null) return;
            layout.Terminal = appearance;
            layout.Terminal.Apply(Window, theme.IsDark);
            if (ssh != null) ssh.RefreshAppearance();
            layout.Save(Window);
        }

        private void ShowFonts()
        {
            var dialog = Dialog("字体设置", 380);
            var body = new StackPanel { Margin = new Thickness(20) };
            var uiSize = FontChoice(body, "界面字号", Enumerable.Range(UiTypography.MinimumFontSize,
                UiTypography.MaximumFontSize - UiTypography.MinimumFontSize + 1), layout.UiFontSize);
            uiSize.ToolTip = "用于刷机页、设备列表、按钮和设置窗口。";
            var fonts = UiTypography.TerminalFonts();
            var family = FontChoice(body, "终端字体", fonts, fonts.Contains(layout.TerminalFont) ? layout.TerminalFont : fonts[0]);
            var terminalSize = FontChoice(body, "终端字号", Enumerable.Range(12, 19), layout.TerminalFontSize);
            var menuSize = FontChoice(body, "弹出菜单字号", Enumerable.Range(12, 11), layout.MenuFontSize);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
            var save = new Button { Content = "保存", IsDefault = true, Style = (Style)Window.FindResource("Primary") };
            save.Click += (sender, args) => dialog.DialogResult = true;
            bar.Children.Add(cancel);
            bar.Children.Add(save);
            body.Children.Add(bar);
            dialog.Content = body;
            if (dialog.ShowDialog() != true) return;
            layout.UiFontSize = (int)uiSize.SelectedItem;
            layout.TerminalFont = (string)family.SelectedItem;
            layout.TerminalFontSize = (int)terminalSize.SelectedItem;
            layout.MenuFontSize = (int)menuSize.SelectedItem;
            UiTypography.SetFontResources(Window, layout);
            if (ssh != null) ssh.RefreshAppearance();
            layout.Save(Window);
        }

        private static ComboBox FontChoice(StackPanel body, string label, System.Collections.IEnumerable choices, object selected)
        {
            body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4) });
            var field = new ComboBox { ItemsSource = choices, SelectedItem = selected, MinHeight = 32, Margin = new Thickness(0, 0, 0, 12) };
            AutomationProperties.SetName(field, label);
            body.Children.Add(field);
            return field;
        }

        private void SwitchWorkspace(bool showSsh)
        {
            layout.ShowSsh = showSsh;
            Show("FirmwareWorkspace", !showSsh);
            Show("FirmwareFooter", !showSsh);
            Show("SshWorkspace", showSsh);
            Show("Stages", !showSsh);
            var current = Get<Button>(showSsh ? "SshButton" : "FirmwareButton");
            var other = Get<Button>(showSsh ? "FirmwareButton" : "SshButton");
            current.Tag = "Active";
            other.Tag = null;
            AutomationProperties.SetItemStatus(current, "当前页面");
            AutomationProperties.SetItemStatus(other, "");
        }

        private void ShowAbout()
        {
            var dialog = Dialog("关于路舟", 440);
            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "路舟  " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) +
                    "\n\n制作 OpenWrt、iStoreOS、ImmortalWrt 启动介质。通过 SSH 管理软路由、NAS 和服务器。" });
            var check = new Button { Content = "检查更新", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0) };
            var result = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
            result.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
            check.Click += async (sender, args) =>
            {
                check.IsEnabled = false;
                result.Visibility = Visibility.Visible;
                result.Text = "正在检查更新…";
                try { await CheckForUpdatesAsync(dialog, result); }
                finally { check.IsEnabled = true; }
            };
            content.Children.Add(check);
            content.Children.Add(result);
            foreach (var license in new[] { new[] { "界面备用字体许可", "UiFontLicense" },
                new[] { "DejaVu Sans Mono 字体许可", "MonoFontLicense" }, new[] { "AvalonEdit 编辑器许可", "AvalonEditLicense" },
                new[] { "Markdown 预览组件许可", "MarkdownLicense" } })
            {
                using (var reader = new StreamReader(OpenResource(license[1])))
                {
                    var licenseText = new TextBox { Text = reader.ReadToEnd(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 190 };
                    licenseText.SetResourceReference(Control.FontSizeProperty, "UiLabelSize");
                    content.Children.Add(new Expander { Header = license[0], Margin = new Thickness(0, 12, 0, 0), Content = licenseText });
                }
            }
            dialog.Content = content;
            dialog.ShowDialog();
        }

        private async Task CheckForUpdatesAsync(Window owner, TextBlock feedback)
        {
            if (checkingUpdates || installingUpdate)
            {
                if (feedback != null) feedback.Text = "更新检查已在进行。";
                return;
            }
            checkingUpdates = true;
            try
            {
                var update = await updates.CheckAsync();
                if (!owner.IsVisible) return;
                if (update == null)
                {
                    if (feedback != null) feedback.Text = "当前已是最新版本。";
                    return;
                }
                if (Busy || (ssh != null && ssh.HasFileOperations))
                {
                    if (feedback != null) feedback.Text = "发现 " + update.DisplayVersion + "，请在当前操作结束后更新。";
                    return;
                }
                if (feedback != null) feedback.Text = "发现版本 " + update.DisplayVersion + "。";
                ShowUpdate(owner, update);
            }
            catch (Exception failure)
            {
                if (feedback != null) feedback.Text = "检查更新失败。 " + failure.Message;
            }
            finally { checkingUpdates = false; }
        }

        private void ShowUpdate(Window owner, AvailableUpdate update)
        {
            var dialog = Dialog("路舟更新", 390);
            dialog.Owner = owner;
            var body = new StackPanel { Margin = new Thickness(20) };
            var heading = new TextBlock { Text = "发现新版本 " + update.DisplayVersion, TextWrapping = TextWrapping.Wrap };
            heading.SetResourceReference(TextBlock.FontSizeProperty, "UiTitleSize");
            body.Children.Add(heading);
            var description = new TextBlock { Text = "更新完成后，路舟会自动重新打开。", TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 16) };
            description.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            AutomationProperties.SetLiveSetting(description, AutomationLiveSetting.Polite);
            body.Children.Add(description);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var later = new Button { Content = "稍后", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
            var apply = new Button { Content = "立即更新", IsDefault = true, Style = (Style)Window.FindResource("Primary") };
            buttons.Children.Add(later);
            buttons.Children.Add(apply);
            body.Children.Add(buttons);
            dialog.Content = body;
            dialog.Closing += (sender, args) => { if (installingUpdate) args.Cancel = true; };
            apply.Click += async (sender, args) =>
            {
                installingUpdate = true;
                apply.IsEnabled = later.IsEnabled = false;
                description.Text = "正在下载并校验更新…";
                try
                {
                    var prepared = await updates.PrepareAsync(update);
                    await Task.Run(() => InstallerUpdates.StartInstall(prepared));
                    installingUpdate = false;
                    dialog.Close();
                    if (owner != Window) owner.Close();
                    Window.Close();
                }
                catch (Exception failure)
                {
                    installingUpdate = false;
                    description.Text = "更新失败。 " + failure.Message;
                    apply.IsEnabled = later.IsEnabled = true;
                }
            };
            dialog.ShowDialog();
        }

    }

    internal sealed class DeviceRow
    {
        public FirmwareDevice Device { get; private set; }
        public string Title { get { return Device.Name; } }
        public string Detail { get; private set; }

        public DeviceRow(FirmwareDevice device, bool istore)
        {
            Device = device;
            bool canWrite = device.StartupImages(device.IsX86 ? "uefi" : "", istore).Any() ||
                (device.IsX86 && device.StartupImages("bios", istore).Any());
            var architecture = Architecture(device);
            var identity = device.variants != null && device.variants.Length > 0 ? String.Join(" / ", device.variants) :
                String.IsNullOrEmpty(architecture) ? device.target : architecture;
            Detail = String.Join("  ·  ", new[] { identity, canWrite ? (device.IsX86 ? "U 盘" : "TF 卡") : "官方资料" }
                .Where(value => !String.IsNullOrEmpty(value)));
        }

        internal static string Platform(FirmwareDevice device)
        {
            return String.Join("  ·  ", new[] { device.target, Architecture(device) }.Where(value => !String.IsNullOrEmpty(value)));
        }

        private static string Architecture(FirmwareDevice device)
        {
            string abi = device.arch ?? device.abi ?? "";
            return (abi.StartsWith("aarch64", StringComparison.Ordinal) || abi == "arm64") ? "ARM64" :
                abi.StartsWith("arm", StringComparison.Ordinal) ? "ARM 32 位" : abi;
        }
    }

    internal sealed class ImageRow : INotifyPropertyChanged
    {
        public FirmwareImage Image { get; private set; }
        public string Title { get; private set; }
        public string FileName { get { return Image.name; } }
        public SavedFirmware Saved { get; private set; }
        public string Size { get { return Saved != null ? SavedFirmware.FormatSize(Saved.Bytes) + " · 已下载" :
            Image.size <= 0 ? "" : SavedFirmware.FormatSize(Image.size); } }
        public string FormatHelp { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;

        public ImageRow(FirmwareImage image, string release, bool compareFormats, bool x86, SavedFirmware saved)
        {
            Image = image;
            Saved = saved;
            Title = String.Join("  ·  ", new[] { image.version ?? release, image.filesystem == "squashfs" ? "SquashFS" : image.filesystem }
                .Where(value => !String.IsNullOrEmpty(value)));
            FormatHelp = "";
            if (!compareFormats) return;
            if (image.filesystem == "squashfs")
                FormatHelp = x86 ? "想保留恢复默认设置的方式时选。系统底层只读，设置和插件另存。" :
                    "首次安装优先选。系统底层只读，设置和插件另存，方便恢复默认。";
            if (image.filesystem == "ext4")
                FormatHelp = x86 ? "x86 常用选择。系统分区可读写，方便后续扩容。" :
                    "需要直接修改系统文件或自行扩容时选。系统分区可读写。";
        }

        public void SetSaved(SavedFirmware saved)
        {
            Saved = saved;
            if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Size"));
        }
    }
}
