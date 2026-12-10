using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace RouterFirmwareInstaller
{
    internal sealed class TerminalNativeTextLayer : FrameworkElement
    {
        private readonly TextArea area;
        private readonly TextView view;
        private readonly UIElement source;
        private readonly Border surface, picture;
        private readonly double columnScale;
        private readonly DrawingVisual backdrop = new DrawingVisual();
        private RenderTargetBitmap background;
        private WriteableBitmap image;
        private TerminalNativeRaster raster;
        private byte[] pixels;
        private bool grayscale;
        private bool queued;

        public TerminalNativeTextLayer(TextArea area, UIElement source, Border surface, Border picture, double columnScale)
        {
            this.area = area;
            view = area.TextView;
            this.source = source;
            this.surface = surface;
            this.picture = picture;
            this.columnScale = columnScale;
            IsHitTestVisible = false;
            view.VisualLinesChanged += (sender, args) => RequestFrame();
            view.ScrollOffsetChanged += (sender, args) => RequestFrame();
            view.SizeChanged += (sender, args) => RequestFrame();
            area.SelectionChanged += (sender, args) => RequestFrame();
            view.IsVisibleChanged += (sender, args) =>
            {
                if (view.IsVisible) RequestFrame();
                else ReleaseFrame();
            };
            view.Unloaded += (sender, args) => ReleaseFrame();
        }

        public void RequestFrame()
        {
            if (queued || !view.IsVisible) return;
            queued = true;
            CompositionTarget.Rendering += DrawFrame;
        }

        private void StopQueue()
        {
            if (!queued) return;
            queued = false;
            CompositionTarget.Rendering -= DrawFrame;
        }

        private void ReleaseFrame()
        {
            StopQueue();
            if (raster != null) raster.Dispose();
            raster = null;
            pixels = null;
            background = null;
            image = null;
            source.Opacity = 1;
            InvalidateVisual();
        }

        private void DrawFrame(object sender, EventArgs args)
        {
            StopQueue();
            if (!view.IsVisible || !view.VisualLinesValid || ActualWidth < 1 || ActualHeight < 1) return;
            // Space the glyph origins in device pixels. GDI still draws each glyph at the vertical DPI.
            var screenDpi = VisualTreeHelper.GetDpi(this);
            var dpi = new DpiScale(screenDpi.DpiScaleX * columnScale, screenDpi.DpiScaleY);
            int width = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
            int height = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
            try
            {
                bool dark = Equals(view.TryFindResource("TerminalDark"), true);
                EnsureBuffers(width, height, dpi, dark);
                var spans = new List<TerminalGlyphSpan>();
                bool supported = true;
                using (DrawingContext drawing = backdrop.RenderOpen())
                {
                    DrawSurface(drawing, surface);
                    DrawSurface(drawing, picture);
                    DrawSurface(drawing, view);
                    DrawSelection(drawing);
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
                    {
                        var line = (Visual)VisualTreeHelper.GetChild(source, i);
                        Point offset = line.TransformToAncestor(view).Transform(new Point());
                        Drawing glyphs = VisualTreeHelper.GetDrawing(line);
                        supported &= Collect(drawing, glyphs, (Vector)offset, spans);
                    }
                }
                if (!supported)
                {
                    ShowFallback();
                    return;
                }
                background.Clear();
                background.Render(backdrop);
                background.CopyPixels(pixels, width * 4, 0);
                if (!raster.Compose(pixels, spans, dpi))
                {
                    ShowFallback();
                    return;
                }
                image.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
                source.Opacity = 0;
                InvalidateVisual();
            }
            catch (InvalidOperationException)
            {
                ReleaseFrame();
            }
        }

        private void EnsureBuffers(int width, int height, DpiScale dpi, bool useGrayscale)
        {
            if (raster != null && grayscale == useGrayscale && image.PixelWidth == width && image.PixelHeight == height &&
                image.DpiX == dpi.PixelsPerInchX && image.DpiY == dpi.PixelsPerInchY) return;
            ReleaseFrame();
            background = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            image = new WriteableBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Bgr32, null);
            pixels = new byte[checked(width * height * 4)];
            // Neutral edge coverage avoids colored fringes on the dark transcript.
            raster = new TerminalNativeRaster(width, height, subpixel: !useGrayscale);
            grayscale = useGrayscale;
        }

        private void DrawSurface(DrawingContext drawing, Visual part)
        {
            Drawing shape = VisualTreeHelper.GetDrawing(part);
            if (shape == null) return;
            drawing.PushTransform((Transform)part.TransformToVisual(view));
            drawing.DrawDrawing(shape);
            drawing.Pop();
        }

        private void DrawSelection(DrawingContext drawing)
        {
            if (area.Selection.IsEmpty) return;
            var builder = new BackgroundGeometryBuilder
            {
                AlignToWholePixels = true, CornerRadius = area.SelectionCornerRadius,
                BorderThickness = area.SelectionBorder == null ? 0 : area.SelectionBorder.Thickness,
                ExtendToFullWidthAtLineEnd = area.Selection.EnableVirtualSpace
            };
            foreach (var segment in area.Selection.Segments) builder.AddSegment(view, segment);
            Geometry selection = builder.CreateGeometry();
            if (selection != null) drawing.DrawGeometry(area.SelectionBrush, area.SelectionBorder, selection);
        }

        internal static bool Collect(DrawingContext drawing, Drawing item, Vector offset, ICollection<TerminalGlyphSpan> spans)
        {
            if (item == null) return true;
            var glyph = item as GlyphRunDrawing;
            if (glyph != null)
            {
                var ink = glyph.ForegroundBrush as SolidColorBrush;
                if (ink == null || ink.Color.A != 255 || ink.Opacity != 1) return false;
                spans.Add(new TerminalGlyphSpan { Run = glyph.GlyphRun, Color = ink.Color, Offset = offset });
                return true;
            }
            var group = item as DrawingGroup;
            if (group != null)
            {
                Matrix transform = group.Transform == null ? Matrix.Identity : group.Transform.Value;
                if (transform.M11 != 1 || transform.M22 != 1 || transform.M12 != 0 || transform.M21 != 0 ||
                    group.Opacity != 1 || group.OpacityMask != null || group.ClipGeometry != null) return false;
                offset += new Vector(transform.OffsetX, transform.OffsetY);
                foreach (Drawing child in group.Children)
                    if (!Collect(drawing, child, offset, spans)) return false;
                return true;
            }
            // Text decorations and other non-glyph drawings still use the existing layout.
            if (drawing == null) return false;
            drawing.PushTransform(new TranslateTransform(offset.X, offset.Y));
            drawing.DrawDrawing(item);
            drawing.Pop();
            return true;
        }

        private void ShowFallback()
        {
            source.Opacity = 1;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (image != null && source.Opacity == 0)
            {
                drawing.DrawImage(image, new Rect(0, 0, image.Width, image.Height));
            }
        }
    }
}
