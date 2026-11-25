using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

[assembly: AssemblyTitle("软路由固件安装器")]
[assembly: AssemblyDescription("OpenWrt / iStoreOS / ImmortalWrt 启动介质制作")]
[assembly: AssemblyVersion("0.5.7.0")]
[assembly: AssemblyFileVersion("0.5.7.0")]

namespace RouterFirmwareInstaller
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--write-media") return MediaWorker.Run(args[1]);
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
                MessageBox.Show(error.Message, "无法启动软路由固件安装器", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    internal sealed class InstallerWindow
    {
        private static readonly string[] CommonIstore = { "r4s", "x86_64", "rpi5", "r4s-1g", "r6s" };
        private readonly FirmwareCatalog catalog;
        private readonly FirmwareFiles files;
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

        public Window Window { get; private set; }

        public InstallerWindow(FirmwareCatalog catalog, FirmwareFiles files)
        {
            this.catalog = catalog;
            this.files = files;
            using (var layout = OpenResource("InstallerLayout")) Window = (Window)XamlReader.Load(layout);
            Window.Resources["UiTypeface"] = new FontFamily(new Uri("pack://application:,,,/"),
                "Microsoft YaHei, Microsoft YaHei UI, /RouterFirmwareInstaller;component/fonts/#Router Firmware Sans, Segoe UI");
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
        private FirmwareImage Image { get { var row = images.SelectedItem as ImageRow; return row == null ? null : row.Image; } }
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
                int darkMode = 0;
                DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int));
            };
            Get<Grid>("LayoutRoot").SizeChanged += (sender, args) =>
            {
                var grid = (ColumnDefinition)Window.FindName("CatalogColumn");
                grid.Width = new GridLength(args.NewSize.Width < 1040 ? 290 : 350);
            };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Busy)
                {
                    search.Focus(); search.SelectAll(); args.Handled = true;
                }
            };
            Window.Closing += (sender, args) =>
            {
                if (!Busy) return;
                args.Cancel = true;
                if (request != null) request.Cancel();
                SetStatus(request != null ? "正在取消镜像准备。" :
                    ejecting ? "正在请求 Windows 安全弹出。" : "请等待介质写入和校验结束。", muted);
            };
            foreach (var tab in sourceTabs) tab.Checked += (sender, args) => RefreshDevices(false);
            search.TextChanged += (sender, args) => RefreshDevices(true);
            search.PreviewKeyDown += SearchKeyDown;
            Get<Button>("ClearSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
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

        private void RefreshImages()
        {
            var device = Device;
            var available = device == null ? new FirmwareImage[0] : device.StartupImages(Boot, Source == catalog.istore).ToArray();
            bool compareFormats = available.Any(image => image.filesystem == "squashfs") &&
                available.Any(image => image.filesystem == "ext4");
            var candidates = available.Select(image => new ImageRow(image, Source.version, compareFormats, device.IsX86)).ToArray();
            updating = true;
            try
            {
                images.ItemsSource = candidates;
                if (candidates.Length == 1) images.SelectedIndex = 0;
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
            ResetFirstBoot();
            ResetPreparation();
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
            writeComplete = false;
            ejected = false;
            completedDisk = null;
            Show("EjectStatus", false);
        }

        private void UpdateActions()
        {
            bool idle = !Busy;
            bool hasImage = Image != null;
            bool validated = readyImage != null;
            bool selectedMedia = media.SelectedItem is MediaDisk;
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
            download.Content = request != null ? "正在准备…" : validated ? "重新校验" : "下载并校验";
            download.Style = (Style)Window.FindResource(validated ? typeof(Button) : (object)"Primary");
            import.Content = validated ? "更换本地镜像" : "选择本地文件";
            write.Content = writing ? "制作中…" : "开始写入";
            Label("WriteHint").Text = !validated ? "镜像通过 SHA-256 后可写入。" : !presetValid ? "请修正首次启动设置。" :
                detectingMedia ? "正在检测 U 盘和 TF 卡…" : mediaProblem ??
                (media.HasItems ? "请选择目标 U 盘或 TF 卡，并核对名称和容量。" : "未发现可写的 U 盘或 TF 卡。插入后点刷新。");
            Label("TargetStage").Foreground = Device == null ? accent : ink;
            Label("ImageStage").Foreground = Device == null ? muted : validated ? ink : accent;
            Label("MediaStage").Foreground = writeComplete ? success : validated ? accent : muted;
            SetDropHighlight(false);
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
            dropZone.BorderBrush = active ? accent : validated ? success : (Brush)Window.FindResource("ControlStroke");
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
            ResetPreparation();
            request = new CancellationTokenSource();
            var current = request;
            Show("PrepareProgressRow", true);
            SetStatus(path == null ? "正在从官方目录下载并校验镜像…" : "正在校验本地镜像…", muted);
            UpdateActions();
            try
            {
                readyImage = await files.PrepareAsync(Source, Device, Image, path,
                    new Progress<int>(value => { if (request == current) SetProgress(value, true); }), current.Token);
                SetProgress(100, true);
                SetStatus("SHA-256 校验通过。核对硬件后即可制作启动介质。", success);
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
            string broadband = settings != null && settings.HasPppoe ? "将光猫接到 WAN 口，路由器启动后会尝试拨号。" : null;
            Label("CompleteAddress").Text = String.Join("\n", new[] { address.Length > 0 ? "启动后访问 " + address : null, broadband }
                .Where(line => line != null));
            Show("CompleteAddress", address.Length > 0 || broadband != null);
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
            try { Process.Start(new ProcessStartInfo(Device.Guide(Boot, Source)) { UseShellExecute = true }); }
            catch (Win32Exception failure) { SetStatus(failure.Message, error); }
        }

        private Window Dialog(string title, double width)
        {
            var dialog = new Window { Title = title, Owner = Window, Width = width, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                Background = (Brush)Window.FindResource("Panel"), Foreground = ink, FontFamily = Window.FontFamily, FontSize = Window.FontSize,
                Language = Window.Language, UseLayoutRounding = true, SnapsToDevicePixels = true };
            TextOptions.SetTextFormattingMode(dialog, TextOptions.GetTextFormattingMode(Window));
            TextOptions.SetTextRenderingMode(dialog, TextOptions.GetTextRenderingMode(Window));
            TextOptions.SetTextHintingMode(dialog, TextOptions.GetTextHintingMode(Window));
            return dialog;
        }

        private void ShowAbout()
        {
            var dialog = Dialog("关于软路由固件安装器", 440);
            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "软路由固件安装器  " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3) +
                    "\n\nOpenWrt / iStoreOS / ImmortalWrt\n使用 Windows 原生接口写入启动镜像并校验。" });
            using (var reader = new StreamReader(OpenResource("UiFontLicense")))
                content.Children.Add(new Expander { Header = "字体许可", Margin = new Thickness(0, 12, 0, 0),
                    Content = new TextBox { Text = reader.ReadToEnd(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Height = 200, FontSize = 14 } });
            dialog.Content = content;
            dialog.ShowDialog();
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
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

    internal sealed class ImageRow
    {
        public FirmwareImage Image { get; private set; }
        public string Title { get; private set; }
        public string FileName { get { return Image.name; } }
        public string Size { get { return Image.size <= 0 ? "" : (Image.size / 1048576d).ToString("0.0") + " MiB"; } }
        public string FormatHelp { get; private set; }

        public ImageRow(FirmwareImage image, string release, bool compareFormats, bool x86)
        {
            Image = image;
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
    }
}
