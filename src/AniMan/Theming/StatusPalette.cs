using System.Windows.Media;
using AniMan.Core.Domain;

namespace AniMan.Theming;

/// <summary>
/// Colours of the default tracking statuses, in one place (AM-105). Two sets with different
/// jobs: muted tints for the badge and progress bar on library cards, and a chart palette for
/// the Stats page. A custom status brings its own colour instead.
/// </summary>
public static class StatusPalette
{
    /// <summary>Badge background, badge text and progress-bar colour on a library card.</summary>
    public readonly record struct CardTint(SolidColorBrush Background, SolidColorBrush Foreground, SolidColorBrush Accent);

    private static readonly CardTint InProgress = Tint(0x2a, 0x18, 0x40, 0x90, 0x60, 0xc8, 0x70, 0x40, 0xa8); // violet
    private static readonly CardTint Completed  = Tint(0x0e, 0x2e, 0x20, 0x30, 0x90, 0x60, 0x1a, 0x60, 0x40); // green
    private static readonly CardTint OnHold     = Tint(0x2e, 0x24, 0x10, 0x8a, 0x70, 0x20, 0x70, 0x58, 0x20); // amber
    private static readonly CardTint Dropped    = Tint(0x2e, 0x10, 0x10, 0x80, 0x30, 0x30, 0x60, 0x20, 0x20); // red
    private static readonly CardTint Other      = Tint(0x1e, 0x1c, 0x28, 0x5a, 0x54, 0x78, 0x38, 0x30, 0x50); // grey: planned, custom

    /// <summary>Card tint for a default status; planned and unknown statuses share the grey one.</summary>
    public static CardTint ForCard(int statusId) => statusId switch
    {
        TrackingStatusIds.Watching or TrackingStatusIds.Reading => InProgress,
        TrackingStatusIds.Completed => Completed,
        TrackingStatusIds.OnHold => OnHold,
        TrackingStatusIds.Dropped => Dropped,
        _ => Other
    };

    /// <summary>Badge colours used when a custom status colour cannot be read.</summary>
    public static SolidColorBrush FallbackForeground => Other.Foreground;
    public static SolidColorBrush FallbackBackground => Other.Background;

    // Validated with the dataviz palette checker in both themes, in display order
    // (violet, aqua, yellow, red, blue): lightness band, chroma, colour-blind separation
    // >= 8 ΔE and normal-vision >= 15 ΔE between neighbours. Yellow sits at 2.99:1 on the
    // light surface, so the chart always shows the legend with names and counts.
    // These brushes do not switch with the theme, so one set has to pass both.
    /// <summary>Stats chart colour for a default status; in-progress and custom statuses use the brand violet.</summary>
    public static Color ForChart(int statusId) => statusId switch
    {
        TrackingStatusIds.Completed => Color.FromRgb(0x1B, 0xA6, 0x75),   // aqua
        TrackingStatusIds.OnHold => Color.FromRgb(0xC9, 0x85, 0x00),      // yellow
        TrackingStatusIds.Dropped => Color.FromRgb(0xDC, 0x4F, 0x6E),     // red
        TrackingStatusIds.PlanToWatch or TrackingStatusIds.PlanToRead => Color.FromRgb(0x31, 0x80, 0xDD), // blue
        _ => BrandColors.Accent                                           // violet
    };

    private static CardTint Tint(byte br, byte bg, byte bb, byte fr, byte fg, byte fb, byte ar, byte ag, byte ab) =>
        new(Frozen(br, bg, bb), Frozen(fr, fg, fb), Frozen(ar, ag, ab));

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
