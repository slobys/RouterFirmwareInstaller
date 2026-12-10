using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace RouterFirmwareInstaller
{
    internal static class UiTypography
    {
        private const string YaHei = "Microsoft YaHei";
        private const string WindowsUiFamilies = "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI, " + YaHei;
        private const string FontAssets = "/RouterFirmwareInstaller;component/fonts/#";
        public const int MinimumFontSize = 13;
        public const int DefaultFontSize = 15;
        public const int MaximumFontSize = 20;

        public static string[] TerminalFonts()
        {
            return new[] { "DejaVu Sans Mono" }.Concat(
                new[] { "Consolas", "Cascadia Mono", "Courier New" }.Where(name =>
                    Fonts.SystemFontFamilies.Any(family => String.Equals(family.Source, name, StringComparison.OrdinalIgnoreCase))))
                .ToArray();
        }

        public static void SetFontResources(Window window, InstallerLayout layout)
        {
            var resourceBase = new Uri("pack://application:,,,/");
            var yaHei = new FontFamily(YaHei);
            GlyphTypeface face;
            bool hasYaHei = new Typeface(yaHei, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal)
                .TryGetGlyphTypeface(out face) && face.CharacterToGlyphMap.ContainsKey('字');
            string fallback = FontAssets + "Router Firmware Sans";
            window.Resources["UiTypeface"] = new FontFamily(resourceBase, WindowsUiFamilies + ", " + fallback);
            var requested = TerminalFonts().FirstOrDefault(name => name == layout.TerminalFont);
            string terminal = String.IsNullOrEmpty(requested) || requested == "DejaVu Sans Mono"
                ? FontAssets + "DejaVu Sans Mono" : requested;
            window.Resources["CodeTypeface"] = new FontFamily(resourceBase, terminal + ", " +
                (hasYaHei ? YaHei + ", " : "") + fallback);
            window.Resources["TerminalFontSize"] = (double)layout.TerminalFontSize;
            window.Resources["MenuFontSize"] = (double)layout.MenuFontSize;
            var resources = window.Resources;
            double scale = (double)layout.UiFontSize / DefaultFontSize;
            Func<int, double> scaled = size => Math.Round(size * scale, MidpointRounding.AwayFromZero);
            resources["UiSmallTextSize"] = scaled(12);
            resources["UiCaptionSize"] = scaled(13);
            resources["UiLabelSize"] = scaled(14);
            resources["UiBodySize"] = (double)layout.UiFontSize;
            resources["UiLeadTextSize"] = scaled(16);
            resources["UiMinorHeadingSize"] = scaled(17);
            resources["UiSectionHeadingSize"] = scaled(19);
            resources["UiTitleSize"] = scaled(21);
            resources["UiLargeTitleSize"] = scaled(25);
            resources["UiPageTitleSize"] = scaled(27);
            resources["UiWelcomeTitleSize"] = scaled(30);
            resources["UiCatalogLineHeight"] = scaled(19);
            resources["UiCatalogTitleHeight"] = 2 * scaled(19);
            // With grayscale rendering, Fixed produces visibly stepped glyph edges at Windows display scaling.
            resources["UiTextHintingMode"] = TextHintingMode.Animated;
        }

        public static void ApplyToDetachedSurface(Window owner, FrameworkElement surface)
        {
            surface.Language = owner.Language;
            surface.UseLayoutRounding = owner.UseLayoutRounding;
            surface.SnapsToDevicePixels = owner.SnapsToDevicePixels;
            if (surface is Window) surface.SetResourceReference(Control.FontSizeProperty, "UiBodySize");
            TextElement.SetFontFamily(surface, owner.FontFamily);
            TextOptions.SetTextFormattingMode(surface, TextOptions.GetTextFormattingMode(owner));
            TextOptions.SetTextRenderingMode(surface, TextOptions.GetTextRenderingMode(owner));
            TextOptions.SetTextHintingMode(surface, TextOptions.GetTextHintingMode(owner));
        }
    }
}
