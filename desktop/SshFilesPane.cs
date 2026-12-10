using Microsoft.Win32;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class SshFilesPane
    {
        private static readonly HashSet<string> LocalDocumentTypes = new HashSet<string>(
            (".pdf .doc .docx .odt .rtf .xls .xlsx .ods .ppt .pptx .odp .epub " +
             ".png .jpg .jpeg .gif .bmp .webp .tif .tiff .ico .heic .avif .mp3 .wav .flac .mp4 .mkv .webm .avi .mov").Split(' '),
            StringComparer.OrdinalIgnoreCase);

        private readonly Window owner;
        private readonly InstallerLayout layout;
        private readonly Grid root;
        private readonly Func<SshRemoteFiles> getFiles;
        private readonly TextBox path;
        private readonly ListView entries;
        private readonly ProgressBar progress;
        private CancellationTokenSource operation;
        private TaskCompletionSource<bool> operationComplete;
        private string directory;
        private bool connectionReady;
        private GridViewColumnHeader sortHeader;
        private bool descending;
        private SshRemoteEntry Selection { get { return entries.SelectedItem as SshRemoteEntry; } }
        private bool CanTransfer { get { return connectionReady && operation == null && directory != null; } }
        public FrameworkElement View { get { return root; } }
        public bool Busy { get { return operation != null; } }

        public SshFilesPane(Window owner, Func<SshRemoteFiles> getFiles, InstallerLayout layout)
        {
            this.owner = owner;
            this.layout = layout;
            this.getFiles = getFiles;
            using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("SshFilesLayout"))
                root = (Grid)XamlReader.Load(resource);
            path = Get<TextBox>("PathBox");
            entries = Get<ListView>("Entries");
            progress = Get<ProgressBar>("Progress");
            RememberColumns(layout);
            root.IsVisibleChanged += async (sender, args) => await InitializeAsync();
            Get<Button>("Go").Click += async (sender, args) => await NavigateAsync(path.Text);
            Get<Button>("CopyDirectory").Click += (sender, args) => CopyCurrentDirectory();
            Get<Button>("Up").Click += async (sender, args) =>
            {
                if (directory == null || directory == "/") return;
                int separator = directory.LastIndexOf('/');
                await NavigateAsync(separator <= 0 ? "/" : directory.Substring(0, separator));
            };
            Get<Button>("Refresh").Click += async (sender, args) => await NavigateAsync(directory ?? "/");
            Get<Button>("Upload").Click += async (sender, args) => await UploadAsync();
            Get<Button>("UploadFolder").Click += async (sender, args) => await UploadFolderAsync();
            Get<Button>("Download").Click += async (sender, args) => await DownloadAsync();
            Get<Button>("Cancel").Click += (sender, args) => Stop();
            path.KeyDown += async (sender, args) =>
            {
                if (args.Key != Key.Enter) return;
                args.Handled = true;
                await NavigateAsync(path.Text);
            };
            entries.SelectionChanged += (sender, args) => UpdateActions();
            entries.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(SortByHeader));
            entries.MouseDoubleClick += async (sender, args) =>
            {
                var source = args.OriginalSource as DependencyObject;
                if (source != null && ItemsControl.ContainerFromElement(entries, source) is ListViewItem)
                    await OpenSelectedAsync();
            };
            entries.KeyDown += async (sender, args) => { if (args.Key == Key.Enter) await OpenSelectedAsync(); };
            entries.PreviewMouseRightButtonDown += (sender, args) =>
            {
                var source = args.OriginalSource as DependencyObject;
                var item = source == null ? null : ItemsControl.ContainerFromElement(entries, source) as ListViewItem;
                if (item != null && !item.IsSelected) entries.SelectedItem = item.Content;
            };
            entries.ContextMenu = SshContextMenu.Create(owner, true);
            entries.ContextMenuOpening += (sender, args) => BuildContextMenu();
            entries.PreviewDragOver += (sender, args) =>
            {
                args.Effects = CanTransfer && args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                args.Handled = true;
            };
            entries.Drop += async (sender, args) =>
            {
                args.Handled = true;
                if (CanTransfer && args.Data.GetDataPresent(DataFormats.FileDrop))
                    await UploadBatchAsync(args.Data.GetData(DataFormats.FileDrop) as string[]);
            };
            root.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key != Key.L || Keyboard.Modifiers != ModifierKeys.Control) return;
                path.Focus();
                path.SelectAll();
                args.Handled = true;
            };
            UpdateActions();
            BuildContextMenu();
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }

        private void SortByHeader(object sender, RoutedEventArgs args)
        {
            var header = args.OriginalSource as GridViewColumnHeader;
            string name = header == null ? null : header.Content as string;
            if (header == null || header.Role != GridViewColumnHeaderRole.Normal || name == null || name.Length == 0) return;
            if (header == sortHeader) descending = !descending;
            else
            {
                ClearSortHeader();
                sortHeader = header;
                descending = name == "修改时间" || name == "大小";
            }
            header.Tag = descending ? "↓" : "↑";
            AutomationProperties.SetItemStatus(header, descending ? "降序" : "升序");
            ApplySort();
        }

        private void ClearSortHeader()
        {
            if (sortHeader == null) return;
            sortHeader.Tag = null;
            AutomationProperties.SetItemStatus(sortHeader, "");
            sortHeader = null;
        }

        private void ApplySort()
        {
            if (sortHeader == null || entries.ItemsSource == null) return;
            var list = CollectionViewSource.GetDefaultView(entries.ItemsSource) as ListCollectionView;
            if (list != null) list.CustomSort = new EntryComparer((string)sortHeader.Content, descending);
        }

        private sealed class EntryComparer : IComparer
        {
            private readonly string column;
            private readonly int direction;

            public EntryComparer(string column, bool descending)
            {
                this.column = column;
                direction = descending ? -1 : 1;
            }

            public int Compare(object first, object second)
            {
                var left = (SshRemoteEntry)first;
                var right = (SshRemoteEntry)second;
                int result;
                switch (column)
                {
                    case "修改时间": result = CompareNumber(left.ModifiedSeconds, right.ModifiedSeconds); break;
                    case "大小": result = CompareNumber(left.IsFile ? left.Bytes : null, right.IsFile ? right.Bytes : null); break;
                    case "类型": result = CompareText(left.Type, right.Type); break;
                    case "权限": result = CompareText(left.Permissions, right.Permissions); break;
                    case "用户／组": result = CompareText(left.OwnerGroup, right.OwnerGroup); break;
                    default: result = CompareText(left.Name, right.Name); break;
                }
                return result != 0 ? result : StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name);
            }

            private int CompareText(string left, string right)
            {
                return direction * StringComparer.CurrentCultureIgnoreCase.Compare(left, right);
            }

            private int CompareNumber(long? left, long? right)
            {
                if (left.HasValue != right.HasValue) return left.HasValue ? -1 : 1;
                return direction * Nullable.Compare(left, right);
            }
        }

        private void RememberColumns(InstallerLayout layout)
        {
            var columns = ((GridView)entries.View).Columns;
            var initialOrder = columns.ToArray();
            bool restoring = false;
            root.IsVisibleChanged += (sender, args) =>
            {
                if (!root.IsVisible) return;
                restoring = true;
                try
                {
                    var widths = layout.FileColumns;
                    if (widths != null && widths.Length <= initialOrder.Length)
                        for (int index = 0; index < widths.Length; index++)
                            if (widths[index] == -1 || (widths[index] >= 0 && widths[index] <= 32768))
                                initialOrder[index].Width = widths[index] == -1 ? Double.NaN : widths[index];
                    var order = layout.FileColumnOrder;
                    if (order != null && order.Length <= initialOrder.Length &&
                        order.OrderBy(index => index).SequenceEqual(Enumerable.Range(0, order.Length)))
                        for (int index = 0; index < order.Length; index++)
                        {
                            int currentIndex = columns.IndexOf(initialOrder[order[index]]);
                            if (currentIndex != index) columns.Move(currentIndex, index);
                        }
                }
                finally { restoring = false; }
            };
            foreach (var column in initialOrder)
                ((INotifyPropertyChanged)column).PropertyChanged += (sender, args) =>
                {
                    if (!restoring && args.PropertyName == "Width")
                        layout.FileColumns = initialOrder.Select(item => Double.IsNaN(item.Width) ? -1 : item.Width).ToArray();
                };
            columns.CollectionChanged += (sender, args) =>
            {
                if (!restoring) layout.FileColumnOrder = columns.Select(item => Array.IndexOf(initialOrder, item)).ToArray();
            };
        }

        private async Task InitializeAsync()
        {
            if (!root.IsVisible || !connectionReady) return;
            var pending = operationComplete;
            if (pending != null) await pending.Task;
            if (!root.IsVisible || !connectionReady || operation != null) return;
            var files = getFiles();
            if (files == null || (files.TerminalShell == null && directory != null)) return;
            await RunAsync((client, token) => LoadAsync(client, directory ?? "/", token, true), "正在读取终端目录…");
        }

        public async void SetConnected(bool ready)
        {
            if (connectionReady == ready) return;
            connectionReady = ready;
            if (!ready)
            {
                directory = null;
                ClearSortHeader();
                entries.ItemsSource = null;
                Stop();
                Status("连接设备后可以浏览文件。", "Muted");
            }
            UpdateActions();
            if (ready) await InitializeAsync();
        }

        public void Stop() { if (operation != null) operation.Cancel(); }

        public Task StopAsync()
        {
            Task finished = operationComplete == null ? Task.FromResult(true) : operationComplete.Task;
            Stop();
            return finished;
        }

        private void Status(string value, string brush)
        {
            var label = Get<TextBlock>("Status");
            label.Text = value;
            label.ToolTip = null;
            label.Foreground = (Brush)owner.FindResource(brush);
        }

        private void UpdateActions()
        {
            bool available = connectionReady && operation == null;
            path.IsEnabled = entries.IsEnabled = available;
            Get<Button>("Go").IsEnabled = Get<Button>("Refresh").IsEnabled = available;
            Get<Button>("CopyDirectory").IsEnabled = available && directory != null;
            Get<Button>("Up").IsEnabled = available && directory != null && directory != "/";
            Get<Button>("Upload").IsEnabled = Get<Button>("UploadFolder").IsEnabled = CanTransfer;
            Get<Button>("Download").IsEnabled = CanTransfer &&
                entries.SelectedItems.Cast<SshRemoteEntry>().Any(item => item.IsFile || item.IsDirectory);
            Get<TextBlock>("SelectionCount").Text = available && entries.SelectedItems.Count > 1 ? "已选 " + entries.SelectedItems.Count + " 项" : "";
            Get<Button>("Cancel").Visibility = operation == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task RunAsync(Func<SshRemoteFiles, CancellationToken, Task> action, string activity)
        {
            if (!connectionReady || operation != null) return;
            var files = getFiles();
            if (files == null) return;
            using (var request = new CancellationTokenSource())
            {
                operation = request;
                var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                operationComplete = completed;
                progress.Value = 0;
                progress.IsIndeterminate = true;
                progress.Visibility = Visibility.Visible;
                Status(activity, "Accent");
                UpdateActions();
                try { await action(files, request.Token); }
                catch (OperationCanceledException) { if (connectionReady) Status("文件操作已取消。", "Muted"); }
                catch (Exception error)
                {
                    if (!(error is IOException || error is InvalidOperationException || error is UnauthorizedAccessException ||
                        error is ArgumentException || error is Win32Exception)) throw;
                    if (connectionReady) Status(error.Message, "Error");
                }
                finally
                {
                    operation = null;
                    operationComplete = null;
                    progress.Visibility = Visibility.Collapsed;
                    UpdateActions();
                    completed.TrySetResult(true);
                }
            }
        }

        private async Task NavigateAsync(string requested)
        {
            if (String.IsNullOrWhiteSpace(requested) || requested.IndexOf('\0') >= 0) return;
            string target = requested.StartsWith("/", StringComparison.Ordinal) ? requested : SshRemoteFiles.Child(directory ?? "/", requested);
            await RunAsync(async (files, token) => await LoadAsync(files, target, token), "正在读取目录…");
        }

        private async Task LoadAsync(SshRemoteFiles files, string target, CancellationToken token, bool followTerminal = false)
        {
            var page = followTerminal ? await files.FollowTerminalAsync(target, token) : await files.ListAsync(target, token);
            token.ThrowIfCancellationRequested();
            directory = page.Path;
            path.Text = directory;
            path.ToolTip = directory;
            path.CaretIndex = path.Text.Length;
            entries.ItemsSource = page.Entries;
            ApplySort();
            Status(page.Entries.Length + " 项 · 双击文件夹进入", "Muted");
        }

        private async Task OpenSelectedAsync()
        {
            var item = Selection;
            if (!CanTransfer || item == null || entries.SelectedItems.Count != 1) return;
            string parent = directory;
            if (item.IsDirectory)
            {
                await NavigateAsync(SshRemoteFiles.Child(parent, item.Name));
                return;
            }
            if (!item.IsFile) return;
            if (LocalDocumentTypes.Contains(RemoteExtension(item.Name)))
            {
                await DownloadFileAsync(parent, item, true);
                return;
            }
            if (item.Bytes > SshRemoteFiles.EditorLimit)
            {
                InstallerDialog.Inform(owner, "文件超过在线编辑大小", "可以通过「下载所选」保存这个文件。", DisplayName(item.Name));
                return;
            }

            SshFileSnapshot snapshot = null;
            string address = null;
            await RunAsync(async (files, token) =>
            {
                snapshot = await files.ReadForEditAsync(parent, item.Name, token);
                address = files.DeviceAddress;
            }, "正在打开远端文件…");
            if (snapshot == null || !connectionReady) return;
            bool saved = false;
            Status("已读取 " + DisplayName(item.Name), "Muted");
            bool opened = SshFileEditor.Show(owner, layout, address, parent, item.Name, snapshot, async data =>
            {
                Exception failure = null;
                SshFileSnapshot updated = null;
                await RunAsync(async (files, token) =>
                {
                    try { updated = await files.SaveEditAsync(parent, item.Name, snapshot, data, token); }
                    catch (Exception error) { failure = error; throw; }
                }, "正在保存远端文件…");
                if (failure != null) throw failure;
                if (updated == null) throw new IOException("SSH 当前不可用。可以另存本地修改。");
                snapshot = updated;
                saved = true;
            });
            if (!opened)
                InstallerDialog.Inform(owner, "此文件适合下载查看", "在线编辑支持常见文本格式。请选择「下载所选」保存这个文件。", DisplayName(item.Name));
            if (saved && connectionReady && directory == parent) await NavigateAsync(parent);
        }

        internal static string RemoteExtension(string name)
        {
            int dot = name.LastIndexOf('.');
            return dot < 0 ? "" : name.Substring(dot);
        }

        internal static string LocalFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        }

        private async Task DownloadAsync()
        {
            if (!CanTransfer) return;
            var selected = entries.SelectedItems.Cast<SshRemoteEntry>().ToArray();
            if (!selected.Any(entry => entry.IsFile || entry.IsDirectory)) return;
            if (selected.Length != 1 || selected[0].IsDirectory)
            {
                string target = PickFolder("选择批量下载的本地目标文件夹");
                if (target != null) await DownloadBatchAsync(selected, target);
                return;
            }
            await DownloadFileAsync(directory, selected[0], false);
        }

        private async Task DownloadFileAsync(string parent, SshRemoteEntry item, bool open)
        {
            string destination = SshRemoteFiles.Child(parent, item.Name);
            var picker = new SaveFileDialog { Title = open ? "下载并打开本地副本" : "下载文件",
                FileName = LocalFileName(item.Name), OverwritePrompt = false };
            if (open) picker.DefaultExt = RemoteExtension(item.Name);
            while (picker.ShowDialog(owner) == true)
            {
                string local = picker.FileName;
                bool replace = File.Exists(local);
                if (replace && !InstallerDialog.ConfirmReplace(owner, local)) continue;
                await RunAsync(async (files, token) =>
                {
                    await files.DownloadAsync(destination, local, replace, bytes => Report(bytes, item.Bytes, "正在下载"), token);
                    Status("下载完成 · " + Path.GetFileName(local), "Success");
                    if (open && String.Equals(Path.GetExtension(local), RemoteExtension(item.Name), StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            File.WriteAllText(local + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
                            using (Process.Start(new ProcessStartInfo(local) { UseShellExecute = true, Verb = "open" })) { }
                        }
                        catch (Exception error)
                        {
                            if (!SshFileEditor.IsFileError(error)) throw;
                            Status("副本已下载。" + error.Message, "Muted");
                        }
                    }
                }, "正在连接并准备下载…");
                return;
            }
        }

        private async Task UploadAsync()
        {
            if (!CanTransfer) return;
            var picker = new OpenFileDialog { Title = "上传到 " + directory, CheckFileExists = true, Multiselect = true };
            if (picker.ShowDialog(owner) != true) return;
            await UploadBatchAsync(picker.FileNames);
        }

        private async Task UploadFolderAsync()
        {
            if (!CanTransfer) return;
            string selected = PickFolder("选择上传到 " + directory + " 的文件夹");
            if (selected != null) await UploadBatchAsync(new[] { selected });
        }

        private async Task UploadBatchAsync(string[] paths)
        {
            if (!CanTransfer || paths == null || paths.Length == 0) return;
            string target = directory;
            await RunAsync(async (files, token) =>
            {
                var batch = new SshFileBatch(files, (name, bytes, size, done) => ReportBatch(name, bytes, size, done, "正在上传"), token);
                await batch.UploadAsync(target, paths);
                try { await LoadAsync(files, target, token); }
                catch (IOException error) { batch.Result.Note(target, "上传后的列表刷新失败。" + error.Message, false); }
                ShowResult(batch.Result, "上传");
            }, "正在准备上传所选项目…");
        }

        private async Task DownloadBatchAsync(SshRemoteEntry[] selected, string localDirectory)
        {
            if (!CanTransfer) return;
            string target = directory;
            await RunAsync(async (files, token) =>
            {
                var batch = new SshFileBatch(files, (name, bytes, size, done) => ReportBatch(name, bytes, size, done, "正在下载"), token);
                await batch.DownloadAsync(target, selected, localDirectory);
                ShowResult(batch.Result, "下载");
            }, "正在准备下载所选项目…");
        }

        private string PickFolder(string caption)
        {
            try { return LocalFolderPicker.Show(owner, caption); }
            catch (COMException error)
            {
                InstallerDialog.Inform(owner, "无法打开文件夹选择窗口", error.Message);
                return null;
            }
        }

        private void BuildContextMenu()
        {
            var menu = entries.ContextMenu;
            menu.Items.Clear();
            bool selected = entries.SelectedItems.Count > 0;
            bool openFolder = entries.SelectedItems.Count == 1 && Selection != null && Selection.IsDirectory;
            bool openFile = entries.SelectedItems.Count == 1 && Selection != null && Selection.IsFile;
            SshContextMenu.Add(menu, "打开文件夹", CanTransfer && openFolder, async (sender, args) => await OpenSelectedAsync());
            SshContextMenu.Add(menu, "打开文件…", CanTransfer && openFile, async (sender, args) => await OpenSelectedAsync());
            SshContextMenu.Add(menu, "下载所选", Get<Button>("Download").IsEnabled, async (sender, args) => await DownloadAsync());
            SshContextMenu.Add(menu, "复制路径", directory != null, (sender, args) => CopyPaths());
            menu.Items.Add(new Separator());
            SshContextMenu.Add(menu, "上传文件…", CanTransfer, async (sender, args) => await UploadAsync());
            SshContextMenu.Add(menu, "上传文件夹…", CanTransfer, async (sender, args) => await UploadFolderAsync());
            menu.Items.Add(new Separator());
            SshContextMenu.Add(menu, "新建文件夹…", CanTransfer, async (sender, args) => await CreateFolderAsync());
            SshContextMenu.Add(menu, "重命名…", CanTransfer && entries.SelectedItems.Count == 1, async (sender, args) => await RenameAsync());
            SshContextMenu.Add(menu, "删除…", CanTransfer && selected, async (sender, args) => await DeleteAsync());
            SshContextMenu.Add(menu, "快速删除…", CanTransfer && selected, async (sender, args) => await DeleteAsync(true));
            menu.Items.Add(new Separator());
            SshContextMenu.Add(menu, "刷新目录", connectionReady && operation == null, async (sender, args) => await NavigateAsync(directory ?? "/"));
            SshContextMenu.Add(menu, "全选", CanTransfer && entries.Items.Count != 0, (sender, args) => entries.SelectAll());
            if (selected && entries.SelectedItems.Count > 1) SshContextMenu.Add(menu, "取消选择", true, (sender, args) => entries.UnselectAll());
        }

        private async Task CreateFolderAsync()
        {
            if (!CanTransfer) return;
            string target = directory;
            string name = SshDialogs.RemoteName(owner, "新建文件夹", null);
            if (name == null) return;
            await ChangeEntryAsync((files, token) => files.CreateNewDirectoryAsync(target, name, token), target, name,
                "正在新建文件夹…", "已新建文件夹");
        }

        private async Task RenameAsync()
        {
            if (!CanTransfer || entries.SelectedItems.Count != 1 || Selection == null) return;
            string original = Selection.Name;
            string target = directory;
            string name = SshDialogs.RemoteName(owner, "重命名", original);
            if (name == null || String.Equals(original, name, StringComparison.Ordinal)) return;
            await ChangeEntryAsync((files, token) => files.RenameAsync(target, original, name, token), target, name,
                "正在重命名…", "已重命名");
        }

        private Task ChangeEntryAsync(Func<SshRemoteFiles, CancellationToken, Task> change, string folder, string name,
            string activity, string success)
        {
            return RunAsync(async (files, token) =>
            {
                await change(files, token);
                await LoadAsync(files, folder, token);
                var item = entries.Items.OfType<SshRemoteEntry>().FirstOrDefault(entry => entry.Name == name);
                if (item != null)
                {
                    entries.SelectedItem = item;
                    entries.ScrollIntoView(item);
                }
                Status(success + " · " + DisplayName(name), "Success");
            }, activity);
        }

        private async Task DeleteAsync(bool quick = false)
        {
            if (!CanTransfer || entries.SelectedItems.Count == 0) return;
            var destination = getFiles();
            if (destination == null) return;
            string target = directory;
            var selection = entries.SelectedItems.Cast<SshRemoteEntry>().ToArray();
            var names = selection.Take(6).Select(item => "• 「" + DisplayName(item.Name) + "」");
            string suffix = selection.Length > 6 ? "\n另有 " + (selection.Length - 6) + " 项。" : "";
            string descendants = selection.Any(item => item.IsDirectory && !item.IsLink) ? "所选文件夹内的内容也将被删除。" : "";
            string action = quick ? "快速删除" : "删除";
            string scope = "设备 " + destination.DeviceAddress + "\n文件夹 " + DisplayName(target);
            string details = scope + "\n\n" + String.Join("\n", names) + suffix;
            if (!InstallerDialog.Confirm(owner, "确认删除远端项目", action + "所选的 " + selection.Length + " 个远端项目？",
                action, details, descendants + "此操作无法撤销。")) return;
            if (quick)
            {
                await RunAsync((files, token) => DeleteQuickAsync(files, target, selection, token), "正在准备快速删除…");
                return;
            }
            await RunAsync(async (files, token) =>
            {
                int deleted = 0;
                var failures = new System.Collections.Generic.List<string>();
                foreach (var item in selection)
                {
                    token.ThrowIfCancellationRequested();
                    Status("正在删除 " + DisplayName(item.Name) + " · 已完成 " + deleted + " 项", "Accent");
                    try
                    {
                        await files.DeleteEntryAsync(target, item.Name, item.IsDirectory && !item.IsLink, token);
                        deleted++;
                    }
                    catch (IOException error)
                    {
                        token.ThrowIfCancellationRequested();
                        failures.Add(DisplayName(item.Name) + " · " + error.Message);
                    }
                }
                await LoadAsync(files, target, token);
                string summary = "删除结束 · 已处理 " + deleted + " 项" +
                    (failures.Count == 0 ? "" : "，失败 " + failures.Count + " 项");
                Status(summary, failures.Count == 0 ? "Success" : "Error");
                if (failures.Count > 0)
                    Get<TextBlock>("Status").ToolTip = String.Join(Environment.NewLine, failures.Take(6));
            }, "正在准备删除…");
        }

        private async Task DeleteQuickAsync(SshRemoteFiles files, string target, SshRemoteEntry[] selection, CancellationToken token)
        {
            var result = await files.QuickDeleteAsync(target, selection, moved =>
            {
                if (!connectionReady || token.IsCancellationRequested) return;
                entries.ItemsSource = entries.Items.Cast<SshRemoteEntry>().Where(entry => !moved.Staged.Contains(entry.Name)).ToArray();
                ApplySort();
                Status("已移走 " + moved.Staged.Count + " 项，正在清理远端内容…", "Accent");
            }, token);
            await LoadAsync(files, target, token);
            int failed = result.Failed.Count;
            string summary = "快速删除结束 · 已删除 " + result.Staged.Count + " 项";
            if (failed > 0) summary += "，保留 " + failed + " 项";
            Status(summary, failed == 0 ? "Success" : "Error");
            if (failed > 0)
                Get<TextBlock>("Status").ToolTip = String.Join(Environment.NewLine,
                    result.Failed.Take(6).Select(item => DisplayName(item.Key) + " · " + item.Value));
        }

        internal static string DisplayName(string name)
        {
            string text = String.Concat(name.Select(character => Char.IsControl(character) ||
                Char.GetUnicodeCategory(character) == UnicodeCategory.Format ? "\\u" + ((int)character).ToString("x4") : character.ToString()));
            return text.Length <= 148 ? text : text.Substring(0, 147) + "…";
        }

        private void CopyPaths()
        {
            if (directory == null) return;
            string text = entries.SelectedItems.Count == 0 ? directory : String.Join(Environment.NewLine,
                entries.SelectedItems.Cast<SshRemoteEntry>().Select(item => SshRemoteFiles.Child(directory, item.Name)));
            CopyPath(text, entries.SelectedItems.Count == 0 ? "已复制当前目录" : "已复制所选路径");
        }

        private void CopyCurrentDirectory()
        {
            if (directory != null) CopyPath(directory, "已复制当前目录");
        }

        private void CopyPath(string text, string message)
        {
            try { Clipboard.SetText(text); Status(message, "Success"); }
            catch (ExternalException) { Status("剪贴板正被占用，请重试。", "Error"); }
        }

        private void ShowResult(SshBatchResult result, string verb)
        {
            bool hasNotes = result.Failed != 0 || result.Skipped != 0;
            Status(verb + (hasNotes ? "结束" : "完成") + " · " + result.Files + " 个文件，" + result.Directories + " 个文件夹" +
                (hasNotes ? "，跳过 " + result.Skipped + " 项，失败 " + result.Failed + " 项" : ""), hasNotes ? "Muted" : "Success");
            if (hasNotes)
            {
                string details = String.Join(Environment.NewLine, result.Notes);
                Get<TextBlock>("Status").ToolTip = details;
                if (root.IsVisible)
                    InstallerDialog.Inform(owner, "传输结果", Get<TextBlock>("Status").Text, details);
            }
        }

        private void ReportBatch(string name, long bytes, long? total, int completed, string verb)
        {
            progress.IsIndeterminate = !total.HasValue || total.Value == 0;
            if (!progress.IsIndeterminate) progress.Value = Math.Min(100, 100.0 * bytes / total.Value);
            Status(verb + " " + name + " · " + (bytes / 1024.0).ToString("N1") + " KiB · 已完成 " + completed + " 个文件", "Accent");
        }

        private void Report(long bytes, long? total, string activity)
        {
            if (total > 0)
            {
                progress.IsIndeterminate = false;
                progress.Value = Math.Min(100, 100.0 * bytes / total.Value);
            }
            Status(activity + " · " + (bytes / 1024.0).ToString("N1") + " KiB", "Accent");
        }
    }
}
