using System.Windows;
using System.Windows.Media;

namespace VMax.Services;

/// <summary>
/// Studio themes/skins. Themes are applied live by mutating the shared
/// SolidColorBrush instances in the application resources, so every control
/// already on screen updates instantly without rebuilding the UI.
/// </summary>
public static class ThemeManager
{
    public static string[] Names { get; } =
        { "Obsidian", "Deep Ocean", "Crimson Studio", "Light Graphite" };

    // Brush resource key -> color, per theme.
    private static readonly Dictionary<string, Dictionary<string, string>> Palettes = new()
    {
        ["Obsidian"] = new()
        {
            ["AppBackgroundBrush"] = "#0B0D12", ["PanelBrush"] = "#141821",
            ["PanelAltBrush"] = "#1A1F2B", ["PanelHoverBrush"] = "#232A3A",
            ["StudioBorderBrush"] = "#232938", ["TextBrush"] = "#E8ECF4",
            ["MutedTextBrush"] = "#8B94A7", ["PreviewBrush"] = "#10B981",
            ["ProgramBrush"] = "#EF4444", ["AmberBrush"] = "#F59E0B",
        },
        ["Deep Ocean"] = new()
        {
            ["AppBackgroundBrush"] = "#06121F", ["PanelBrush"] = "#0B1E33",
            ["PanelAltBrush"] = "#10293F", ["PanelHoverBrush"] = "#173650",
            ["StudioBorderBrush"] = "#1D4066", ["TextBrush"] = "#E3F0FF",
            ["MutedTextBrush"] = "#7FA3C4", ["PreviewBrush"] = "#22D3EE",
            ["ProgramBrush"] = "#F43F5E", ["AmberBrush"] = "#FBBF24",
        },
        ["Crimson Studio"] = new()
        {
            ["AppBackgroundBrush"] = "#140B0E", ["PanelBrush"] = "#211318",
            ["PanelAltBrush"] = "#2A1A20", ["PanelHoverBrush"] = "#38222B",
            ["StudioBorderBrush"] = "#462B35", ["TextBrush"] = "#F7E8EC",
            ["MutedTextBrush"] = "#B08B96", ["PreviewBrush"] = "#34D399",
            ["ProgramBrush"] = "#E11D48", ["AmberBrush"] = "#F59E0B",
        },
        ["Light Graphite"] = new()
        {
            ["AppBackgroundBrush"] = "#E9EBEF", ["PanelBrush"] = "#F7F8FA",
            ["PanelAltBrush"] = "#ECEEF2", ["PanelHoverBrush"] = "#DEE2E9",
            ["StudioBorderBrush"] = "#C6CCD6", ["TextBrush"] = "#171B24",
            ["MutedTextBrush"] = "#5B6474", ["PreviewBrush"] = "#059669",
            ["ProgramBrush"] = "#DC2626", ["AmberBrush"] = "#D97706",
        },
    };

    public static void Apply(string themeName)
    {
        if (!Palettes.TryGetValue(themeName, out var palette))
            palette = Palettes["Obsidian"];
        var resources = Application.Current?.Resources;
        if (resources == null)
            return;
        foreach (var (key, hex) in palette)
        {
            if (resources[key] is SolidColorBrush brush &&
                ColorConverter.ConvertFromString(hex) is Color color)
            {
                if (brush.IsFrozen)
                    resources[key] = new SolidColorBrush(color);
                else
                    brush.Color = color;
            }
        }
    }
}
