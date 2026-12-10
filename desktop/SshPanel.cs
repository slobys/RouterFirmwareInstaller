using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;

namespace RouterFirmwareInstaller
{
    internal sealed class SshPanel
    {
        private readonly Window owner;
        private readonly Border root;
        private readonly SshProfile profile;
        private readonly Action save;
        private readonly Action stateChanged;
        private readonly Action editDevice;
        private readonly string settingsDirectory;
        private readonly TextEditor command;
        private readonly SshTerminalEditor output;
        private readonly Border terminalPastePanel;
        private readonly TextBox terminalPasteDraft;
        private readonly SshEditorColors outputColors;
        private readonly SshOutput transcript;
        private readonly PasswordBox password;
        private readonly TextBlock status;
        private readonly List<string> history = new List<string>();
        private int historyIndex;
        private string draft;
        private SshTarget activeTarget;
        private SshSession session;
        private SecureString firstPassword;
        private SecureString suppliedPassword;
        private SecureString sessionPassword;
        private SecureString keyPassphrase;
        private TaskCompletionSource<string> pendingPrompt;
        private string diagnosticTail = "";
        private bool connected;
        private bool userStopped;
        private bool sending;
        private bool credentialsRejected;
        private bool passwordSubmitted;
        private bool editAfterDisconnect;
        private bool rememberedPasswordUsed;
        private bool firstPasswordWasSaved;
        private bool closed;
        private string workingDirectory;

        public FrameworkElement View { get { return root; } }
        public bool IsRunning { get { return session != null; } }
        public bool Connected { get { return connected; } }
        public string ConnectionState { get { return connected ? "已连接" : userStopped ? "断开中" : session != null ? "连接中" : "未连接"; } }
        public bool CanToggle { get { return !closed && !userStopped; } }
        public event Action InputSent;

        public SshPanel(Window owner, SshProfile profile, Action save, Action stateChanged, SshFavoritesPane favorites,
            Action editDevice, string settingsDirectory, InstallerLayout layout)
        {
            this.owner = owner;
            this.profile = profile;
            this.save = save;
            this.stateChanged = stateChanged;
            this.editDevice = editDevice;
            this.settingsDirectory = settingsDirectory;
            using (var panelMarkup = Assembly.GetExecutingAssembly().GetManifestResourceStream("SshPanelLayout"))
                root = (Border)XamlReader.Load(panelMarkup);
            command = Get<TextEditor>("Command");
            output = Get<SshTerminalEditor>("Output");
            terminalPastePanel = Get<Border>("TerminalPastePanel");
            terminalPasteDraft = Get<TextBox>("TerminalPasteDraft");
            output.EnableNativeOutput(Get<Border>("OutputFrame"), Get<Border>("TerminalImageLayer"));
            transcript = new SshOutput(output);
            foreach (var editor in new[] { output, command })
            {
                editor.Options.EnableHyperlinks = false;
                editor.Options.EnableEmailHyperlinks = false;
            }
            command.Options.ConvertTabsToSpaces = false;
            // Keep selected text legible by applying the selection foreground after syntax colors.
            command.TextArea.TextView.LineTransformers.Insert(0, new SshEditorColors(owner));
            output.TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionBrushProperty, "TerminalSelection");
            output.TextArea.SetResourceReference(ICSharpCode.AvalonEdit.Editing.TextArea.SelectionForegroundProperty, "TerminalSelectedInk");
            outputColors = new SshEditorColors(owner, transcript);
            output.TextArea.TextView.LineTransformers.Insert(0, outputColors);
            RememberSplit(layout);
            password = Get<PasswordBox>("Password");
            status = Get<TextBlock>("Status");
            Get<Button>("AcceptPrompt").Click += (sender, args) => AnswerPrompt(true);
            Get<Button>("CancelPrompt").Click += (sender, args) => Stop();
            Get<Button>("EditLogin").Click += (sender, args) =>
            {
                editAfterDisconnect = true;
                Stop();
            };
            password.KeyDown += (sender, args) =>
            {
                if (args.Key != Key.Enter) return;
                args.Handled = true;
                AnswerPrompt(true);
            };
            Get<Button>("Send").Click += async (sender, args) => await SendAsync(false);
            Get<Button>("Interrupt").Click += async (sender, args) => await SendAsync(true);
            Get<Button>("SendTerminalPaste").Click += async (sender, args) => await SendTerminalPasteAsync();
            Get<Button>("CancelTerminalPaste").Click += (sender, args) => CloseTerminalPaste(true);
            terminalPasteDraft.PreviewKeyDown += TerminalPasteKeyDown;
            output.PreviewKeyDown += OutputKeyDown;
            output.PreviewTextInput += OutputTextInput;
            var pasteToTerminal = new RoutedCommand();
            output.TextArea.InputBindings.Add(new KeyBinding(pasteToTerminal, Key.V, ModifierKeys.Control));
            output.TextArea.CommandBindings.Add(new CommandBinding(pasteToTerminal,
                async (sender, args) => await PasteClipboardIntoTerminalAsync()));
            command.PreviewKeyDown += CommandKeyDown;
            DataObject.AddPastingHandler(command.TextArea, PasteCommand);
            BindEditorMenu(output, true);
            BindEditorMenu(command, false);
            BindQuickCommands(favorites);
            Get<Button>("Copy").Click += (sender, args) => CopyOutput();
            Get<Button>("CopyWorkingDirectory").Click += async (sender, args) =>
            {
                if (!connected || workingDirectory == null) return;
                var button = (Button)sender;
                try { Clipboard.SetText(workingDirectory); }
                catch (ExternalException) { SetStatus("剪贴板正被占用，请再试一次。", "Error"); return; }
                button.Content = "已复制";
                await Task.Delay(1100);
                button.Content = "复制路径";
            };
            Get<Button>("Clear").Click += (sender, args) => transcript.Clear();
        }

