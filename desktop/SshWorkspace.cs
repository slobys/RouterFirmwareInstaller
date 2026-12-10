using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class SshWorkspace
    {
        private static readonly string[] Tabs = { "TerminalTab", "FilesTab", "FavoritesTab" };
        private readonly Window owner;
        private readonly InstallerLayout layout;
        private readonly Grid root;
        private readonly SshWorkspaceStore store;
        private readonly string settingsDirectory;
        private readonly List<SshDeviceView> devices;
        private readonly ListBox list;
        private readonly ContentControl pane;
        private readonly SshFavoritesPane favorites;
        private readonly Border systemMetrics;
        private readonly SshSystemMonitor systemMonitor;
        private SshDeviceView Selected { get { return list.SelectedItem as SshDeviceView; } }
        public FrameworkElement View { get { return root; } }
        public bool HasFileOperations { get { return devices.Any(device => device.Files != null && device.Files.Busy); } }

        public SshWorkspace(Window owner, InstallerLayout layout, string settingsDirectory, SshWorkspaceStore store)
        {
            this.owner = owner;
            this.layout = layout;
            this.settingsDirectory = settingsDirectory;
            this.store = store;
            devices = store.Data.Devices.Select(profile => new SshDeviceView(profile)).ToList();
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("SshWorkspaceLayout"))
                root = (Grid)XamlReader.Load(resource);
            list = Get<ListBox>("Devices");
            pane = Get<ContentControl>("Pane");
            favorites = new SshFavoritesPane(owner, store.Data.Folders, Save, FillFavorite,
                () => ImportBackup(false), () => PortableConfiguration.ExportToFile(owner, store, null));
            systemMetrics = Get<Border>("SystemMetrics");
            systemMonitor = new SshSystemMonitor(systemMetrics);
            root.IsVisibleChanged += (sender, args) => UpdateSystemTarget();
            list.SelectionChanged += (sender, args) =>
            {
                layout.SshDeviceId = Selected == null ? null : Selected.Profile.Id;
                RefreshPane(false);
            };
            list.AddHandler(Button.ClickEvent, new RoutedEventHandler(DeviceButtonClick));
            list.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var source = args.OriginalSource as DependencyObject;
                var row = source == null ? null : ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
                if (row != null && !row.IsSelected) list.SelectedItem = row.Content;
            };
            list.ContextMenu = SshContextMenu.Create(owner);
            list.ContextMenuOpening += (sender, args) => BuildContextMenu();
            list.MouseDoubleClick += (sender, args) =>
            {
                if (args.ChangedButton != MouseButton.Left) return;
                var source = args.OriginalSource as DependencyObject;
                var card = source == null ? null : ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
                for (var element = source; element != null && element != card;
                    element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
                    if (element is ButtonBase || element is ScrollBar) return;
                args.Handled = true;
                if (card == null) Add(null);
                else Edit(card.Content as SshDeviceView);
            };
            if (Tabs.Contains(layout.SshTab)) Get<RadioButton>(layout.SshTab).IsChecked = true;
            foreach (string name in Tabs)
                Get<RadioButton>(name).Checked += (sender, args) =>
                {
                    layout.SshTab = name;
                    RefreshPane(false);
                };
            Get<Button>("AddDevice").Click += (sender, args) => Add(null);
            Get<Button>("EditDevice").Click += (sender, args) => Edit();
            Get<Button>("DeleteDevice").Click += (sender, args) => Remove();
            Get<Button>("Plugins").Click += (sender, args) =>
            {
                var device = Selected;
                var remote = device == null || device.Terminal == null ? null : device.Terminal.Files();
                if (remote == null) return;
                OfflinePluginDialog.Show(owner, new OfflinePluginInstaller[]
                {
                    new NaiLinkInstaller(remote, settingsDirectory),
                    new LuciPluginInstaller(remote, settingsDirectory, "passwall2", "PassWall2", "26.12.1-r1", "Xray、中文界面和依赖"),
                    new LuciPluginInstaller(remote, settingsDirectory, "passwall", "PassWall", "26.12.1-r1", "Xray、中文界面和依赖"),
                    new LuciPluginInstaller(remote, settingsDirectory, "openclash", "OpenClash", "0.48.002", "Mihomo 核心和依赖"),
                    new LuciPluginInstaller(remote, settingsDirectory, "ssr-plus", "ShadowSocksR Plus+", "198-r6", "Xray、中文界面和依赖")
                }, device.Name, device.Address);
            };
            RefreshDevices(devices.FirstOrDefault(device => device.Profile.Id == layout.SshDeviceId));
            BuildContextMenu();
            StoreStatus(store.LoadError);
        }

        public bool Open(string address, string writtenName = null, SecureString writtenPassword = null)
        {
            bool accepted = true;
            if (writtenPassword != null) accepted = Add(address, writtenName, writtenPassword);
            else if (!String.IsNullOrEmpty(address))
            {
                var match = FindDevice(address, 22, "root");
                if (match == null) accepted = Add(address);
                else
                {
                    list.SelectedItem = match;
                    list.ScrollIntoView(match);
                }
                Get<RadioButton>("TerminalTab").IsChecked = true;
            }
            RefreshPane(true);
            return accepted;
        }

        private SshDeviceView FindDevice(string host, int port, string user)
        {
            return devices.FirstOrDefault(item => item.Profile.Host == host && item.Profile.Port == port && item.Profile.User == user);
        }

        public bool SyncWrittenRouter(string address, string name, SecureString password)
        {
            var target = SshTarget.Parse(address, "22", "root", null);
            var row = FindDevice(target.Host, target.Port, target.User);
            var profile = row == null ? new SshProfile { Id = Guid.NewGuid().ToString("N"), Host = target.Host,
                Name = name, Port = 22, User = "root", Remember = true } : row.Profile;
            if (password != null)
            {
                profile.SavePassword(password);
                profile.Remember = true;
            }
            if (row == null)
            {
                row = new SshDeviceView(profile);
                store.Data.Devices.Add(profile);
                devices.Add(row);
                RefreshDevices(Selected);
            }
            if (password != null) row.UsePassword(password.Copy());
            return SaveChanges();
        }

        public void Close()
        {
            systemMonitor.SetTarget(null);
            foreach (var device in devices) device.Close();
        }

        public void RefreshAppearance()
        {
            foreach (var device in devices)
                if (device.Terminal != null) device.Terminal.RefreshAppearance();
        }

        public bool ImportBackup(bool settings)
        {
            string path = PortableConfiguration.ChooseImport(owner, settings);
            if (path == null) return false;
            string label = settings ? "配置" : "收藏";
            try
            {
                if (store.LoadError != null) throw new IOException(store.LoadError);
                var current = store.Data;
                var merged = PortableConfiguration.Read(path, settings).MergeInto(current);
                int addedDevices = merged.Devices.Count - current.Devices.Count;
                int addedFolders = merged.Folders.Count - current.Folders.Count;
                int addedCommands = merged.Folders.Sum(folder => folder.Commands.Count) - current.Folders.Sum(folder => folder.Commands.Count);
                string counts = (settings ? addedDevices + " 台 SSH 设备，" : "") + addedFolders + " 个文件夹，" + addedCommands + " 条命令";
                if (!settings && addedFolders == 0 && addedCommands == 0)
                {
                    InstallerDialog.Inform(owner, "没有新收藏", "所选文件没有可新增的文件夹或命令。");
                    return false;
                }
                string description = settings ? "将应用备份中的界面设置，并合并 SSH 设备和命令收藏。"
                    : "将合并同名文件夹并跳过内容与名称均相同的命令。";
                if (!InstallerDialog.Confirm(owner, "导入" + label, description, "导入", "将新增 " + counts + "。")) return false;

                store.SaveCandidate(merged);
                StoreStatus(null);
                if (addedDevices != 0)
                {
                    devices.AddRange(merged.Devices.Skip(current.Devices.Count).Select(profile => new SshDeviceView(profile)));
                    RefreshDevices(Selected);
                }
                favorites.ReplaceFolders(merged.Folders);
                if (!settings) InstallerDialog.Inform(owner, "收藏已导入", "已新增 " + counts + "。");
                return true;
            }
            catch (Exception error)
            {
                if (!PortableConfiguration.IsTransferError(error)) throw;
                InstallerDialog.Inform(owner, "导入失败", error.Message);
                return false;
            }
        }

        public Task StopFileOperationsAsync()
        {
            return Task.WhenAll(devices.Where(device => device.Files != null).Select(device => device.Files.StopAsync()));
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }

        private bool Add(string address, string writtenName = null, SecureString writtenPassword = null)
        {
            SecureString secret;
            var profile = SshDialogs.Device(owner, null, address, false, out secret, writtenName, writtenPassword);
            if (profile == null) return false;
            var row = writtenPassword == null ? null : FindDevice(profile.Host, profile.Port, profile.User);
            if (row != null)
            {
                row.Profile.Remember = profile.Remember;
                if (!profile.Remember) row.Profile.PasswordCipher = null;
                profile = row.Profile;
            }
            if (writtenPassword != null && secret != null && profile.Remember)
            {
                try { profile.SavePassword(secret); }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    InstallerDialog.Inform(owner, "未能保存密码", "Windows 无法加密保存密码。仍可使用本次输入连接。");
                }
            }
            if (row == null)
            {
                row = new SshDeviceView(profile);
                store.Data.Devices.Add(profile);
                devices.Add(row);
            }
            row.UsePassword(secret);
            Save();
            Get<RadioButton>("TerminalTab").IsChecked = true;
            RefreshDevices(row);
            RefreshPane(true);
            return true;
        }

        private void Edit()
        {
            Edit(Selected);
        }

        private void Edit(SshDeviceView row)
        {
            if (row == null || !devices.Contains(row)) return;
            var existing = row.Profile;
            SecureString secret;
            var update = SshDialogs.Device(owner, existing, null, row.Terminal != null && row.Terminal.IsRunning, out secret);
            if (update == null) return;
            if (secret != null || existing.Host != update.Host || existing.Port != update.Port || existing.User != update.User ||
                existing.Identity != update.Identity) row.UsePassword(secret);
            existing.Name = update.Name;
            existing.Host = update.Host;
            existing.Port = update.Port;
            existing.User = update.User;
            existing.Identity = update.Identity;
            existing.Remember = update.Remember;
            existing.PasswordCipher = update.PasswordCipher;
            if (row.Terminal != null) row.Terminal.ClearNotice();
            row.Changed();
            Save();
        }

        private async void DeviceButtonClick(object sender, RoutedEventArgs args)
        {
            var button = args.OriginalSource as Button;
            if (button == null || (button.Name != "CopyDevice" && button.Name != "ConnectDevice")) return;
            var device = button.DataContext as SshDeviceView;
            if (device == null) return;
            args.Handled = true;
            if (button.Name == "CopyDevice")
            {
                if (!CopyAddress(device)) return;
                device.SetAddressCopied(true);
                await Task.Delay(1100);
                device.SetAddressCopied(false);
            }
            else await ToggleConnectionAsync(device);
        }

        private bool CopyAddress(SshDeviceView device)
        {
            try { Clipboard.SetText(device.Address); StoreStatus(null); return true; }
            catch (ExternalException) { StoreStatus("剪贴板正被占用，请重试。"); return false; }
        }

        private async Task ToggleConnectionAsync(SshDeviceView device)
        {
            if (!device.CanToggle) return;
            if (device.Terminal != null && device.Terminal.IsRunning)
            {
                device.Terminal.Disconnect();
                return;
            }
            list.SelectedItem = device;
            Get<RadioButton>("TerminalTab").IsChecked = true;
            RefreshPane(true);
            await device.Terminal.ConnectAsync();
        }

        private void BuildContextMenu()
        {
            var menu = list.ContextMenu;
            menu.Items.Clear();
            var row = Selected;
            if (row != null)
            {
                SshContextMenu.Add(menu, row.ActionLabel, row.CanToggle, async (sender, args) => await ToggleConnectionAsync(row));
                SshContextMenu.Add(menu, "编辑设备…", true, (sender, args) => Edit());
                SshContextMenu.Add(menu, "复制 IP", true, (sender, args) => CopyAddress(row));
                SshContextMenu.Add(menu, "移除设备…", true, (sender, args) => Remove());
                menu.Items.Add(new Separator());
            }
            SshContextMenu.Add(menu, "添加设备…", true, (sender, args) => Add(null));
        }

        private void Remove()
        {
            var row = Selected;
            if (row == null || !InstallerDialog.Confirm(owner, "移除 SSH 设备", "将从本客户端移除设备和已保存的登录密码。",
                "移除设备", row.Name + "\n" + row.Address)) return;
            row.Close();
            store.Data.Devices.Remove(row.Profile);
            devices.Remove(row);
            Save();
            RefreshDevices(null);
        }

        private void FillFavorite(string command)
        {
            var row = Selected;
            if (row == null)
            {
                InstallerDialog.Inform(owner, "请选择 SSH 设备", "在设备列表中选择一个设备，再把收藏的命令填入终端。");
                return;
            }
            Get<RadioButton>("TerminalTab").IsChecked = true;
            RefreshPane(false);
            row.Terminal.FillCommand(command);
        }

        private void RefreshDevices(SshDeviceView selection)
        {
            list.ItemsSource = null;
            list.ItemsSource = devices;
            list.SelectedItem = selection ?? devices.FirstOrDefault();
            if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
            Get<TextBlock>("NoDevices").Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshPane(false);
        }

        private void RefreshPane(bool focus)
        {
            var device = Selected;
            systemMetrics.DataContext = device;
            systemMetrics.Visibility = device == null ? Visibility.Collapsed : Visibility.Visible;
            UpdateSystemTarget();
            Get<Button>("EditDevice").IsEnabled = Get<Button>("DeleteDevice").IsEnabled = device != null;
            bool showFavorites = Get<RadioButton>("FavoritesTab").IsChecked == true;
            FrameworkElement view = null;
            if (showFavorites) view = favorites.View;
            else if (device != null)
            {
                EnsureDevice(device);
                bool showFiles = Get<RadioButton>("FilesTab").IsChecked == true;
                view = showFiles ? device.Files.View : device.Terminal.View;
            }
            if (pane.Content != view) pane.Content = view;
            if (focus && device != null && device.Terminal != null && view == device.Terminal.View) device.Terminal.Open();
            Get<FrameworkElement>("Empty").Visibility = view == null ? Visibility.Visible : Visibility.Collapsed;
        }

        private void EnsureDevice(SshDeviceView device)
        {
            device.Ensure(owner, Save, favorites, () => Edit(device), settingsDirectory, layout, UpdateSystemTarget);
        }

        private void UpdateSystemTarget()
        {
            var device = Selected;
            Get<Button>("Plugins").IsEnabled = device != null && device.Connected;
            systemMonitor.SetTarget(root.IsVisible && device != null && device.Connected ? device.Terminal : null);
        }

        private void Save()
        {
            SaveChanges();
        }

        private bool SaveChanges()
        {
            try { store.Save(); StoreStatus(null); return true; }
            catch (IOException error) { StoreStatus("未能保存 SSH 配置。 " + error.Message); }
            catch (UnauthorizedAccessException) { StoreStatus("当前 Windows 账户无法写入 SSH 配置。"); }
            catch (InvalidOperationException error) { StoreStatus("未能保存 SSH 配置。 " + error.Message); }
            return false;
        }

        private void StoreStatus(string message)
        {
            var label = Get<TextBlock>("StoreStatus");
            label.Text = message ?? "";
            label.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private sealed class SshDeviceView : INotifyPropertyChanged
        {
            private SecureString suppliedPassword;
            public readonly SshProfile Profile;
            public string Name { get { return Profile.Name; } }
            public string Address { get { return Profile.Host; } }
            public bool AddressCopied { get; private set; }
            public string State { get { return Terminal == null ? "未连接" : Terminal.ConnectionState; } }
            public bool Connected { get { return Terminal != null && Terminal.Connected; } }
            public string ActionLabel { get { return Terminal != null && Terminal.IsRunning ? "断开" : "连接"; } }
            public bool CanToggle { get { return Terminal == null || Terminal.CanToggle; } }
            public SshPanel Terminal { get; private set; }
            public SshFilesPane Files { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;

            public SshDeviceView(SshProfile profile) { Profile = profile; }

            public void SetAddressCopied(bool copied)
            {
                if (AddressCopied == copied) return;
                AddressCopied = copied;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("AddressCopied"));
            }

            public void Ensure(Window owner, Action save, SshFavoritesPane favorites, Action edit, string settingsDirectory,
                InstallerLayout layout, Action updateSystemTarget)
            {
                if (Terminal != null) return;
                Terminal = new SshPanel(owner, Profile, save, () =>
                {
                    Changed();
                    updateSystemTarget();
                }, favorites, edit, settingsDirectory, layout);
                Terminal.UsePassword(suppliedPassword);
                suppliedPassword = null;
                Files = new SshFilesPane(owner, Terminal.Files, layout);
            }

            public void UsePassword(SecureString secret)
            {
                if (Terminal != null) Terminal.UsePassword(secret);
                else
                {
                    if (suppliedPassword != null) suppliedPassword.Dispose();
                    suppliedPassword = secret;
                }
            }

            public void Changed()
            {
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(String.Empty));
                if (Files != null) Files.SetConnected(Connected);
            }

            public void Close()
            {
                UsePassword(null);
                if (Files != null) Files.Stop();
                if (Terminal != null) Terminal.Close();
            }
        }
    }
}
