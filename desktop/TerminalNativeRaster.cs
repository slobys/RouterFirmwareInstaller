using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class TerminalNativeRaster : IDisposable
    {
        private const uint GlyphIndicesAndPositions = 0x2010;
        private static readonly HashSet<Uri> RegisteredFonts = new HashSet<Uri>();
        private readonly IntPtr dc, bitmap, originalBitmap, bits;
        private readonly Dictionary<Tuple<string, int, int, bool>, IntPtr> fonts =
            new Dictionary<Tuple<string, int, int, bool>, IntPtr>();
        private readonly int length;
        private readonly uint antialiasQuality;

        public TerminalNativeRaster(int width, int height, bool subpixel = true)
        {
            antialiasQuality = subpixel ? 6u : 4u;
            length = checked(width * height * 4);
            dc = CreateCompatibleDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) throw new InvalidOperationException("Could not create a terminal drawing context.");
            var header = new BitmapInfo
            {
                Size = (uint)Marshal.SizeOf(typeof(BitmapInfo)), Width = width, Height = -height, Planes = 1, Bits = 32
            };
            bitmap = CreateDIBSection(dc, ref header, 0, out bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("Could not allocate the terminal back buffer.");
            }
            originalBitmap = SelectObject(dc, bitmap);
            if (originalBitmap == IntPtr.Zero || originalBitmap == new IntPtr(-1))
            {
                Dispose();
                throw new InvalidOperationException("Could not select the terminal back buffer.");
            }
            SetBkMode(dc, 1); // TRANSPARENT: use the background already in the opaque buffer.
            SetTextAlign(dc, 24); // TA_BASELINE | TA_LEFT.
        }

        public bool Compose(byte[] pixels, IList<TerminalGlyphSpan> spans, DpiScale dpi)
        {
            Marshal.Copy(pixels, 0, bits, length);
            foreach (TerminalGlyphSpan span in spans)
            {
                NativeRun run = Prepare(span, dpi);
                if (run == null) return false;
                SetTextColor(dc, (uint)(span.Color.R | span.Color.G << 8 | span.Color.B << 16));
                if (SelectObject(dc, run.Font) == IntPtr.Zero ||
                    !ExtTextOutW(dc, run.X, run.Y, GlyphIndicesAndPositions, IntPtr.Zero,
                        run.Glyphs, (uint)run.Glyphs.Length, run.Positions)) return false;
            }
            GdiFlush();
            Marshal.Copy(bits, pixels, 0, length);
            return true;
        }

        private NativeRun Prepare(TerminalGlyphSpan span, DpiScale dpi)
        {
            GlyphRun run = span.Run;
            int count = run.GlyphIndices.Count;
            if ((run.BidiLevel & 1) != 0 || run.IsSideways || count == 0 || count > 8192) return null;
            IntPtr font = FindFont(run.GlyphTypeface, Pixels(run.FontRenderingEmSize * dpi.DpiScaleY));
            if (font == IntPtr.Zero) return null;
            var positions = new int[count * 2];
            var indices = new ushort[count];
            double x = run.BaselineOrigin.X + span.Offset.X;
            double y = run.BaselineOrigin.Y + span.Offset.Y;
            int startX = 0, startY = 0, previousX = 0, previousY = 0;
            for (int index = 0; index < count; index++)
            {
                Point offset = run.GlyphOffsets == null || run.GlyphOffsets.Count == 0 ? new Point() : run.GlyphOffsets[index];
                int px = Pixels((x + offset.X) * dpi.DpiScaleX);
                int py = Pixels((y - offset.Y) * dpi.DpiScaleY);
                if (index == 0) { startX = px; startY = py; }
                else
                {
                    positions[(index - 1) * 2] = px - previousX;
                    positions[(index - 1) * 2 + 1] = py - previousY;
                }
                previousX = px;
                previousY = py;
                x += run.AdvanceWidths[index];
                indices[index] = run.GlyphIndices[index];
            }
            return new NativeRun { X = startX, Y = startY, Font = font, Glyphs = indices, Positions = positions };
        }

        private IntPtr FindFont(GlyphTypeface face, int pixels)
        {
            string family = face.Win32FamilyNames.Values.FirstOrDefault() ?? face.FamilyNames.Values.FirstOrDefault();
            if (String.IsNullOrEmpty(family) || family.Length >= 32 || pixels < 1) return IntPtr.Zero;
            int weight = face.Weight.ToOpenTypeWeight();
            if ((face.StyleSimulations & StyleSimulations.BoldSimulation) != 0) weight = Math.Max(weight, 700);
            bool italic = face.Style != FontStyles.Normal || (face.StyleSimulations & StyleSimulations.ItalicSimulation) != 0;
            var key = Tuple.Create(family, pixels, weight, italic);
            IntPtr font;
            if (fonts.TryGetValue(key, out font)) return font;

            Uri uri = face.FontUri;
            if (!uri.IsFile && !RegisteredFonts.Contains(uri))
            {
                using (Stream input = face.GetFontStream())
                using (var data = new MemoryStream())
                {
                    input.CopyTo(data);
                    byte[] bytes = data.ToArray();
                    uint installed;
                    if (AddFontMemResourceEx(bytes, (uint)bytes.Length, IntPtr.Zero, out installed) == IntPtr.Zero || installed == 0)
                        return IntPtr.Zero;
                }
                // The private resource stays registered for this process, including subsequent devices.
                RegisteredFonts.Add(uri);
            }
            font = CreateFontW(-pixels, 0, 0, 0, weight, italic ? 1u : 0u, 0, 0, 1, 4, 0, antialiasQuality, 0, family);
            if (font == IntPtr.Zero) return IntPtr.Zero;
            IntPtr prior = SelectObject(dc, font);
            var actual = new StringBuilder(64);
            int size = GetTextFaceW(dc, actual.Capacity, actual);
            SelectObject(dc, prior);
            if (size == 0 || !face.Win32FamilyNames.Values.Concat(face.FamilyNames.Values)
                .Any(name => String.Equals(name, actual.ToString(), StringComparison.OrdinalIgnoreCase)))
            {
                DeleteObject(font);
                return IntPtr.Zero;
            }
            fonts.Add(key, font);
            return font;
        }

        private static int Pixels(double value) { return (int)Math.Round(value, MidpointRounding.AwayFromZero); }

        public void Dispose()
        {
            if (dc != IntPtr.Zero)
            {
                if (originalBitmap != IntPtr.Zero && originalBitmap != new IntPtr(-1)) SelectObject(dc, originalBitmap);
                DeleteDC(dc);
            }
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            foreach (IntPtr font in fonts.Values) DeleteObject(font);
        }

        private sealed class NativeRun
        {
            public int X, Y;
            public IntPtr Font;
            public ushort[] Glyphs;
            public int[] Positions;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, Bits;
            public uint Compression, ImageSize;
            public int XPixelsPerMeter, YPixelsPerMeter;
            public uint Colors, ImportantColors;
        }

        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info,
            uint usage, out IntPtr bits, IntPtr mapping, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
        [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern uint SetTextAlign(IntPtr dc, uint format);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
        [DllImport("gdi32.dll")] private static extern IntPtr AddFontMemResourceEx(byte[] data,
            uint size, IntPtr reserved, out uint faces);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight,
            uint italic, uint underline, uint strike, uint charset, uint precision, uint clipping, uint quality, uint family, string font);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetTextFaceW(IntPtr dc, int length, StringBuilder name);
        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern bool ExtTextOutW(IntPtr dc, int x, int y, uint flags, IntPtr clip,
            ushort[] glyphs, uint count, int[] positions);
    }

    internal sealed class TerminalGlyphSpan
    {
        public GlyphRun Run;
        public Vector Offset;
        public Color Color;
    }
}
