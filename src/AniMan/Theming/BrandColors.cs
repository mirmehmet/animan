using System.Windows.Media;

namespace AniMan.Theming;

/// <summary>
/// The brand violet and its shades, used both in code (the accent brushes set on every theme
/// change) and in XAML through <c>{x:Static theming:BrandColors.Accent}</c> (AM-084).
/// Translucent tints written as #AARRGGBB in XAML (e.g. #4D8B5CF6) are this accent too.
/// </summary>
public static class BrandColors
{
    public static readonly Color Accent = Color.FromRgb(0x8B, 0x5C, 0xF6);
    public static readonly Color AccentLight = Color.FromRgb(0xA7, 0x8B, 0xFA);
    public static readonly Color AccentDark = Color.FromRgb(0x6D, 0x28, 0xD9);

    /// <summary>Pink end of the violet → pink hero gradient.</summary>
    public static readonly Color GradientEnd = Color.FromRgb(0xEC, 0x48, 0x99);
}
