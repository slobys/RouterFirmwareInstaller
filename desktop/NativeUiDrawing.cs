using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RouterFirmwareInstaller
{
    public sealed class NativeLabelPresenter : ContentPresenter
    {
        private static readonly DataTemplate LabelTemplate = CreateLabelTemplate();

        protected override DataTemplate ChooseTemplate()
        {
            string label = Content as string;
            if (label == null || ContentTemplate != null || ContentTemplateSelector != null ||
                !String.IsNullOrEmpty(ContentStringFormat) || (RecognizesAccessKey && label.IndexOf('_') >= 0) ||
                TryFindResource(new DataTemplateKey(typeof(string))) != null)
                return base.ChooseTemplate();
            return LabelTemplate;
        }

        private static DataTemplate CreateLabelTemplate()
        {
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetValue(NativeUiDrawing.EnabledProperty, true);
            text.SetBinding(TextBlock.TextProperty, new Binding());
            text.SetBinding(TextBlock.ForegroundProperty, new Binding
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(ContentPresenter), 1),
                Path = new PropertyPath(TextElement.ForegroundProperty)
            });
            return new DataTemplate { VisualTree = text };
        }
    }

    public static class NativeUiDrawing
    {
        public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(NativeUiDrawing), new PropertyMetadata(false, Toggle));
        private static readonly DependencyProperty StateProperty =
            DependencyProperty.RegisterAttached("State", typeof(LabelState), typeof(NativeUiDrawing));

        public static bool GetEnabled(DependencyObject element) { return (bool)element.GetValue(EnabledProperty); }
        public static void SetEnabled(DependencyObject element, bool value) { element.SetValue(EnabledProperty, value); }

        private static void Toggle(DependencyObject element, DependencyPropertyChangedEventArgs args)
        {
            var text = element as TextBlock;
            if (text == null) return;
            var state = (LabelState)text.GetValue(StateProperty);
            if ((bool)args.NewValue)
            {
                if (state == null) text.SetValue(StateProperty, new LabelState(text));
            }
            else if (state != null)
            {
                state.Dispose();
                text.ClearValue(StateProperty);
            }
        }

        private sealed class LabelState : IDisposable
        {
            private static readonly DependencyProperty[] LayoutProperties =
            {
                TextBlock.TextProperty, TextBlock.FontFamilyProperty, TextBlock.FontSizeProperty,
                TextBlock.FontWeightProperty, TextBlock.FontStyleProperty, TextBlock.FontStretchProperty,
                TextBlock.ForegroundProperty, TextBlock.TextWrappingProperty, TextBlock.TextTrimmingProperty,
                TextBlock.TextAlignmentProperty, TextBlock.PaddingProperty, TextBlock.BackgroundProperty
            };
            private readonly TextBlock text;
            private AdornerLayer layer;
            private NativeLabelAdorner label;
            private DispatcherOperation pending;
            private Brush foreground;
            private DpiScale scale;

            public LabelState(TextBlock text)
            {
                this.text = text;
                text.Loaded += OnLoaded;
                text.Unloaded += OnUnloaded;
                if (text.IsLoaded) OnLoaded(text, new RoutedEventArgs());
            }

            private void OnLoaded(object sender, RoutedEventArgs args)
            {
                if (label != null || text.ReadLocalValue(UIElement.OpacityProperty) != DependencyProperty.UnsetValue || text.Opacity != 1) return;
                layer = AdornerLayer.GetAdornerLayer(text);
                if (layer == null) return;
                label = new NativeLabelAdorner(text);
                layer.Add(label);
                foreach (DependencyProperty property in LayoutProperties)
                    DependencyPropertyDescriptor.FromProperty(property, typeof(TextBlock)).AddValueChanged(text, Queue);
                text.SizeChanged += Queue;
                text.IsVisibleChanged += OnVisibleChanged;
                text.IsEnabledChanged += OnVisibleChanged;
                text.LayoutUpdated += CheckDpi;
                Queue(text, EventArgs.Empty);
            }

            private void CheckDpi(object sender, EventArgs args)
            {
                DpiScale current = VisualTreeHelper.GetDpi(text);
                if (current.DpiScaleX != scale.DpiScaleX || current.DpiScaleY != scale.DpiScaleY) Queue(text, EventArgs.Empty);
            }

            private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs args) { Queue(text, EventArgs.Empty); }

            private void Queue(object sender, EventArgs args)
            {
                scale = VisualTreeHelper.GetDpi(text);
                if (pending != null) return;
                if (label != null && label.HasNativePixels)
                {
                    label.ClearPixels();
                    text.SetCurrentValue(UIElement.OpacityProperty, 1.0);
                }
                pending = text.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(Refresh));
            }

            private void Refresh()
            {
                pending = null;
                if (label == null) return;
                if (!ReferenceEquals(foreground, text.Foreground))
                {
                    if (foreground != null && !foreground.IsFrozen) foreground.Changed -= Queue;
                    foreground = text.Foreground;
                    if (foreground != null && !foreground.IsFrozen) foreground.Changed += Queue;
                }
                label.Refresh(scale);
                double opacity = label.HasNativePixels ? 0 : 1;
                if (text.Opacity != opacity) text.SetCurrentValue(UIElement.OpacityProperty, opacity);
            }

            private void OnUnloaded(object sender, RoutedEventArgs args)
            {
                if (label == null) return;
                if (pending != null) pending.Abort();
                pending = null;
                text.SizeChanged -= Queue;
                text.IsVisibleChanged -= OnVisibleChanged;
                text.IsEnabledChanged -= OnVisibleChanged;
                text.LayoutUpdated -= CheckDpi;
                foreach (DependencyProperty property in LayoutProperties)
                    DependencyPropertyDescriptor.FromProperty(property, typeof(TextBlock)).RemoveValueChanged(text, Queue);
                if (foreground != null && !foreground.IsFrozen) foreground.Changed -= Queue;
                foreground = null;
                layer.Remove(label);
                label = null;
                layer = null;
                text.ClearValue(UIElement.OpacityProperty);
            }

            public void Dispose()
            {
                OnUnloaded(text, new RoutedEventArgs());
                text.Loaded -= OnLoaded;
                text.Unloaded -= OnUnloaded;
            }
        }

        private sealed class NativeLabelAdorner : Adorner
        {
            private BitmapSource image;
            private Rect location;

            public NativeLabelAdorner(TextBlock text) : base(text)
            {
                IsHitTestVisible = false;
                IsClipEnabled = true;
            }

            public bool HasNativePixels { get { return image != null; } }

            public void ClearPixels()
            {
                image = null;
                InvalidateVisual();
            }

            public void Refresh(DpiScale dpi)
            {
                image = DrawNative((TextBlock)AdornedElement, dpi, out location);
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawing)
            {
                if (image != null) drawing.DrawImage(image, location);
            }

            private static BitmapSource DrawNative(TextBlock text, DpiScale dpi, out Rect target)
            {
                target = Rect.Empty;
                if (!text.IsVisible || text.Background != null || VisualTreeHelper.GetChildrenCount(text) != 0) return null;
                for (DependencyObject ancestor = VisualTreeHelper.GetParent(text); ancestor != null;
                    ancestor = VisualTreeHelper.GetParent(ancestor))
                {
                    var element = ancestor as UIElement;
                    if (element != null && (element.Opacity != 1 || element.OpacityMask != null || element.Effect != null))
                        return null;
                }
                Drawing glyphs = VisualTreeHelper.GetDrawing(text);
                if (glyphs == null || glyphs.Bounds.IsEmpty) return null;
                Rect bounds = glyphs.Bounds;
                int x = (int)Math.Floor(bounds.X * dpi.DpiScaleX) - 1;
                int y = (int)Math.Floor(bounds.Y * dpi.DpiScaleY) - 1;
                int width = (int)Math.Ceiling(bounds.Right * dpi.DpiScaleX) - x + 1;
                int height = (int)Math.Ceiling(bounds.Bottom * dpi.DpiScaleY) - y + 1;
                // Keep rich documents and very large text surfaces on their existing drawing path.
                if (width < 1 || height < 1 || (long)width * height > 1000000) return null;
                target = new Rect(x / dpi.DpiScaleX, y / dpi.DpiScaleY, width / dpi.DpiScaleX, height / dpi.DpiScaleY);
                var spans = new List<TerminalGlyphSpan>();
                if (!TerminalNativeTextLayer.Collect(null, glyphs, new Vector(-target.X, -target.Y), spans) || spans.Count == 0) return null;
                Color ink = spans[0].Color;
                foreach (TerminalGlyphSpan span in spans)
                {
                    if (span.Color != ink) return null;
                    span.Color = Colors.White;
                }
                var pixels = new byte[width * height * 4];
                try
                {
                    // Sample native subpixel coverage on an opaque black mask, then use it as neutral alpha.
                    using (var raster = new TerminalNativeRaster(width, height))
                        if (!raster.Compose(pixels, spans, dpi)) return null;
                }
                catch (InvalidOperationException) { return null; }
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    int coverage = (pixels[i] + pixels[i + 1] + pixels[i + 2] + 1) / 3;
                    pixels[i] = (byte)((ink.B * coverage + 127) / 255);
                    pixels[i + 1] = (byte)((ink.G * coverage + 127) / 255);
                    pixels[i + 2] = (byte)((ink.R * coverage + 127) / 255);
                    pixels[i + 3] = (byte)coverage;
                }
                var bitmap = BitmapSource.Create(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Pbgra32, null, pixels, width * 4);
                bitmap.Freeze();
                return bitmap;
            }
        }
    }
}