        private void BindQuickCommands(SshFavoritesPane favorites)
        {
            var button = Get<Button>("QuickCommands");
            var popup = Get<Popup>("QuickCommandPopup");
            var panel = Get<Border>("QuickCommandPanel");
            var folders = Get<ListBox>("QuickFolders");
            var tags = Get<WrapPanel>("QuickCommandTags");
            var scroll = Get<ScrollViewer>("QuickCommandScroll");
            var empty = Get<TextBlock>("QuickEmpty");
            var close = Get<Button>("CloseQuickCommands");
            var saveDraft = Get<Button>("SaveQuickDraft");

            UiTypography.ApplyToDetachedSurface(owner, panel);
            popup.PlacementTarget = button;
            popup.CustomPopupPlacementCallback = (size, target, offset) => new[]
            {
                new CustomPopupPlacement(new Point(target.Width - size.Width + 6, -size.Height + 1), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(target.Width - size.Width + 6, target.Height - 1), PopupPrimaryAxis.Horizontal)
            };

            Action restoreFocus = () => { if (button.IsVisible) button.Focus(); };
            Action closePanel = () =>
            {
                popup.IsOpen = false;
                button.Dispatcher.BeginInvoke(DispatcherPriority.Input, restoreFocus);
            };
            Action updateTags = () =>
            {
                var folder = folders.SelectedItem as SshCommandFolder;
                tags.Children.Clear();
                scroll.ScrollToTop();
                if (folder != null)
                {
                    favorites.LastQuickFolder = folder;
                    foreach (var item in folder.Commands)
                    {
                        var tag = CreateCommandTag(item);
                        tag.Click += (sender, args) =>
                        {
                            popup.IsOpen = false;
                            button.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                            {
                                if (button.IsVisible) FillCommand(item.Text);
                            }));
                        };
                        tags.Children.Add(tag);
                    }
                }
                empty.Text = folder == null ? "可在「命令收藏」中创建文件夹并添加命令。" : "这个文件夹还没有命令。";
                empty.Visibility = tags.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            };
            folders.SelectionChanged += (sender, args) => updateTags();
            button.Click += (sender, args) =>
            {
                if (popup.IsOpen) { closePanel(); return; }
                panel.Width = Math.Min(560, Math.Max(260, root.ActualWidth - 12));
                var preferred = favorites.LastQuickFolder;
                folders.ItemsSource = null;
                folders.ItemsSource = favorites.Folders;
                folders.Visibility = favorites.Folders.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                folders.SelectedItem = favorites.Folders.Contains(preferred) ? preferred : favorites.Folders.FirstOrDefault();
                if (folders.SelectedItem == null) updateTags();
                saveDraft.IsEnabled = !String.IsNullOrWhiteSpace(command.Text);
                popup.IsOpen = true;
            };
            button.IsVisibleChanged += (sender, args) => { if (!button.IsVisible) popup.IsOpen = false; };
            popup.Opened += (sender, args) =>
            {
                AutomationProperties.SetItemStatus(button, "已展开");
                button.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (!popup.IsOpen) return;
                    if (folders.SelectedItem != null)
                    {
                        folders.ScrollIntoView(folders.SelectedItem);
                        var tab = folders.ItemContainerGenerator.ContainerFromItem(folders.SelectedItem) as ListBoxItem;
                        if (tab != null && tab.Focus()) return;
                    }
                    close.Focus();
                }));
            };
            popup.Closed += (sender, args) => AutomationProperties.SetItemStatus(button, "已收起");
            panel.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key != Key.Escape) return;
                args.Handled = true;
                closePanel();
            };
            close.Click += (sender, args) => closePanel();
            saveDraft.Click += (sender, args) =>
            {
                var folder = folders.SelectedItem as SshCommandFolder;
                string draftText = command.Text;
                popup.IsOpen = false;
                button.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (!button.IsVisible) return;
                    favorites.Add(draftText, folder);
                    restoreFocus();
                }));
            };
        }

        private Button CreateCommandTag(SshFavorite item)
        {
            var preview = new TextBlock { Text = item.Text, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 220 };
            preview.SetResourceReference(TextBlock.FontFamilyProperty, "CodeTypeface");
            preview.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var tooltip = new ToolTip { Content = preview, MaxWidth = 460,
                Style = (Style)owner.FindResource("ThemedToolTip") };
            tooltip.Resources.MergedDictionaries.Add(owner.Resources);
            var tag = new Button
            {
                Content = new TextBlock { Text = item.Name, MaxWidth = 218, TextTrimming = TextTrimming.CharacterEllipsis },
                MinHeight = 34, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 7, 7),
                ToolTip = tooltip
            };
            tag.SetResourceReference(Control.FontSizeProperty, "UiLabelSize");
            ToolTipService.SetShowDuration(tag, 15000);
            AutomationProperties.SetName(tag, item.Name);
            return tag;
        }

        private void RememberSplit(InstallerLayout layout)
        {
            var outputRow = (RowDefinition)root.FindName("OutputRow");
            var editorRow = (RowDefinition)root.FindName("EditorRow");
            Action restore = () =>
            {
                outputRow.Height = new GridLength(1 - layout.EditorRatio, GridUnitType.Star);
                editorRow.Height = new GridLength(layout.EditorRatio, GridUnitType.Star);
            };
            Action remember = () =>
            {
                double ratio = editorRow.Height.Value / (outputRow.Height.Value + editorRow.Height.Value);
                if (ratio > 0 && ratio < 1) layout.EditorRatio = ratio;
            };
            restore();
            root.IsVisibleChanged += (sender, args) => { if (root.IsVisible) restore(); };
            var splitter = Get<GridSplitter>("CommandSplitter");
            splitter.DragCompleted += (sender, args) => { if (!args.Canceled) remember(); };
            splitter.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.Up || args.Key == Key.Down)
                    splitter.Dispatcher.BeginInvoke(DispatcherPriority.Background, remember);
            };
        }

        public void ClearNotice()
        {
            status.Text = "";
            status.Visibility = Visibility.Collapsed;
        }

        public void FillCommand(string text)
        {
            string value = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine);
            command.Document.Replace(0, command.Document.TextLength, value);
            command.Select(command.Document.TextLength, 0);
            command.Focus();
        }

        public void Open()
        {
            if (pendingPrompt != null) password.Focus();
            else if (connected) command.Focus();
        }

        public void UsePassword(SecureString password)
        {
            if (suppliedPassword != null) suppliedPassword.Dispose();
            suppliedPassword = password;
        }

        public void Disconnect() { if (CanToggle) Stop(); }

        public void RefreshAppearance()
        {
            outputColors.RefreshPalette();
            command.TextArea.TextView.Redraw();
            output.TextArea.TextView.Redraw();
            output.RefreshNativeOutput();
        }

        public void Close()
        {
            closed = true;
            UsePassword(null);
            Stop();
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }

        private void SetStatus(string message, string brush)
        {
            if (closed) return;
            status.Text = message;
            status.SetResourceReference(TextBlock.ForegroundProperty, brush);
            status.Visibility = Visibility.Visible;
        }

        private void ShowConnectionEvent(string message, string statusBrush = null)
        {
            if (closed) return;
            transcript.FinishPrompt();
            string time = DateTime.Now.ToString("HH:mm:ss");
            var document = output.Document;
            string newline = document.Lines[document.LineCount - 1].Length == 0 ? "" : "\n";
            transcript.Append(newline + "[" + time + "] " + message + "\n", false);
            if (statusBrush == null) ClearNotice();
            else SetStatus(message + "  ·  " + time, statusBrush);
        }

        private void UpdateActions()
        {
            if (closed) return;
            Get<Button>("Send").IsEnabled = Get<Button>("Interrupt").IsEnabled = connected && !sending;
            Get<Button>("SendTerminalPaste").IsEnabled = Get<Button>("CancelTerminalPaste").IsEnabled = connected && !sending;
            Get<DockPanel>("DirectoryStatus").Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            stateChanged();
        }

        public void ShowWorkingDirectory(string path)
        {
            workingDirectory = path;
            Get<Button>("CopyWorkingDirectory").IsEnabled = path != null;
            var label = Get<TextBlock>("WorkingDirectory");
            string display = path == null ? "无法读取" : String.Concat(path.Select(ch =>
                Char.IsControl(ch) || Char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format
                    ? "\\u" + ((int)ch).ToString("x4") : ch.ToString()));
            label.Text = display;
            label.ToolTip = path == null ? null : display;
        }

        public void ShowWorkingDirectoryFailure(string message)
        {
            var label = Get<TextBlock>("WorkingDirectory");
            if (workingDirectory == null) label.Text = "暂未读取";
            label.ToolTip = (workingDirectory == null ? "" : "保留上次读取的目录。\n") + message;
        }

        public async Task ConnectAsync()
        {
            if (session != null || closed) return;
            try { activeTarget = profile.Target(); }
            catch (FormatException problem) { SetStatus(problem.Message, "Error"); return; }
            firstPasswordWasSaved = suppliedPassword == null;
            firstPassword = suppliedPassword ?? profile.ReadPassword();
            suppliedPassword = null;
            rememberedPasswordUsed = false;
            transcript.Clear(true);
            workingDirectory = null;
            Get<Button>("CopyWorkingDirectory").IsEnabled = false;
            Get<TextBlock>("WorkingDirectory").Text = "正在读取…";
            Get<TextBlock>("WorkingDirectory").ToolTip = null;
            history.Clear();
            historyIndex = 0;
            draft = "";
            credentialsRejected = false;
            passwordSubmitted = false;
            editAfterDisconnect = false;
            diagnosticTail = "";
            userStopped = false;
            ShowConnectionEvent("正在连接 " + activeTarget.Display + "…", "Muted");
            bool shellOpened = false;
            try
            {
                int result;
                for (int attempt = 0; ; attempt++)
                {
                    session = new SshSession(activeTarget, settingsDirectory) { PreserveAnsiColors = true };
                    UpdateActions();
                    bool promptedForLogin = false;
                    result = await session.RunAsync((question, cancellation) =>
                    {
                        promptedForLogin = true;
                        return PromptAsync(question, cancellation);
                    }, text => { if (!closed) transcript.Append(text, true); }, Diagnostic, () =>
                    {
                        TerminalReady();
                        shellOpened = connected;
                    });
                    if (attempt != 0 || result != 255 || shellOpened || promptedForLogin || userStopped || closed ||
                        !SshSession.IsTransientConnectionFailure(diagnosticTail)) break;

                    ShowConnectionEvent("SSH 握手中断，正在重试…", "Muted");
                    await Task.Delay(600);
                    if (userStopped || closed) break;
                    session.Dispose();
                    diagnosticTail = "";
                }
                if (userStopped) ShowConnectionEvent(shellOpened ? "SSH 已断开。" : "已取消 SSH 连接。", "Muted");
                else if (connected)
                    ShowConnectionEvent(result == 0 ? "SSH 会话已结束。" : "SSH 连接已断开。可点击「连接」重试。",
                        result == 0 ? "Muted" : "Error");
                else ShowConnectionEvent(credentialsRejected ? "SSH 认证未通过。" + CredentialHint() :
                    result == 0 ? "连接失败。远端会话在就绪前已结束。" :
                    String.IsNullOrWhiteSpace(diagnosticTail) ? "SSH 尚未就绪，连接已结束（退出码 " + result + "）。" :
                    "SSH 未能建立连接，失败详情见会话输出。", "Error");
            }
            catch (Win32Exception error) { ShowConnectionEvent("无法启动 SSH 客户端。" + error.Message, "Error"); }
            catch (IOException error) { ShowConnectionEvent(error.Message, "Error"); }
            catch (InvalidOperationException error) { ShowConnectionEvent(error.Message, "Error"); }
            catch (UnauthorizedAccessException error) { ShowConnectionEvent(error.Message, "Error"); }
            finally
            {
                AnswerPrompt(false);
                CloseTerminalPaste(false);
                if (!closed) KeepUnsentPassword();
                ClearFirstPassword();
                ClearSessionCredentials();
                if (session != null) session.Dispose();
                session = null;
                connected = false;
                userStopped = false;
                UpdateActions();
                if (editAfterDisconnect && !closed)
                {
                    editAfterDisconnect = false;
                    editDevice();
                }
            }
        }

        private void TerminalReady()
        {
            if (userStopped || closed) return;
            connected = true;
            ShowConnectionEvent("SSH 连接成功 · " + activeTarget.Display);
            if (profile.Remember && !rememberedPasswordUsed && suppliedPassword == null && sessionPassword != null) RememberPassword();
            UpdateActions();
            if (root.IsVisible) command.Focus();
        }

        private void Diagnostic(string text)
        {
            string message = diagnosticTail + text;
            if (message.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0) credentialsRejected = true;
            diagnosticTail = message.Substring(Math.Max(0, message.Length - 512));
            if (!closed) transcript.Append(text, false);
        }

        private string CredentialHint()
        {
            return activeTarget.User == "root" ? "若为 NAS，请改用系统允许 SSH 登录的账号，设备可能禁止 root 用密码登录。" :
                "请核对设备允许 SSH 登录的用户名和密码。";
        }

        private async Task<string> PromptAsync(string question, CancellationToken cancellation)
        {
            if (closed || cancellation.IsCancellationRequested) return null;
            bool keyPassword = question.StartsWith("Enter passphrase for key ", StringComparison.Ordinal);
            bool userPassword = question.TrimEnd().EndsWith("'s password:", StringComparison.Ordinal);
            if (userPassword && firstPassword != null && firstPassword.Length > 0)
            {
                string reply = SshSecret.Read(firstPassword);
                if (sessionPassword != null) sessionPassword.Dispose();
                sessionPassword = firstPassword.Copy();
                ClearFirstPassword();
                if (ValidSecret(reply))
                {
                    rememberedPasswordUsed = firstPasswordWasSaved;
                    passwordSubmitted = true;
                    return reply;
                }
            }
            if (!keyPassword && !userPassword)
            {
                transcript.Append("无法识别系统 SSH 客户端的验证提示。\n", false);
                return null;
            }
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingPrompt = completion;
            password.Clear();
            bool retry = userPassword && passwordSubmitted;
            Get<TextBlock>("PromptTitle").Text = keyPassword ? "输入私钥口令" :
                retry ? "上一次 SSH 认证未通过" : "输入 SSH 登录密码";
            Get<TextBlock>("PromptHint").Text = activeTarget.Display + "。" + (keyPassword ? "请输入所选 OpenSSH 私钥的口令。" :
                    retry ? CredentialHint() : "请输入此设备的 SSH 登录密码。");
            Get<Button>("EditLogin").Visibility = userPassword ? Visibility.Visible : Visibility.Collapsed;
            ClearNotice();
            ShowPrompt(true);
            if (root.IsVisible) password.Focus();
            using (cancellation.Register(() => completion.TrySetResult(null)))
                return await completion.Task;
        }

        private void AnswerPrompt(bool accept)
        {
            if (pendingPrompt == null) return;
            string reply = accept ? password.Password : null;
            if (reply != null && !ValidSecret(reply))
            {
                SetStatus("请检查密码或口令中的换行和长度。", "Error");
                return;
            }
            if (accept)
            {
                if (Get<TextBlock>("PromptTitle").Text == "输入私钥口令")
                {
                    if (keyPassphrase != null) keyPassphrase.Dispose();
                    keyPassphrase = password.SecurePassword;
                }
                else
                {
                    rememberedPasswordUsed = false;
                    passwordSubmitted = true;
                    if (sessionPassword != null) sessionPassword.Dispose();
                    sessionPassword = password.SecurePassword;
                }
            }
            if (accept) ClearNotice();
            password.Clear();
            ShowPrompt(false);
            pendingPrompt.TrySetResult(reply);
            pendingPrompt = null;
        }

        private static bool ValidSecret(string secret)
        {
            return secret.Length <= 1024 && secret.IndexOfAny(new[] { '\r', '\n', '\0' }) < 0;
        }

        private void ClearFirstPassword()
        {
            if (firstPassword == null) return;
            firstPassword.Dispose();
            firstPassword = null;
        }

        private void KeepUnsentPassword()
        {
            if (firstPasswordWasSaved || firstPassword == null || suppliedPassword != null) return;
            suppliedPassword = firstPassword;
            firstPassword = null;
        }

        private void ClearSessionCredentials()
        {
            if (sessionPassword != null) sessionPassword.Dispose();
            if (keyPassphrase != null) keyPassphrase.Dispose();
            sessionPassword = keyPassphrase = null;
        }

        private void RememberPassword()
        {
            try { profile.SavePassword(sessionPassword); save(); }
            catch (CryptographicException) { SetStatus("已连接。Windows 无法保存这次登录密码。", "Error"); }
        }

        public SshRemoteFiles Files()
        {
            if (!connected || activeTarget == null) return null;
            var connection = session;
            return new SshRemoteFiles(activeTarget, (question, cancellation) =>
            {
                if (!connected || session != connection || cancellation.IsCancellationRequested) return Task.FromResult<string>(null);
                if (question.TrimEnd().EndsWith("'s password:", StringComparison.Ordinal)) return Task.FromResult(SshSecret.Read(sessionPassword));
                if (question.StartsWith("Enter passphrase for key ", StringComparison.Ordinal)) return Task.FromResult(SshSecret.Read(keyPassphrase));
                return Task.FromResult<string>(null);
            }, settingsDirectory, connection.SessionHostKeys) { TerminalShell = connection.ShellDirectory };
        }

        private void ShowPrompt(bool visible)
        {
            Get<Border>("Prompt").Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            Get<Grid>("TerminalWorkspace").Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Stop()
        {
            if (session == null) return;
            userStopped = true;
            connected = false;
            CloseTerminalPaste(false);
            ClearFirstPassword();
            ClearSessionCredentials();
            AnswerPrompt(false);
            session.Stop();
            UpdateActions();
        }

        private void CopyOutput()
        {
            string selected = output.SelectedText;
            CopyText(selected.Length > 0 ? selected : output.Text);
        }

        private void SaveOutputSelection()
        {
            // The transcript can continue to receive output while the Save dialog is open.
            string selected = output.SelectedText;
            if (selected.Length == 0) return;

            var picker = new SaveFileDialog
            {
                Title = "保存选中的会话内容",
                Filter = "文本文件 (*.txt)|*.txt",
                DefaultExt = ".txt",
                AddExtension = true,
                OverwritePrompt = false,
                FileName = "路舟会话-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt"
            };
            while (picker.ShowDialog(owner) == true)
            {
                string path = picker.FileName;
                if (!String.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
                {
                    InstallerDialog.Inform(owner, "请选择文本文件名", "请使用 .txt 后缀保存选中的会话内容。");
                    continue;
                }
                bool replace = File.Exists(path);
                if (replace && !InstallerDialog.ConfirmReplace(owner, path)) continue;
                SaveOutputFile(path, selected, replace);
                return;
            }
        }

        private void SaveOutputFile(string path, string selected, bool replace)
        {
            try { WriteOutputSelection(path, selected, replace); }
            catch (IOException error) { SetStatus("无法保存选中的内容。" + error.Message, "Error"); return; }
            catch (UnauthorizedAccessException error) { SetStatus("无法保存选中的内容。" + error.Message, "Error"); return; }

            try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" })) { } }
            catch (Win32Exception error)
            {
                SetStatus("文件已保存到 " + path + "，Windows 无法打开它。" + error.Message, "Error");
            }
        }

        private static void WriteOutputSelection(string path, string selected, bool replace)
        {
            string staged = Path.Combine(Path.GetDirectoryName(path), ".router-transcript-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    writer.Write(selected);
                if (replace) File.Replace(staged, path, null);
                else File.Move(staged, path);
            }
            finally
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private void BindEditorMenu(TextEditor editor, bool readOnly)
        {
            var menu = SshContextMenu.Create(owner, true);
            var copy = SshContextMenu.Add(menu, "复制", false, (sender, args) =>
            {
                if (readOnly) CopyOutput();
                else CopyText(command.SelectedText);
            });
            var paste = SshContextMenu.Add(menu, "粘贴", false, async (sender, args) =>
            {
                if (readOnly) await PasteClipboardIntoTerminalAsync();
                else PasteClipboardIntoCommand();
            });
            paste.InputGestureText = "Ctrl+V";
            MenuItem saveSelection = null;
            if (readOnly)
            {
                menu.Items.Add(new Separator());
                saveSelection = SshContextMenu.Add(menu, "保存选中内容并打开…", false, (sender, args) => SaveOutputSelection());
            }
            menu.Opened += (sender, args) =>
            {
                copy.IsEnabled = readOnly ? editor.Document.TextLength != 0 : editor.SelectionLength != 0;
                if (saveSelection != null) saveSelection.IsEnabled = editor.SelectionLength != 0;
                paste.IsEnabled = !readOnly || connected;
                if (paste.IsEnabled)
                {
                    try { paste.IsEnabled = Clipboard.ContainsText(); }
                    catch (ExternalException) { }
                }
            };
            editor.TextArea.ContextMenu = menu;
        }

        private void CopyText(string text)
        {
            if (text.Length == 0) return;
            try { Clipboard.SetText(text); }
            catch (ExternalException) { SetStatus("剪贴板正被占用，请再试一次。", "Error"); }
        }

        private async Task SendAsync(bool interrupt, bool reply = false)
        {
            if (!connected || sending) return;
            string text = command.Text;
            if (!interrupt && !reply && String.IsNullOrWhiteSpace(text)) return;
            sending = true;
            UpdateActions();
            try
            {
                transcript.FollowLatest();
                if (interrupt) await session.InterruptAsync();
                else if (reply) await session.SendInputLineAsync(text);
                else await session.SendCommandAsync(text);
                if (InputSent != null) InputSent();
                if (!interrupt)
                {
                    if (!reply && (history.Count == 0 || history[history.Count - 1] != text))
                    {
                        if (history.Count == 60) history.RemoveAt(0);
                        history.Add(text);
                    }
                    historyIndex = history.Count;
                    draft = "";
                    if (command.Text == text) command.Clear();
                }
                if (root.IsVisible && connected) command.Focus();
            }
            catch (IOException error) { SetStatus(error.Message, "Error"); }
            catch (InvalidOperationException error) { SetStatus(error.Message, "Error"); }
            catch (FormatException error) { SetStatus(error.Message, "Error"); }
            finally { sending = false; UpdateActions(); }
        }

        private async void OutputTextInput(object sender, TextCompositionEventArgs args)
        {
            if (!connected || String.IsNullOrEmpty(args.Text) || args.Text.Any(Char.IsControl)) return;
            args.Handled = true;
            if (terminalPastePanel.Visibility == Visibility.Visible)
            {
                terminalPasteDraft.SelectedText = args.Text;
                terminalPasteDraft.Focus();
                return;
            }
            await SendTerminalInputAsync(args.Text);
        }

        private async void OutputKeyDown(object sender, KeyEventArgs args)
        {
            if (terminalPastePanel.Visibility == Visibility.Visible && Keyboard.Modifiers == ModifierKeys.None)
            {
                TerminalPasteKeyDown(sender, args);
                return;
            }
            if (!connected) return;
            string input = null;
            bool interrupt = false;
            if (Keyboard.Modifiers == ModifierKeys.None)
            {
                if (args.Key == Key.Enter && args.IsRepeat) { args.Handled = true; return; }
                input = PromptInput(args.Key);
                if (args.Key == Key.Enter && input == null) input = "\n";
                else if (args.Key == Key.Back) input = "\u007f";
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (args.Key == Key.C && output.SelectionLength == 0) interrupt = true;
                else if (args.Key == Key.D) input = "\u0004";
            }
            if (input == null && !interrupt) return;
            args.Handled = true;
            await SendTerminalInputAsync(input, interrupt);
        }

        private async Task SendTerminalInputAsync(string input, bool interrupt = false)
        {
            var active = session;
            if (!connected || active == null) return;
            try
            {
                transcript.FollowLatest();
                output.CaretOffset = output.Document.TextLength;
                if (interrupt) await active.InterruptAsync();
                else await active.SendAsync(input);
                if (Object.ReferenceEquals(active, session) && (interrupt || input == "\n" || input == "\r") && InputSent != null)
                    InputSent();
            }
            catch (IOException error) { if (Object.ReferenceEquals(active, session)) SetStatus(error.Message, "Error"); }
            catch (InvalidOperationException error) { if (Object.ReferenceEquals(active, session)) SetStatus(error.Message, "Error"); }
        }

        private void PasteCommand(object sender, DataObjectPastingEventArgs args)
        {
            args.CancelCommand();
            var source = args.SourceDataObject;
            string pasted = source.GetData(DataFormats.UnicodeText) as string ?? source.GetData(DataFormats.Text) as string;
            PasteCommandText(pasted);
        }

        private string ClipboardText()
        {
            try
            {
                string text = Clipboard.GetText();
                if (String.IsNullOrEmpty(text))
                {
                    SetStatus("剪贴板中没有可粘贴的文本。", "Muted");
                    return null;
                }
                return text;
            }
            catch (ExternalException) { SetStatus("剪贴板正被占用，请再试一次。", "Error"); return null; }
        }

        private void PasteClipboardIntoCommand()
        {
            string text = ClipboardText();
            if (text == null) return;
            PasteCommandText(text);
            command.Focus();
        }

        private async Task PasteClipboardIntoTerminalAsync()
        {
            if (!connected)
            {
                SetStatus("连接设备后即可在会话中粘贴。", "Muted");
                return;
            }
            string text = ClipboardText();
            if (text == null) return;
            try
            {
                string normalized = SshScript.Normalize(text);
                // A copied line often ends in a newline. Paste its text and leave Enter to the user.
                string line = normalized.TrimEnd('\n');
                if (line.Length == 0) return;
                if (terminalPastePanel.Visibility == Visibility.Visible)
                {
                    terminalPasteDraft.SelectedText = normalized;
                    terminalPasteDraft.Focus();
                }
                else if (SshSession.CanSendDirectInput(line))
                {
                    output.TextArea.Focus();
                    await SendTerminalInputAsync(line);
                }
                else
                {
                    terminalPasteDraft.Text = normalized;
                    terminalPasteDraft.CaretIndex = terminalPasteDraft.Text.Length;
                    terminalPastePanel.Visibility = Visibility.Visible;
                    terminalPasteDraft.Focus();
                }
            }
            catch (FormatException error) { SetStatus(error.Message, "Error"); }
        }

        private async void TerminalPasteKeyDown(object sender, KeyEventArgs args)
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (args.Key != Key.Enter && args.Key != Key.Escape) return;
            args.Handled = true;
            if (args.IsRepeat || sending) return;
            if (args.Key == Key.Escape) CloseTerminalPaste(true);
            else await SendTerminalPasteAsync();
        }

        private void CloseTerminalPaste(bool focusOutput)
        {
            terminalPastePanel.Visibility = Visibility.Collapsed;
            terminalPasteDraft.Clear();
            if (focusOutput) output.TextArea.Focus();
        }

        private async Task SendTerminalPasteAsync()
        {
            var active = session;
            string text = terminalPasteDraft.Text;
            if (!connected || active == null || sending || String.IsNullOrWhiteSpace(text)) return;
            sending = true;
            UpdateActions();
            try
            {
                transcript.FollowLatest();
                await active.SendCommandAsync(text);
                if (Object.ReferenceEquals(active, session))
                {
                    if (terminalPasteDraft.Text == text) CloseTerminalPaste(true);
                    if (InputSent != null) InputSent();
                }
            }
            catch (IOException error) { if (Object.ReferenceEquals(active, session)) SetStatus(error.Message, "Error"); }
            catch (InvalidOperationException error) { if (Object.ReferenceEquals(active, session)) SetStatus(error.Message, "Error"); }
            catch (FormatException error) { SetStatus(error.Message, "Error"); }
            finally { sending = false; UpdateActions(); }
        }

        private void PasteCommandText(string pasted)
        {
            if (String.IsNullOrEmpty(pasted)) return;
            try
            {
                int start = command.SelectionStart;
                SshScript.Normalize(command.Text.Remove(start, command.SelectionLength).Insert(start, pasted));
                string editorText = pasted.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine);
                command.BeginChange();
                try
                {
                    command.SelectedText = editorText;
                    command.Select(start + editorText.Length, 0);
                }
                finally { command.EndChange(); }
            }
            catch (FormatException error) { SetStatus(error.Message, "Error"); }
        }

        private async void CommandKeyDown(object sender, KeyEventArgs args)
        {
            var modifiers = Keyboard.Modifiers;
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            string promptInput = modifiers == ModifierKeys.None ? PromptInput(key) : null;
            if (promptInput != null)
            {
                args.Handled = true;
                if (key != Key.Enter || !args.IsRepeat) await SendTerminalInputAsync(promptInput);
                return;
            }
            bool send = key == Key.Enter && modifiers == ModifierKeys.Control;
            bool reply = connected && key == Key.Enter && modifiers == ModifierKeys.None && command.Document.LineCount == 1;
            bool interrupt = key == Key.C && modifiers == ModifierKeys.Control && command.SelectionLength == 0;
            if (send || reply || interrupt)
            {
                args.Handled = true;
                if (!args.IsRepeat) await SendAsync(interrupt, reply);
                return;
            }
            if (modifiers != ModifierKeys.Alt || (key != Key.Up && key != Key.Down) || history.Count == 0) return;
            if (historyIndex == history.Count) draft = command.Text;
            historyIndex = Math.Max(0, Math.Min(history.Count, historyIndex + (key == Key.Up ? -1 : 1)));
            command.Text = historyIndex == history.Count ? draft : history[historyIndex];
            command.CaretOffset = command.Document.TextLength;
            args.Handled = true;
        }

        private string PromptInput(Key key)
        {
            if (!connected || !transcript.HasInteractivePrompt) return null;
            switch (key)
            {
                case Key.Up: return "\u001b[A";
                case Key.Down: return "\u001b[B";
                case Key.Right: return "\u001b[C";
                case Key.Left: return "\u001b[D";
                case Key.Enter: return "\r";
                default: return null;
            }
        }
    }
}
