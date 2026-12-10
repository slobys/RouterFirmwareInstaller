using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;
using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class SshFileEditor
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Encoding[] ByteOrderMarks = { new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
            new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true) };
        private static readonly Encoding Chinese = Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

        private readonly Window dialog;
        private readonly TextEditor editor;
        private readonly Button save;
        private readonly Button export;
        private readonly Button close;
        private readonly TextBlock status;
        private readonly Encoding encoding;
        private readonly string name;
        private readonly bool writable;
        private readonly Func<byte[], Task> write;
        private string savedText;
        private bool saving;
        private bool saved;

        public static bool Show(Window owner, InstallerLayout layout, string address, string directory, string name,
            SshFileSnapshot snapshot, Func<byte[], Task> write)
        {
            string text;
            Encoding encoding;
            if (!TryDecode(snapshot.Content, out text, out encoding)) return false;
            var view = new SshFileEditor(owner, layout, address, directory, name, text, encoding, snapshot.Writable, write);
            view.dialog.ShowDialog();
            return true;
        }

        private SshFileEditor(Window owner, InstallerLayout layout, string address, string directory, string name, string text, Encoding encoding,
            bool writable, Func<byte[], Task> write)
        {
            this.name = name;
            this.encoding = encoding;
            this.writable = writable;
            this.write = write;
            savedText = text;
            Size workArea = InstallerLayout.WorkAreaFor(owner);
            var minimum = new Size(Math.Min(540, workArea.Width), Math.Min(350, workArea.Height));
            var openingSize = new Size(
                Math.Max(minimum.Width, Math.Min(layout.FileEditorSize.Width, workArea.Width)),
                Math.Max(minimum.Height, Math.Min(layout.FileEditorSize.Height, workArea.Height)));
            dialog = InstallerDialog.Create(owner, "远端文件编辑", openingSize.Width);
            dialog.SizeToContent = SizeToContent.Manual;
            dialog.ResizeMode = ResizeMode.CanResizeWithGrip;
            dialog.Height = openingSize.Height;
            dialog.MinWidth = minimum.Width;
            dialog.MinHeight = minimum.Height;
            if (layout.FileEditorMaximized) dialog.WindowState = WindowState.Maximized;

            var body = new Grid { Margin = new Thickness(22, 18, 22, 16) };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition());
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            dialog.Content = body;

            string path = SshRemoteFiles.Child(directory, name);
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 13) };
            var title = new TextBlock { Text = SshFilesPane.DisplayName(name), FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name };
            title.SetResourceReference(TextBlock.FontSizeProperty, "UiTitleSize");
            header.Children.Add(title);
            var location = new TextBlock { Text = address + "  ·  " + path, TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = address + "\n" + path, Margin = new Thickness(0, 4, 0, 0) };
            location.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            header.Children.Add(location);
            body.Children.Add(header);

            editor = new TextEditor { Text = text, ShowLineNumbers = true, IsReadOnly = !writable, Padding = new Thickness(8),
                WordWrap = true, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                SyntaxHighlighting = HighlightingManager.Instance.GetDefinitionByExtension(SshFilesPane.RemoteExtension(name)) };
            // AvalonEdit's bundled syntax colors are for a light background.
            if ((bool)dialog.FindResource("DarkTheme")) editor.SyntaxHighlighting = null;
            editor.Options.EnableHyperlinks = false;
            editor.Options.EnableEmailHyperlinks = false;
            editor.SetResourceReference(Control.FontFamilyProperty, "CodeTypeface");
            editor.SetResourceReference(Control.FontSizeProperty, "UiLeadTextSize");
            editor.SetResourceReference(Control.BackgroundProperty, "Panel");
            editor.SetResourceReference(Control.ForegroundProperty, "Ink");
            editor.SetResourceReference(TextEditor.LineNumbersForegroundProperty, "Muted");
            var editMenu = SshContextMenu.Create(dialog);
            SshContextMenu.AddCommand(editMenu, editor.TextArea, "剪切", ApplicationCommands.Cut, "Ctrl+X");
            SshContextMenu.AddCommand(editMenu, editor.TextArea, "复制", ApplicationCommands.Copy, "Ctrl+C");
            SshContextMenu.AddCommand(editMenu, editor.TextArea, "粘贴", ApplicationCommands.Paste, "Ctrl+V");
            editMenu.Items.Add(new Separator());
            SshContextMenu.AddCommand(editMenu, editor.TextArea, "全选", ApplicationCommands.SelectAll, "Ctrl+A");
            editor.TextArea.ContextMenu = editMenu;
            AutomationProperties.SetName(editor, "远端文件内容");
            var frame = new Border { Child = editor, CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1), Padding = new Thickness(2) };
            frame.SetResourceReference(Border.BackgroundProperty, "Panel");
            frame.SetResourceReference(Border.BorderBrushProperty, "Stroke");
            Grid.SetRow(frame, 1);
            body.Children.Add(frame);
            string extension = SshFilesPane.RemoteExtension(name);
            if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase))
                AddMarkdownMode(header, frame);

            var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            footer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8), MinHeight = 19 };
            AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
            footer.Children.Add(status);
            export = new Button { Content = "另存本地…", Margin = new Thickness(0, 0, 8, 0) };
            close = new Button { Content = "关闭", Margin = new Thickness(0, 0, 8, 0) };
            save = new Button { Content = "保存到远端", ToolTip = "Ctrl+S", IsEnabled = false,
                Visibility = writable ? Visibility.Visible : Visibility.Collapsed };
            save.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            actions.Children.Add(export);
            actions.Children.Add(close);
            actions.Children.Add(save);
            Grid.SetRow(actions, 1);
            footer.Children.Add(actions);
            Grid.SetRow(footer, 2);
            body.Children.Add(footer);

            editor.Document.UndoStack.MarkAsOriginalFile();
            editor.Document.UndoStack.PropertyChanged += (sender, args) => { if (args.PropertyName == "IsOriginalFile") UpdateState(); };
            save.Click += async (sender, args) => await SaveAsync();
            export.Click += (sender, args) => Export();
            close.Click += (sender, args) => dialog.Close();
            dialog.PreviewKeyDown += async (sender, args) =>
            {
                if (args.Key != Key.S || Keyboard.Modifiers != ModifierKeys.Control) return;
                args.Handled = true;
                await SaveAsync();
            };
            dialog.Closing += OnClosing;
            dialog.Closing += (sender, args) => { if (!args.Cancel) layout.SaveFileEditor(dialog, owner, openingSize); };
            dialog.Loaded += (sender, args) => { if (editor.IsVisible) editor.Focus(); };
            UpdateState();
        }

        private bool HasChanges { get { return !editor.Document.UndoStack.IsOriginalFile; } }

        private void AddMarkdownMode(StackPanel header, Border frame)
        {
            var preview = new FlowDocumentScrollViewer { IsToolBarVisible = false,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetName(preview, "Markdown 预览内容");
            var content = new Grid();
            frame.Child = content;
            content.Children.Add(editor);
            content.Children.Add(preview);

            var modes = new StackPanel { Orientation = Orientation.Horizontal };
            var readMode = new RadioButton { Content = "预览" };
            var sourceMode = new RadioButton { Content = "源码" };
            modes.Children.Add(readMode);
            modes.Children.Add(sourceMode);
            var picker = new Border { Child = modes, HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 10, 0, 0) };
            picker.SetResourceReference(FrameworkElement.StyleProperty, "SegmentedGroup");
            header.Children.Add(picker);

            string rendered = null;
            readMode.Checked += (sender, args) =>
            {
                string current = editor.Text;
                if (!String.Equals(current, rendered, StringComparison.Ordinal))
                {
                    preview.Document = MarkdownPreview.Render(dialog, current);
                    rendered = current;
                }
                editor.Visibility = Visibility.Collapsed;
                preview.Visibility = Visibility.Visible;
            };
            sourceMode.Checked += (sender, args) =>
            {
                preview.Visibility = Visibility.Collapsed;
                editor.Visibility = Visibility.Visible;
                editor.Focus();
            };
            readMode.IsChecked = true;
        }

        private void UpdateState()
        {
            save.IsEnabled = writable && !saving && HasChanges;
            if (saving) return;
            string format = encoding.CodePage == 54936 ? "GB18030" : encoding.WebName.ToUpperInvariant();
            ShowStatus((!writable ? "只读" : HasChanges ? "有未保存的修改" : saved ? "已保存到远端" : "可以编辑") +
                "  ·  " + format, saved && !HasChanges ? "Success" : "Muted");
        }

        private void ShowStatus(string message, string tone)
        {
            status.Text = message;
            status.SetResourceReference(TextBlock.ForegroundProperty, tone);
        }

        private async Task SaveAsync()
        {
            if (!writable || saving || !HasChanges) return;
            string text = editor.Text;
            if (text == savedText)
            {
                editor.Document.UndoStack.MarkAsOriginalFile();
                UpdateState();
                return;
            }
            saving = true;
            editor.IsReadOnly = true;
            export.IsEnabled = close.IsEnabled = save.IsEnabled = false;
            ShowStatus("正在保存到远端…", "Accent");
            string failure = null;
            try
            {
                await write(Encode(text));
                savedText = text;
                saved = true;
                editor.Document.UndoStack.MarkAsOriginalFile();
            }
            catch (OperationCanceledException) { failure = "保存已取消。"; }
            catch (Exception error)
            {
                if (!IsFileError(error)) throw;
                failure = error.Message;
            }
            finally
            {
                saving = false;
                editor.IsReadOnly = false;
                export.IsEnabled = close.IsEnabled = true;
                UpdateState();
                if (failure != null) ShowStatus(failure, "Error");
            }
        }

        private void OnClosing(object sender, CancelEventArgs args)
        {
            args.Cancel = saving || (HasChanges && editor.Text != savedText &&
                !InstallerDialog.Confirm(dialog, "有未保存的修改", "关闭后，本次修改会丢失。", "放弃修改", name));
        }

        private void Export()
        {
            var picker = new SaveFileDialog { Title = "另存远端文件到本地", FileName = SshFilesPane.LocalFileName(name), OverwritePrompt = false };
            while (picker.ShowDialog(dialog) == true)
            {
                string path = picker.FileName;
                bool replace = File.Exists(path);
                if (replace && !InstallerDialog.ConfirmReplace(dialog, path)) continue;
                try
                {
                    byte[] data = Encode(editor.Text);
                    string staged = Path.Combine(Path.GetDirectoryName(path), ".router-edit-" + Guid.NewGuid().ToString("N") + ".tmp");
                    try
                    {
                        using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
                            stream.Write(data, 0, data.Length);
                        if (replace) File.Replace(staged, path, null);
                        else File.Move(staged, path);
                    }
                    finally { File.Delete(staged); }
                    ShowStatus("已另存到本地。", "Success");
                }
                catch (Exception error)
                {
                    if (!IsFileError(error)) throw;
                    ShowStatus(error.Message, "Error");
                }
                return;
            }
        }

        private byte[] Encode(string text)
        {
            return encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        }

        internal static bool IsFileError(Exception error)
        {
            return error is IOException || error is InvalidOperationException || error is UnauthorizedAccessException ||
                error is ArgumentException || error is Win32Exception;
        }

        internal static bool TryDecode(byte[] data, out string text, out Encoding encoding)
        {
            encoding = ByteOrderMarks.FirstOrDefault(mark => data.Take(mark.GetPreamble().Length).SequenceEqual(mark.GetPreamble()));
            if (encoding != null) return Decode(data, encoding, encoding.GetPreamble().Length, out text);
            encoding = Utf8;
            try { return IsText(text = Utf8.GetString(data)); }
            catch (DecoderFallbackException)
            {
                encoding = Chinese;
                return Decode(data, encoding, 0, out text);
            }
        }

        private static bool Decode(byte[] data, Encoding encoding, int offset, out string text)
        {
            try { return IsText(text = encoding.GetString(data, offset, data.Length - offset)); }
            catch (DecoderFallbackException) { text = null; return false; }
        }

        private static bool IsText(string text)
        {
            return text.All(ch => !Char.IsControl(ch) || ch == '\t' || ch == '\r' || ch == '\n' || ch == '\f');
        }
    }
}
