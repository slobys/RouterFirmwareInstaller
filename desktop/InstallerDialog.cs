using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RouterFirmwareInstaller
{
    internal static class InstallerDialog
    {
        public static Window Create(Window owner, string title, double width)
        {
            var dialog = new Window
            {
                Title = title, Width = width, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = owner == null, WindowStartupLocation = owner == null
                    ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
            };
            if (owner == null)
            {
                var layout = new InstallerLayout(null);
                new InstallerTheme(dialog.Resources).Apply(layout.Theme);
                UiTypography.SetFontResources(dialog, layout);
                dialog.SetResourceReference(Control.FontFamilyProperty, "UiTypeface");
                dialog.SetResourceReference(Control.FontSizeProperty, "UiBodySize");
                dialog.UseLayoutRounding = dialog.SnapsToDevicePixels = true;
                TextOptions.SetTextRenderingMode(dialog, TextRenderingMode.Grayscale);
                dialog.SetResourceReference(TextOptions.TextHintingModeProperty, "UiTextHintingMode");
            }
            else
            {
                dialog.Owner = owner;
                dialog.Resources.MergedDictionaries.Add(owner.Resources);
                UiTypography.ApplyToDetachedSurface(owner, dialog);
            }
            dialog.SetResourceReference(Control.BackgroundProperty, "Panel");
            dialog.SetResourceReference(Control.ForegroundProperty, "Ink");
            dialog.SourceInitialized += (sender, args) => InstallerTheme.ApplyCaption(dialog, dialog);
            return dialog;
        }

        public static bool Confirm(Window owner, string title, string message, string action,
            string details = null, string consequence = null)
        {
            return ShowAlert(owner, title, message, details, consequence, action);
        }

        public static void Inform(Window owner, string title, string message, string details = null)
        {
            ShowAlert(owner, title, message, details, null, null);
        }

        public static bool ConfirmReplace(Window owner, string path)
        {
            return Confirm(owner, "替换本地文件", "这个位置已有同名文件。", "替换文件", path, "原文件的内容将被覆盖。");
        }

        public static void ReportFatal(string title, string message, string details = null)
        {
            try
            {
                if (!Dispatcher.CurrentDispatcher.HasShutdownStarted)
                {
                    Inform(null, title, message, details);
                    return;
                }
            }
            catch (InvalidOperationException) { }
            // The native alert is the recovery path when WPF cannot open a window.
            MessageBox.Show(message + (details == null ? "" : "\n\n" + details), title, MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static bool ShowAlert(Window owner, string title, string message, string details, string consequence, string action)
        {
            var dialog = Create(owner, title, 456);
            dialog.MaxWidth = SystemParameters.WorkArea.Width;
            dialog.MaxHeight = SystemParameters.WorkArea.Height;
            var body = new Grid { Margin = new Thickness(24, 20, 24, 20) };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var heading = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
            heading.SetResourceReference(TextBlock.FontSizeProperty, "UiTitleSize");
            body.Children.Add(heading);

            var copy = new StackPanel { Margin = new Thickness(0, 8, 2, 0) };
            var summary = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            copy.Children.Add(summary);
            if (!String.IsNullOrWhiteSpace(details))
            {
                var text = new TextBox { Text = details, TextWrapping = TextWrapping.Wrap, IsReadOnly = true,
                    Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
                text.SetResourceReference(Control.ForegroundProperty, "Ink");
                AutomationProperties.SetName(text, "详细内容");
                var surface = new Border { Child = text, CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 12, 0, 0) };
                surface.SetResourceReference(Border.BackgroundProperty, "Inset");
                copy.Children.Add(surface);
            }
            if (!String.IsNullOrEmpty(consequence))
            {
                var note = new TextBlock { Text = consequence, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 10, 0, 0) };
                note.SetResourceReference(TextBlock.ForegroundProperty, "Error");
                copy.Children.Add(note);
            }
            var scroll = new ScrollViewer { Content = copy, MaxHeight = 330, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(scroll, 1);
            body.Children.Add(scroll);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 17, 0, 0) };
            var confirm = new Button { Content = action ?? "确定", IsDefault = action == null, IsCancel = action == null,
                MinHeight = 38, MinWidth = 80, Padding = new Thickness(14, 7, 14, 7) };
            var initialFocus = confirm;
            if (action != null)
            {
                var cancel = new Button { Content = "取消", IsCancel = true, MinHeight = 38, MinWidth = 80,
                    Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 8, 0) };
                cancel.Click += (sender, args) => dialog.DialogResult = false;
                buttons.Children.Add(cancel);
                initialFocus = cancel;
            }
            string style = action == null ? "Primary" : "Destructive";
            if (dialog.TryFindResource(style) != null) confirm.SetResourceReference(FrameworkElement.StyleProperty, style);
            else
            {
                confirm.SetResourceReference(Control.BackgroundProperty, "Accent");
                confirm.SetResourceReference(Control.ForegroundProperty, "OnAccent");
            }
            confirm.Click += (sender, args) => dialog.DialogResult = true;
            buttons.Children.Add(confirm);
            Grid.SetRow(buttons, 2);
            body.Children.Add(buttons);
            KeyboardNavigation.SetTabNavigation(body, KeyboardNavigationMode.Cycle);
            FocusManager.SetFocusedElement(dialog, initialFocus);
            dialog.Loaded += (sender, args) => initialFocus.Focus();
            dialog.Content = body;
            return dialog.ShowDialog() == true;
        }
    }
}
