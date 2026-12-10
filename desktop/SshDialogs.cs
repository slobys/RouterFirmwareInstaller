using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal static class SshDialogs
    {
        public static SshProfile Device(Window owner, SshProfile original, string address, bool active, out SecureString nextPassword,
            string writtenName = null, SecureString writtenPassword = null)
        {
            var dialog = Create(owner, original == null ? "添加 SSH 设备" : "编辑 SSH 设备", 460);
            var body = (StackPanel)dialog.Content;
            var name = Text("设备名称", original == null ? writtenName ?? (address == null ? "" : "软路由") : original.Name, body, 64);
            var host = Text("主机或 IP 地址", original == null ? address ?? "" : original.Host, body, 253);
            var user = Text("SSH 用户名", original == null ? (address == null && writtenPassword == null ? "" : "root") : original.User, body, 64);
            var port = Text("端口", original == null ? "22" : original.Port.ToString(), body, 5);
            body.Children.Add(new TextBlock { Text = "登录密码", Margin = new Thickness(0, 5, 0, 4) });
            var password = new PasswordBox { IsEnabled = !active, MaxLength = 1024, MinHeight = 34 };
            if (writtenPassword != null) password.Password = SshSecret.Read(writtenPassword);
            password.SetResourceReference(FrameworkElement.StyleProperty, "SshInput");
            System.Windows.Automation.AutomationProperties.SetName(password, "登录密码");
            body.Children.Add(password);
            var passwordHint = new TextBlock { Text = writtenPassword != null ? "已带入刷写时设置的后台密码，请填写路由器的实际管理地址。" :
                original != null && !String.IsNullOrEmpty(original.PasswordCipher) ?
                "已记住密码。留空可继续使用。" : "可现在输入，也可以连接时再输入。",
                Margin = new Thickness(0, 5, 0, 2), TextWrapping = TextWrapping.Wrap };
            passwordHint.SetResourceReference(TextBlock.FontSizeProperty, "UiCaptionSize");
            body.Children.Add(passwordHint);
            var remember = new CheckBox { Content = "记住登录密码", IsChecked = original == null || original.Remember,
                Margin = new Thickness(0, 8, 0, 4) };
            body.Children.Add(remember);
            var rememberHint = new TextBlock { Text = writtenPassword != null ? "保存设备时，密码会用当前 Windows 账户加密保存。" :
                "登录成功后，密码会用当前 Windows 账户加密保存。", TextWrapping = TextWrapping.Wrap };
            rememberHint.SetResourceReference(TextBlock.FontSizeProperty, "UiCaptionSize");
            body.Children.Add(rememberHint);
            var identity = original == null ? null : original.Identity;
            var chooseKey = new Button { Content = identity == null ? "选择 OpenSSH 私钥…" : "移除私钥", Margin = new Thickness(0, 4, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = !active };
            var fileName = new TextBlock { Text = identity == null ? "" : System.IO.Path.GetFileName(identity), TextWrapping = TextWrapping.Wrap };
            fileName.SetResourceReference(TextBlock.FontSizeProperty, "UiCaptionSize");
            var keyOptions = new StackPanel();
            keyOptions.Children.Add(chooseKey);
            keyOptions.Children.Add(fileName);
            body.Children.Add(new Expander { Header = "私钥登录（备选）", IsExpanded = false, IsEnabled = !active,
                Margin = new Thickness(0, 9, 0, 0), Content = keyOptions });
            chooseKey.Click += (sender, args) =>
            {
                if (identity != null) identity = null;
                else
                {
                    var picker = new OpenFileDialog { Title = "选择 OpenSSH 私钥", CheckFileExists = true };
                    if (picker.ShowDialog(dialog) == true) identity = picker.FileName;
                }
                chooseKey.Content = identity == null ? "选择 OpenSSH 私钥…" : "移除私钥";
                chooseKey.ToolTip = identity;
                fileName.Text = identity == null ? "" : System.IO.Path.GetFileName(identity);
            };
            host.IsEnabled = user.IsEnabled = port.IsEnabled = !active;
            SshProfile result = null;
            Finish(dialog, () =>
            {
                string label = name.Text.Trim();
                if (label.Length == 0) throw new FormatException("请输入设备名称。");
                var target = SshTarget.Parse(host.Text, port.Text, user.Text, identity);
                bool keep = original != null && original.Host == target.Host && original.Port == target.Port && original.User == target.User &&
                    original.Identity == identity && remember.IsChecked == true;
                result = new SshProfile
                {
                    Id = original == null ? Guid.NewGuid().ToString("N") : original.Id,
                    Name = label, Host = target.Host, Port = target.Port, User = target.User, Identity = identity,
                    Remember = remember.IsChecked == true, PasswordCipher = keep ? original.PasswordCipher : null
                };
            });
            if (writtenPassword != null && String.IsNullOrEmpty(address)) host.Focus();
            else name.Focus();
            nextPassword = null;
            try
            {
                if (dialog.ShowDialog() != true) return null;
                var secret = password.SecurePassword;
                if (secret.Length == 0) secret.Dispose();
                else nextPassword = secret;
                return result;
            }
            finally { password.Clear(); }
        }

        public static string FolderName(Window owner, string existing)
        {
            var dialog = Create(owner, existing == null ? "新建命令文件夹" : "重命名命令文件夹", 420);
            var name = Text("文件夹名称", existing ?? "", (StackPanel)dialog.Content, 64);
            Finish(dialog, () => { if (String.IsNullOrWhiteSpace(name.Text)) throw new FormatException("请输入文件夹名称。"); });
            name.Focus();
            return dialog.ShowDialog() == true ? name.Text.Trim() : null;
        }

        public static string RemoteName(Window owner, string title, string existing)
        {
            var dialog = Create(owner, title, 420);
            var name = Text("名称", existing ?? "", (StackPanel)dialog.Content, 255);
            Finish(dialog, () =>
            {
                string value = name.Text;
                if (String.IsNullOrWhiteSpace(value) || value == "." || value == ".." || value.IndexOf('/') >= 0)
                    throw new FormatException("请填写一个项目名称，路径分隔符 / 不能用于名称。");
                foreach (char character in value)
                    if (Char.IsControl(character)) throw new FormatException("名称不能包含换行或其他控制字符。");
            });
            name.SelectAll();
            name.Focus();
            return dialog.ShowDialog() == true ? name.Text : null;
        }

        public static SshFavorite Favorite(Window owner, SshFavorite existing, IList<SshCommandFolder> folders,
            ref SshCommandFolder folder)
        {
            var dialog = Create(owner, "保存命令", 540);
            var body = (StackPanel)dialog.Content;
            var name = Text("名称", existing == null ? "" : existing.Name, body, 64);
            ComboBox folderChoice = null;
            if (folders != null)
            {
                body.Children.Add(new TextBlock { Text = "保存到文件夹", Margin = new Thickness(0, 5, 0, 4) });
                folderChoice = new ComboBox { ItemsSource = folders, DisplayMemberPath = "Name", SelectedItem = folder,
                    MinHeight = 32, Margin = new Thickness(0, 0, 0, 6) };
                System.Windows.Automation.AutomationProperties.SetName(folderChoice, "保存到文件夹");
                body.Children.Add(folderChoice);
            }
            var source = Text("命令", existing == null ? "" : existing.Text, body, 65536);
            source.Height = 190;
            source.AcceptsReturn = source.AcceptsTab = true;
            source.TextWrapping = TextWrapping.Wrap;
            source.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            source.FontFamily = (FontFamily)owner.FindResource("CodeTypeface");
            SshFavorite item = null;
            Finish(dialog, () =>
            {
                if (String.IsNullOrWhiteSpace(name.Text) || String.IsNullOrWhiteSpace(source.Text))
                    throw new FormatException("请填写命令名称和内容。");
                item = new SshFavorite { Name = name.Text.Trim(), Text = SshScript.Normalize(source.Text) };
            });
            name.Focus();
            if (dialog.ShowDialog() != true) return null;
            if (folderChoice != null) folder = (SshCommandFolder)folderChoice.SelectedItem;
            return item;
        }

        private static Window Create(Window owner, string caption, int width)
        {
            var window = InstallerDialog.Create(owner, caption, width);
            window.Content = new StackPanel { Margin = new Thickness(22) };
            window.Resources[typeof(Button)] = owner.FindResource(typeof(Button));
            window.Resources["SshInput"] = owner.FindResource("InputField");
            return window;
        }

        private static TextBox Text(string caption, string value, Panel body, int maximum)
        {
            body.Children.Add(new TextBlock { Text = caption, Margin = new Thickness(0, 5, 0, 4) });
            var field = new TextBox { Text = value, MaxLength = maximum, MinHeight = 32, Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(0, 0, 0, 6) };
            field.SetResourceReference(FrameworkElement.StyleProperty, "SshInput");
            System.Windows.Automation.AutomationProperties.SetName(field, caption);
            body.Children.Add(field);
            return field;
        }

        private static void Finish(Window dialog, Action validate)
        {
            var body = (StackPanel)dialog.Content;
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)dialog.Owner.FindResource("Error") };
            body.Children.Add(error);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, Padding = new Thickness(11, 6, 11, 6) };
            var save = new Button { Content = "保存", IsDefault = true, Padding = new Thickness(11, 6, 11, 6),
                Style = (Style)dialog.Owner.FindResource("Primary"),
                Margin = new Thickness(8, 0, 0, 0) };
            save.Click += (sender, args) =>
            {
                try { validate(); dialog.DialogResult = true; }
                catch (FormatException invalid) { error.Text = invalid.Message; }
            };
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            body.Children.Add(actions);
        }
    }
}
