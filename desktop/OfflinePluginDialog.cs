using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace RouterFirmwareInstaller
{
    internal static class OfflinePluginDialog
    {
        public static void Show(Window owner, OfflinePluginInstaller[] plugins, string device, string host)
        {
            var dialog = InstallerDialog.Create(owner, "插件中心", 540);
            var body = new StackPanel { Margin = new Thickness(22, 19, 22, 19) };
            dialog.Content = body;
            var title = new TextBlock { Text = "插件管理", FontWeight = FontWeights.SemiBold };
            title.SetResourceReference(TextBlock.FontSizeProperty, "UiTitleSize");
            body.Children.Add(title);
            var destination = new TextBlock { Text = device + " · " + host, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
            destination.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            body.Children.Add(destination);
            var selector = new ComboBox { ItemsSource = plugins, DisplayMemberPath = "Name", SelectedIndex = 0,
                Margin = new Thickness(0, 0, 0, 8) };
            System.Windows.Automation.AutomationProperties.SetName(selector, "插件");
            body.Children.Add(selector);
            var description = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
            };
            body.Children.Add(description);
            body.Children.Add(new TextBlock { Text = "本机 HTTP 代理端口（留空使用系统设置）", Margin = new Thickness(0, 0, 0, 4) });
            var proxy = new TextBox { MaxLength = 5, Width = 160, HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "例如 7890。端口只用于电脑下载。" };
            proxy.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            System.Windows.Automation.AutomationProperties.SetName(proxy, "本机 HTTP 代理端口");
            body.Children.Add(proxy);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 4) };
            var statusScroll = new ScrollViewer { Content = status, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            body.Children.Add(statusScroll);
            var indicator = new ProgressBar { Height = 4, IsIndeterminate = true, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 3) };
            body.Children.Add(indicator);
            var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            body.Children.Add(buttons);
            var detect = new Button { Content = "重新检测" };
            var close = new Button { Content = "关闭", Margin = new Thickness(7, 0, 0, 0) };
            var open = new Button { Content = "打开 LuCI", Margin = new Thickness(7, 0, 0, 0), Visibility = Visibility.Collapsed };
            var remove = new Button { Content = "卸载", Margin = new Thickness(7, 0, 0, 0), Visibility = Visibility.Collapsed };
            var install = new Button { Content = "开始安装", Margin = new Thickness(7, 0, 0, 0), IsEnabled = false };
            install.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            remove.SetResourceReference(FrameworkElement.StyleProperty, "Destructive");
            buttons.Children.Add(detect);
            buttons.Children.Add(open);
            buttons.Children.Add(remove);
            buttons.Children.Add(close);
            buttons.Children.Add(install);

            OfflinePluginInstaller.Target target = null;
            CancellationTokenSource operation = null;
            bool committing = false;
            Action<string, string> statusText = (text, tone) =>
            {
                status.Text = text;
                status.SetResourceReference(TextBlock.ForegroundProperty, tone);
            };
            Func<Func<CancellationToken, Task>, Task> run = async task =>
            {
                if (operation != null) return;
                using (var active = new CancellationTokenSource())
                {
                    operation = active;
                    detect.IsEnabled = install.IsEnabled = remove.IsEnabled = open.IsEnabled = proxy.IsEnabled = selector.IsEnabled = false;
                    close.Content = "取消";
                    indicator.Visibility = Visibility.Visible;
                    try { await task(active.Token); }
                    catch (OperationCanceledException) { statusText("已取消准备。", "Muted"); }
                    catch (IOException error) { statusText(error.Message, "Error"); }
                    catch (HttpRequestException error) { statusText("电脑下载失败。 " + error.Message, "Error"); }
                    catch (UnauthorizedAccessException error) { statusText("无法使用本机下载缓存。 " + error.Message, "Error"); }
                    catch (InvalidOperationException error) { statusText(error.Message, "Error"); }
                    finally
                    {
                        operation = null;
                        committing = false;
                        indicator.Visibility = Visibility.Collapsed;
                        close.Content = "关闭";
                        close.IsEnabled = detect.IsEnabled = open.IsEnabled = proxy.IsEnabled = selector.IsEnabled = true;
                        bool installed = target != null && !String.IsNullOrEmpty(target.Installed);
                        open.Visibility = remove.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
                        remove.IsEnabled = installed;
                        install.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
                        install.IsEnabled = target != null && target.SupportsInstall && !installed;
                    }
                }
            };
            Func<CancellationToken, Task> probe = async token =>
            {
                var installer = (OfflinePluginInstaller)selector.SelectedItem;
                description.Text = "电脑下载 " + installer.Name + " " + installer.PackageVersion + "、" + installer.DownloadDescription +
                    "，校验后通过 SSH 安装。" + installer.InstallNote;
                target = null;
                open.Visibility = Visibility.Collapsed;
                statusText("正在检测软路由固件和内核…", "Muted");
                target = await installer.ProbeAsync(token);
                bool alreadyInstalled = !String.IsNullOrEmpty(target.Installed);
                if (alreadyInstalled) open.Visibility = Visibility.Visible;
                statusText(target.Description + "\n" + (alreadyInstalled ? "已安装 " + installer.Name + " " + target.Installed :
                    target.SupportsInstall ? "符合已收录的离线安装组合。" :
                    String.IsNullOrEmpty(target.Problem) ? installer.UnsupportedDescription : target.Problem),
                    target.SupportsInstall || alreadyInstalled ? "Muted" : "Error");
            };
            detect.Click += async (sender, args) => await run(probe);
            selector.SelectionChanged += async (sender, args) => await run(probe);
            dialog.Loaded += async (sender, args) => await run(probe);
            install.Click += async (sender, args) =>
            {
                int? port = null;
                int value;
                if (proxy.Text.Length != 0)
                {
                    if (!Int32.TryParse(proxy.Text, out value) || value < 1 || value > 65535)
                    {
                        statusText("请填写 1 到 65535 之间的端口。", "Error");
                        return;
                    }
                    port = value;
                }
                await run(async token =>
                {
                    var installer = (OfflinePluginInstaller)selector.SelectedItem;
                    var current = target;
                    await installer.InstallAsync(current, port,
                        new Progress<string>(text => statusText(text, "Muted")), () =>
                    {
                        committing = true;
                        close.IsEnabled = false;
                        statusText("预检通过，正在写入路由器…", "Muted");
                    }, token);
                    current.Installed = installer.PackageVersion;
                    open.Visibility = Visibility.Visible;
                    statusText(installer.Name + " 已安装。请打开 LuCI，进入「服务 → " + installer.LuciName + "」配置。", "Success");
                });
            };
            remove.Click += async (sender, args) =>
            {
                var installer = (OfflinePluginInstaller)selector.SelectedItem;
                if (!InstallerDialog.Confirm(dialog, "卸载 " + installer.Name,
                    "将停止该插件的服务并移除它的软件包。现有配置会备份到设备，供日后取回。",
                    "卸载插件", device + " · " + host)) return;
                await run(async token =>
                {
                    var current = target;
                    string backup = await installer.RemoveAsync(current,
                        new Progress<string>(text => statusText(text, "Muted")), () =>
                    {
                        committing = true;
                        close.IsEnabled = false;
                        statusText("预检通过，正在备份配置并卸载…", "Muted");
                    }, token);
                    current.Installed = "";
                    statusText(installer.Name + " 已卸载。" + (backup == null ? "" : "\n配置备份位于 " + backup), "Success");
                });
            };
            open.Click += (sender, args) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(new UriBuilder("http", host, 80, "cgi-bin/luci/").Uri.AbsoluteUri)
                        { UseShellExecute = true });
                }
                catch (Win32Exception error) { statusText("打开浏览器失败。 " + error.Message, "Error"); }
            };
            close.Click += (sender, args) => { if (operation == null) dialog.Close(); else if (!committing) operation.Cancel(); };
            dialog.Closing += (sender, args) =>
            {
                if (operation == null) return;
                args.Cancel = true;
                if (!committing) operation.Cancel();
            };
            dialog.ShowDialog();
        }
    }
}
