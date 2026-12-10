using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RouterFirmwareInstaller
{
    public static class SshContextMenu
    {
        public static readonly DependencyProperty UseTextMenuProperty = DependencyProperty.RegisterAttached(
            "UseTextMenu", typeof(bool), typeof(SshContextMenu), new PropertyMetadata(false, OnUseTextMenuChanged));

        public static bool GetUseTextMenu(DependencyObject control) { return (bool)control.GetValue(UseTextMenuProperty); }
        public static void SetUseTextMenu(DependencyObject control, bool value) { control.SetValue(UseTextMenuProperty, value); }

        private static void OnUseTextMenuChanged(DependencyObject element, DependencyPropertyChangedEventArgs args)
        {
            var control = (Control)element;
            if ((bool)args.NewValue)
            {
                // Attach once the owner is available, before the first context-menu request.
                control.Loaded += AttachTextMenu;
                if (control.IsLoaded) AttachTextMenu(control, null);
            }
            else control.Loaded -= AttachTextMenu;
        }

        private static void AttachTextMenu(object sender, RoutedEventArgs args)
        {
            var control = (Control)sender;
            var source = DependencyPropertyHelper.GetValueSource(control, FrameworkElement.ContextMenuProperty).BaseValueSource;
            if (!ContextMenuService.GetIsEnabled(control) ||
                (source != BaseValueSource.Default && source != BaseValueSource.DefaultStyle)) return;
            var owner = Window.GetWindow(control);
            if (owner == null || !(owner.TryFindResource("ThemedContextMenu") is Style)) return;

            var textBox = control as TextBoxBase;
            bool password = control is PasswordBox;
            bool editable = textBox != null && !textBox.IsReadOnly;
            var menu = Create(owner);
            if (editable) AddCommand(menu, control, "剪切", ApplicationCommands.Cut, "Ctrl+X");
            if (!password) AddCommand(menu, control, "复制", ApplicationCommands.Copy, "Ctrl+C");
            if (editable || password) AddCommand(menu, control, "粘贴", ApplicationCommands.Paste, "Ctrl+V");
            if (!password)
            {
                menu.Items.Add(new Separator());
                AddCommand(menu, control, "全选", ApplicationCommands.SelectAll, "Ctrl+A");
            }
            if (textBox != null)
                textBox.SetCurrentValue(TextBoxBase.IsInactiveSelectionHighlightEnabledProperty, true);
            control.ContextMenu = menu;
        }

        internal static ContextMenu Create(Window owner, bool roomier = false)
        {
            var menu = new ContextMenu { Style = (Style)owner.FindResource("ThemedContextMenu") };
            UiTypography.ApplyToDetachedSurface(owner, menu);
            menu.Resources.MergedDictionaries.Add(owner.Resources);
            menu.SetResourceReference(Control.BackgroundProperty, "Panel");
            menu.SetResourceReference(Control.ForegroundProperty, "Ink");
            menu.SetResourceReference(Control.BorderBrushProperty, "Stroke");
            var row = new Style(typeof(MenuItem), (Style)owner.FindResource("FlatMenuItem"));
            row.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, roomier ? 26d : 24d));
            menu.Resources[typeof(MenuItem)] = row;
            menu.Resources[typeof(Separator)] = owner.FindResource("ThemedMenuSeparator");
            menu.Resources[MenuItem.SeparatorStyleKey] = owner.FindResource("ThemedMenuSeparator");
            return menu;
        }

        internal static MenuItem Add(ContextMenu menu, string caption, bool enabled, RoutedEventHandler handler)
        {
            var option = new MenuItem { Header = caption, IsEnabled = enabled };
            option.Click += handler;
            menu.Items.Add(option);
            return option;
        }

        internal static void AddCommand(ContextMenu menu, IInputElement target, string caption, RoutedCommand command, string shortcut)
        {
            menu.Items.Add(new MenuItem { Header = caption, Command = command, CommandTarget = target, InputGestureText = shortcut });
        }
    }
}
