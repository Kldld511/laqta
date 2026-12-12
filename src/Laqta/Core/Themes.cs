using System.Windows;
using System.Windows.Media;

namespace Laqta.Core;

/// <summary>Colour themes: the shared brushes of Theme.xaml are recoloured in place, so every window follows at once.</summary>
public static class Themes
{
    public sealed record Palette(string Id, string Name, string NameAr, string Accent, string Hover, string G1, string G2,
        string Bg, string Sidebar, string Card, string CardHover, string Input, string Line);

    public static readonly Palette[] All =
    {
        new("Violet",   "Violet",   "بنفسجي", "#7C5CFF", "#8F74FF", "#8B6CFF", "#5638DC", "#0D0E12", "#111318", "#171A21", "#1E222C", "#1F232D", "#272B36"),
        new("Ocean",    "Ocean",    "أزرق",   "#2D9CFF", "#55B0FF", "#4FB0FF", "#1F6FDC", "#0B0F14", "#0F141B", "#151B24", "#1B2330", "#1C2430", "#25303E"),
        new("Emerald",  "Emerald",  "أخضر",   "#1FCB8E", "#3EDBA2", "#3EE0A5", "#0E8F62", "#0B100E", "#0F1513", "#141C19", "#1A2420", "#1B2521", "#24322C"),
        new("Sunset",   "Sunset",   "برتقالي", "#FF7A45", "#FF9560", "#FF9A5C", "#E0452B", "#110D0C", "#161110", "#1D1614", "#261D1A", "#271E1B", "#352925"),
        new("Rose",     "Rose",     "وردي",   "#FF4F8B", "#FF6FA0", "#FF6FA3", "#D1286B", "#110C10", "#161015", "#1E151B", "#281C25", "#291D26", "#37262F"),
        new("Midnight", "Midnight", "أسود (AMOLED)", "#7C5CFF", "#8F74FF", "#8B6CFF", "#5638DC", "#000000", "#06060A", "#0D0E13", "#14161D", "#13151B", "#1E2029"),
    };

    public static Palette Find(string? id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static ResourceDictionary? Owner(string key)
    {
        var app = Application.Current; if (app == null) return null;
        if (app.Resources.Contains(key)) return app.Resources;
        foreach (var d in app.Resources.MergedDictionaries) if (d.Contains(key)) return d;
        return null;
    }

    // Frozen brushes can't be edited, so they are replaced; the XAML uses DynamicResource and re-reads them.
    private static void Brush(string key, Color c)
    {
        var d = Owner(key); if (d == null) return;
        d[key] = new SolidColorBrush(c);
    }

    public static void Apply(string? id)
    {
        var p = Find(id);
        var accent = C(p.Accent);
        Brush("BgBrush", C(p.Bg)); Brush("SidebarBrush", C(p.Sidebar)); Brush("CardBrush", C(p.Card));
        Brush("CardHoverBrush", C(p.CardHover)); Brush("InputBrush", C(p.Input)); Brush("LineBrush", C(p.Line));
        Brush("AccentBrush", accent); Brush("AccentHoverBrush", C(p.Hover));
        Brush("AccentSoftBrush", Color.FromArgb(0x26, accent.R, accent.G, accent.B));
        var gd = Owner("AccentColor"); if (gd != null) gd["AccentColor"] = accent;
        var bd = Owner("BrandGradient");
        if (bd != null)
        {
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            g.GradientStops.Add(new GradientStop(C(p.G1), 0)); g.GradientStops.Add(new GradientStop(C(p.G2), 1));
            bd["BrandGradient"] = g;
        }
    }
}
