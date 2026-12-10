using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal sealed class InstallerTheme
    {
        public static readonly string[] Names = { "晴蓝", "松绿", "暖砂", "深夜", "石墨青", "极光紫" };

        // Colors correspond to the choices in Names.
        private static readonly string[][] Colors =
        {
            new[] { "CanvasSurface", "EDF0F5", "EDF2EF", "F1EEE8", "151920", "131C1D", "191722" },
            new[] { "HeaderSurface", "F8F9FC", "F7FAF8", "FAF8F3", "1B2029", "1B2728", "211E2D" },
            new[] { "SidebarSurface","F3F5F9", "F1F5F2", "F6F2EA", "1D222B", "1C2829", "231F2E" },
            new[] { "Ink",           "202837", "23352D", "362D24", "E8EDF6", "E8F1F0", "F2EDF8" },
            new[] { "Muted",         "505E72", "465D51", "625548", "B5C2D4", "ADC5C2", "C4B9D2" },
            new[] { "Accent",        "2159BA", "216A51", "86501F", "9BBFFF", "86DCCC", "CBB3F8" },
            new[] { "AccentHover",   "174898", "19583F", "703D13", "B6D0FF", "9AE8DA", "DBC7FF" },
            new[] { "AccentPressed", "123B80", "134731", "5C300D", "86ADF3", "6CCFBB", "BCA0EE" },
            new[] { "OnAccent",      "FFFFFF", "FFFFFF", "FFFFFF", "102139", "102923", "261737" },
            new[] { "Stroke",        "D9E0EA", "D4E1D9", "E3D9CB", "373F4C", "3B4A4C", "453D54" },
            new[] { "ControlStroke", "8797AE", "7A9788", "A18B73", "8293AC", "7A9F9D", "A291B6" },
            new[] { "Error",         "9B3029", "9B3029", "9B3029", "FFABA9", "FFACA7", "FFADB9" },
            new[] { "ErrorSurface",  "FCEDEA", "FCEDEA", "FBECE8", "472E35", "462F33", "492D3A" },
            new[] { "ErrorHover",    "F6DEDA", "F6DEDA", "F5DDD7", "59373E", "57383C", "5B3643" },
            new[] { "Success",       "086757", "226849", "426722", "87DCBA", "8DE1AD", "98DFBA" },
            new[] { "Panel",         "FCFDFF", "FCFEFC", "FEFCF8", "212631", "222E30", "292435" },
            new[] { "Inset",         "EDF1F7", "ECF2EE", "F3EDE3", "292F3B", "293739", "322B40" },
            new[] { "Hover",         "E6EDF9", "E3EEE7", "EEE5D8", "303C50", "304644", "3D324F" },
            new[] { "HoverStroke",   "4F7BC6", "4E8B72", "A47746", "7FA3D1", "72B0A5", "A48BCC" },
            new[] { "Pressed",       "CCDDF8", "CDE5D8", "E8D7BF", "3C4C65", "3B5553", "504161" },
            new[] { "Selected",      "DFEAFC", "DEEEE5", "F0E3D0", "2D4161", "2E4949", "403254" },
            new[] { "FocusSurface", "D1E2FF", "D0E9DB", "EDDCBF", "405271", "3A5756", "4C3D62" },
            new[] { "SelectedStroke","6487C0", "63957F", "A77B4C", "6D91C2", "649D92", "9274B8" },
            new[] { "DisabledSurface","E8EDF4","E2ECE5", "EFE8DB", "24303E", "243233", "2E293E" },
            new[] { "ReadySurface",  "E8F7F0", "E1F3E9", "EAF1E0", "1C3937", "233E34", "263A39" },
            new[] { "SyntaxGreen",   "116948", "116948", "276444", "8DDEAE", "9BE0B1", "A2E6BD" },
            new[] { "SyntaxBlue",    "164F9C", "225686", "38548A", "9FC9FF", "A6D9FF", "B9C8FF" },
            new[] { "SyntaxPurple",  "644099", "624279", "753F83", "D4B5FF", "DABEF5", "E0BEFF" },
            new[] { "SyntaxRed",     "A42230", "A42230", "A42230", "FFACAF", "FFB0B0", "FFB0C3" },
            new[] { "SyntaxAmber",   "8A530E", "7B530B", "7B480B", "F7CC86", "F6D48F", "F6CD92" },
            new[] { "SyntaxMuted",   "53647A", "456358", "695848", "A8BED3", "A9C6C4", "BFB2D6" },
            new[] { "SyntaxAddress", "D00A07", "D00A07", "D00A07", "F4766D", "F4766D", "F4766D" },
            new[] { "SyntaxPath",    "7F4B2F", "76472F", "76472F", "E7BA9D", "E7BA9D", "E7BA9D" },
            new[] { "SyntaxSuccess", "009F6B", "009F6B", "009F6B", "009F6B", "009F6B", "009F6B" }
        };

        private readonly ResourceDictionary resources;
        private readonly Dictionary<string, ThemeColor> palette = new Dictionary<string, ThemeColor>(StringComparer.Ordinal);
        public string Name { get; private set; }
        public bool IsDark { get { return IsDarkTheme(Name); } }
        public static bool IsDarkTheme(string name) { return Array.IndexOf(Names, name) >= 3; }

        public static Color[] Preview(string name)
        {
            int index = Array.IndexOf(Names, name) + 1;
            return Array.ConvertAll(new[] { "Panel", "Selected", "Accent" }, key =>
                ReadColor(Array.Find(Colors, row => row[0] == key)[index]));
        }

        public InstallerTheme(ResourceDictionary resources)
        {
            this.resources = resources;
            foreach (var row in Colors)
            {
                var source = new ThemeColor();
                palette.Add(row[0], source);
                var brush = new SolidColorBrush();
                // A bound brush stays live even when a resource or sealed template shares it.
                BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new Binding("Color") { Source = source });
                resources[row[0]] = brush;
            }

            resources[SystemColors.ControlBrushKey] = Brush("Panel");
            resources[SystemColors.ControlTextBrushKey] = Brush("Ink");
            resources[SystemColors.WindowBrushKey] = Brush("Panel");
            resources[SystemColors.WindowTextBrushKey] = Brush("Ink");
            resources[SystemColors.HighlightBrushKey] = Brush("Pressed");
            resources[SystemColors.HighlightTextBrushKey] = Brush("Ink");
            resources[SystemColors.InactiveSelectionHighlightBrushKey] = Brush("Selected");
            resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Brush("Ink");
            resources[SystemColors.MenuBrushKey] = Brush("Panel");
            resources[SystemColors.MenuTextBrushKey] = Brush("Ink");
        }

        public void Apply(string name)
        {
            int index = Math.Max(0, Array.IndexOf(Names, name));
            Name = Names[index];
            foreach (var row in Colors)
            {
                palette[row[0]].Set(ReadColor(row[index + 1]));
            }
            resources["DarkTheme"] = IsDark;
        }

        public static void ApplyCaption(Window window, Window paletteOwner)
        {
            if (SystemParameters.HighContrast) return;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;
            int dark = (bool)paletteOwner.FindResource("DarkTheme") ? 1 : 0;
            DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
            // Windows 11 applies these colors and earlier versions retain the system caption.
            int background = ColorRef(((SolidColorBrush)paletteOwner.FindResource("HeaderSurface")).Color);
            int foreground = ColorRef(((SolidColorBrush)paletteOwner.FindResource("Ink")).Color);
            DwmSetWindowAttribute(handle, 35, ref background, sizeof(int));
            DwmSetWindowAttribute(handle, 36, ref foreground, sizeof(int));
        }

        private static int ColorRef(Color value) { return value.R | value.G << 8 | value.B << 16; }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        private static Color ReadColor(string value)
        {
            int color = Int32.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color);
        }

        private SolidColorBrush Brush(string key) { return (SolidColorBrush)resources[key]; }

        private sealed class ThemeColor : INotifyPropertyChanged
        {
            public Color Color { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;

            public void Set(Color color)
            {
                if (Color == color) return;
                Color = color;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Color"));
            }
        }
    }
}
