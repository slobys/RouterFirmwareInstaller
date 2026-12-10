using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace RouterFirmwareInstaller
{
    internal sealed class TerminalAppearance
    {
        private static readonly string[] BackgroundNames = { "跟随主题", "深海蓝", "石墨黑", "自定义图片" };
        private static readonly Brush Blue = new LinearGradientBrush(
            Color.FromRgb(18, 32, 47), Color.FromRgb(39, 71, 88), new Point(0, 1), new Point(0.85, 0));
        private static readonly Brush Graphite = new SolidColorBrush(Color.FromRgb(25, 29, 35));
        private static readonly Brush ImageBase = new SolidColorBrush(Color.FromRgb(14, 23, 32));
        private static readonly SolidColorBrush SoftWhite = BrushOf(0xD6DDE5);
        private static readonly Brush DarkSelection = new SolidColorBrush(Color.FromRgb(52, 88, 111));
        private static readonly string[] SyntaxNames = { "Green", "Blue", "Purple", "Red", "Amber", "Muted", "Address", "Path", "Success" };
        private static readonly Brush[] DarkSyntax = { BrushOf(0x9DE8BC), BrushOf(0xA6D4FF), BrushOf(0xE0C7FF),
            BrushOf(0xFFBBBB), BrushOf(0xFFDEA2), BrushOf(0xB9CEDC), BrushOf(0xF4766D), BrushOf(0xE7BA9D), BrushOf(0x009F6B) };

        public int Background { get; set; }
        public string ImagePath { get; set; }
        public string TextColor { get; set; }
        public bool Monochrome { get; set; }

        private bool FollowsTheme { get { return Background < 1 || Background >= BackgroundNames.Length; } }

        public void Apply(Window owner, bool darkTheme)
        {
            var image = Background == 3 ? LoadImage(ImagePath) : null;
            var resources = owner.Resources;
            var background = Surface(owner, image);
            bool darkTerminal = !FollowsTheme || darkTheme;
            // Pixel-aligned advances keep the monospaced transcript sharp at fractional display scaling.
            resources["TerminalOutputTextFormattingMode"] = TextFormattingMode.Display;
            resources["TerminalSurface"] = background;
            resources["TerminalImage"] = ImageLayer(image);
            resources["TerminalInk"] = Foreground(owner, darkTheme);
            resources["TerminalSelection"] = FollowsTheme ? owner.FindResource("Pressed") : DarkSelection;
            resources["TerminalSelectedInk"] = FollowsTheme ? owner.FindResource("Ink") : SoftWhite;
            resources["TerminalDark"] = darkTerminal;
            resources["TerminalMonochrome"] = Monochrome;
            for (int i = 0; i < SyntaxNames.Length; i++)
                resources["TerminalSyntax" + SyntaxNames[i]] = FollowsTheme
                    ? owner.FindResource("Syntax" + SyntaxNames[i]) : DarkSyntax[i];
        }

        private Brush Surface(Window owner, ImageSource image)
        {
            if (FollowsTheme) return (Brush)owner.FindResource("Inset");
            if (Background == 2) return Graphite;
            return image == null ? Blue : ImageBase;
        }

        private SolidColorBrush Foreground(Window owner, bool darkTheme)
        {
            Color color;
            return TryParseColor(TextColor, out color) ? new SolidColorBrush(color) :
                FollowsTheme && !darkTheme ? (SolidColorBrush)owner.FindResource("Ink") : SoftWhite;
        }

        private static string HexColor(Color color)
        {
            return String.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
        }

        internal static bool IsTextColor(string value)
        {
            Color color;
            return TryParseColor(value, out color);
        }

        private static bool TryParseColor(string value, out Color color)
        {
            int rgb;
            if (value != null && value.Length == 7 && value[0] == '#' &&
                Int32.TryParse(value.Substring(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb))
            {
                color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                return true;
            }
            color = Colors.Transparent;
            return false;
        }

        private static SolidColorBrush BrushOf(int rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }

        private static Brush ImageLayer(ImageSource image)
        {
            if (image == null) return Brushes.Transparent;
            return new ImageBrush(image) { Stretch = Stretch.UniformToFill, Opacity = 0.28 };
        }

        private static ImageSource LoadImage(string path)
        {
            if (String.IsNullOrEmpty(path)) return null;
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (stream.Length > 25 * 1024 * 1024) return null;
                    var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames[0];
                    int width = frame.PixelWidth, height = frame.PixelHeight;
                    if (width <= 0 || height <= 0 || (long)width * height > 50000000) return null;
                    stream.Position = 0;
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.StreamSource = stream;
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    if (width >= height) image.DecodePixelWidth = Math.Min(width, 1920);
                    else image.DecodePixelHeight = Math.Min(height, 1920);
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (InvalidOperationException) { }
            catch (FileFormatException) { }
            return null;
        }

        public TerminalAppearance Edit(Window owner, Window dialog, bool darkTheme)
        {
            var next = new TerminalAppearance { Background = FollowsTheme ? 0 : Background, ImagePath = ImagePath,
                TextColor = TextColor, Monochrome = Monochrome };
            var body = new StackPanel { Margin = new Thickness(20) };
            var backgrounds = new ComboBox { ItemsSource = BackgroundNames, SelectedIndex = next.Background, MinHeight = 32 };
            AddField(body, "会话背景", backgrounds);

            var mutedStyle = (Style)owner.FindResource("SecondaryText");
            var imageName = new TextBlock { Style = mutedStyle, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(10, 0, 0, 0) };
            var chooseImage = new Button { Content = "选择图片…", MinHeight = 32 };
            var imageField = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            imageField.Children.Add(chooseImage);
            imageField.Children.Add(imageName);
            body.Children.Add(imageField);

            var colorField = new DockPanel { LastChildFill = true };
            var hex = new TextBox { Text = TextColor ?? "", MaxLength = 7, Padding = new Thickness(8, 4, 8, 4),
                VerticalContentAlignment = VerticalAlignment.Center, Style = (Style)owner.FindResource("InputField") };
            var chooseColor = new Button { Content = "选颜色…", MinHeight = 32, Margin = new Thickness(8, 0, 0, 0) };
            var resetColor = new Button { Content = "默认", MinHeight = 32, Margin = new Thickness(8, 0, 0, 0) };
            var softWhite = new Button { Content = "柔和白", MinHeight = 32, Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "适用于深色会话背景" };
            foreach (var button in new[] { chooseImage, chooseColor, resetColor, softWhite })
                button.SetResourceReference(Control.FontSizeProperty, "UiLabelSize");
            ToolTipService.SetShowOnDisabled(softWhite, true);
            DockPanel.SetDock(resetColor, Dock.Right);
            DockPanel.SetDock(chooseColor, Dock.Right);
            DockPanel.SetDock(softWhite, Dock.Right);
            colorField.Children.Add(resetColor);
            colorField.Children.Add(chooseColor);
            colorField.Children.Add(softWhite);
            colorField.Children.Add(hex);
            AutomationProperties.SetName(hex, "文字颜色十六进制");
            AddField(body, "文字颜色", colorField, 14);
            var highlight = new CheckBox { Content = "保留语法和终端高亮", IsChecked = !Monochrome,
                Margin = new Thickness(0, 10, 0, 14) };
            body.Children.Add(highlight);

            var preview = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true };
            var layers = new Grid();
            var picture = new Border();
            var prompt = new Run("user@nas:~$ ");
            var sample = new TextBlock { FontFamily = (FontFamily)owner.FindResource("CodeTypeface"),
                Padding = new Thickness(12), TextWrapping = TextWrapping.Wrap };
            sample.SetResourceReference(TextBlock.FontSizeProperty, "TerminalFontSize");
            sample.SetResourceReference(TextOptions.TextFormattingModeProperty, "TerminalOutputTextFormattingMode");
            sample.Inlines.Add(prompt);
            sample.Inlines.Add(new Run("pwd"));
            sample.Inlines.Add(new LineBreak());
            sample.Inlines.Add(new Run("/home/user"));
            layers.Children.Add(picture);
            layers.Children.Add(sample);
            preview.Child = layers;
            body.Children.Add(preview);

            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
                Foreground = (Brush)owner.FindResource("Error"), Visibility = Visibility.Collapsed };
            body.Children.Add(error);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) });
            var save = new Button { Content = "保存", IsDefault = true, Style = (Style)owner.FindResource("Primary") };
            buttons.Children.Add(save);
            body.Children.Add(buttons);
            dialog.Content = body;

            var image = LoadImage(next.ImagePath);
            Action previewChanges = () =>
            {
                next.Background = Math.Max(0, backgrounds.SelectedIndex);
                next.TextColor = hex.Text.Trim();
                next.Monochrome = highlight.IsChecked != true;
                bool useImage = next.Background == 3;
                imageField.Visibility = useImage ? Visibility.Visible : Visibility.Collapsed;
                imageName.Text = image == null ? "PNG、JPG 或 BMP" : Path.GetFileName(next.ImagePath);
                preview.Background = next.Surface(owner, useImage ? image : null);
                picture.Background = ImageLayer(useImage ? image : null);
                softWhite.IsEnabled = !next.FollowsTheme || darkTheme;
                sample.Foreground = next.Foreground(owner, darkTheme);
                prompt.Foreground = next.Monochrome ? sample.Foreground :
                    next.FollowsTheme ? (Brush)owner.FindResource("SyntaxGreen") : DarkSyntax[0];
                error.Visibility = Visibility.Collapsed;
            };
            backgrounds.SelectionChanged += (sender, args) => previewChanges();
            hex.TextChanged += (sender, args) => previewChanges();
            highlight.Checked += (sender, args) => previewChanges();
            highlight.Unchecked += (sender, args) => previewChanges();
            chooseImage.Click += (sender, args) =>
            {
                var picker = new OpenFileDialog { Title = "选择会话背景图片", CheckFileExists = true,
                    Filter = "图片 (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp" };
                if (picker.ShowDialog(dialog) != true) return;
                var selected = LoadImage(picker.FileName);
                if (selected == null)
                {
                    error.Text = "无法读取这张图片。请选用有效的 PNG、JPG 或 BMP，文件不超过 25 MB。";
                    error.Visibility = Visibility.Visible;
                    return;
                }
                next.ImagePath = picker.FileName;
                image = selected;
                previewChanges();
            };
            chooseColor.Click += (sender, args) =>
            {
                var current = next.Foreground(owner, darkTheme).Color;
                var selected = PickColor(dialog, current, preview.Background);
                if (selected.HasValue) hex.Text = HexColor(selected.Value);
            };
            resetColor.Click += (sender, args) => hex.Clear();
            softWhite.Click += (sender, args) =>
            {
                hex.Text = HexColor(SoftWhite.Color);
                highlight.IsChecked = true;
            };
            save.Click += (sender, args) =>
            {
                Color color;
                if (next.TextColor.Length > 0 && !TryParseColor(next.TextColor, out color))
                {
                    error.Text = "请输入六位十六进制颜色，例如 #D6DDE5，或点击「默认」。";
                    error.Visibility = Visibility.Visible;
                    hex.Focus();
                }
                else if (next.Background == 3 && image == null)
                {
                    error.Text = "请选择一张背景图片。";
                    error.Visibility = Visibility.Visible;
                    chooseImage.Focus();
                }
                else dialog.DialogResult = true;
            };
            previewChanges();
            return dialog.ShowDialog() == true ? next : null;
        }

        private static void AddField(StackPanel body, string label, FrameworkElement field, double top = 0)
        {
            body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, top, 0, 5) });
            AutomationProperties.SetName(field, label);
            body.Children.Add(field);
        }

        private static Color? PickColor(Window owner, Color initial, Brush background)
        {
            var dialog = InstallerDialog.Create(owner, "选择会话文字颜色", 390);
            var body = new StackPanel { Margin = new Thickness(22) };
            dialog.Content = body;

            var example = new TextBlock { Text = "Aa 会话文字预览", FontWeight = FontWeights.SemiBold };
            example.SetResourceReference(TextBlock.FontSizeProperty, "UiMinorHeadingSize");
            var preview = new Border { Background = background, Child = example, CornerRadius = new CornerRadius(9),
                Padding = new Thickness(12), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 12) };
            preview.SetResourceReference(Border.BorderBrushProperty, "ControlStroke");
            body.Children.Add(preview);

            var palette = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            var hex = new TextBox { Text = HexColor(initial), MaxLength = 7, CharacterCasing = CharacterCasing.Upper };
            hex.SetResourceReference(FrameworkElement.StyleProperty, "InputField");
            foreach (int rgb in new[] { 0x202837, 0xD6DDE5, 0xFFFFFF, 0x9FC9FF, 0x9BE0B1, 0xF7CC86, 0xFFACAF, 0xD4B5FF })
            {
                var brush = BrushOf(rgb);
                string value = HexColor(brush.Color);
                var swatch = new Border { Background = brush, Width = 19, Height = 19,
                    CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1) };
                swatch.SetResourceReference(Border.BorderBrushProperty, "Stroke");
                var button = new Button { Content = swatch, Width = 36, MinHeight = 36, Padding = new Thickness(0),
                    Margin = new Thickness(0, 0, 5, 5), ToolTip = value };
                AutomationProperties.SetName(button, "颜色 " + value);
                button.Click += (sender, args) => hex.Text = value;
                palette.Children.Add(button);
            }
            body.Children.Add(palette);
            AddField(body, "颜色代码", hex);
            var note = new TextBlock { Text = "格式为 #RRGGBB", Margin = new Thickness(0, 4, 0, 0) };
            body.Children.Add(note);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
            var use = new Button { Content = "使用颜色", IsDefault = true };
            use.SetResourceReference(FrameworkElement.StyleProperty, "Primary");
            actions.Children.Add(cancel);
            actions.Children.Add(use);
            body.Children.Add(actions);
            Color choice = initial;
            Action update = () =>
            {
                Color color;
                use.IsEnabled = TryParseColor(hex.Text.Trim(), out color);
                note.SetResourceReference(TextBlock.ForegroundProperty, use.IsEnabled ? "Muted" : "Error");
                if (!use.IsEnabled) return;
                choice = color;
                example.Foreground = new SolidColorBrush(color);
            };
            hex.TextChanged += (sender, args) => update();
            use.Click += (sender, args) => dialog.DialogResult = true;
            dialog.Loaded += (sender, args) => { hex.Focus(); hex.SelectAll(); };
            update();
            return dialog.ShowDialog() == true ? (Color?)choice : null;
        }
    }
}
