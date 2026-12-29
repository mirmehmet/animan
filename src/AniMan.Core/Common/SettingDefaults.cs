namespace AniMan.Core.Common;

/// <summary>Fallbacks for missing preferences. Reading a fallback never rewrites stored values.</summary>
public static class SettingDefaults
{
    public const string Theme = "system";
    public const string Language = "en";
    public const string StartupPage = "Dashboard";
    public const string FontFamily = "Segoe UI";
    public const int CacheRefreshDays = 7;

    public static int ResolveCacheRefreshDays(string? value) =>
        int.TryParse(value, out var days) ? Math.Clamp(days, 1, 365) : CacheRefreshDays;
}
