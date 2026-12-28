using AniMan.Core.Domain.Enums;

namespace AniMan.Core.Common;

/// <summary>
/// Every key stored in the library's Settings table, in one place (AM-102). They are part of
/// the user's database and backups, so a key's text must never change.
/// </summary>
public static class SettingKeys
{
    // ── Preferences: kept by "Delete all data" ───────────────────────────────
    public const string Theme = "Theme";
    public const string Language = "Language";
    public const string FontFamily = "FontFamily";
    public const string StartupPage = "StartupPage";
    public const string CacheRefreshDays = "CacheRefreshDays";
    public const string LibraryCardSize = "LibraryCardSize";

    /// <summary>Start of the per-media-type library sort keys, e.g. "LibrarySort.Anime".</summary>
    public const string LibrarySortPrefix = "LibrarySort.";

    public static string LibrarySort(MediaType mediaType) => LibrarySortPrefix + mediaType;

    /// <summary>The fixed preference keys; the library sort keys (by prefix) are preferences too.</summary>
    public static readonly IReadOnlyList<string> Preferences =
        [Theme, Language, FontFamily, StartupPage, CacheRefreshDays, LibraryCardSize];

    // ── Records about the data: cleared with it ──────────────────────────────

    /// <summary>When the last backup was exported (ISO 8601, UTC).</summary>
    public const string LastBackupAt = "LastBackupAt";

    /// <summary>Set once the one-time repair of fallback data marked as complete has run.</summary>
    public const string RepairFallbackStampedCurrent = "Repair.FallbackStampedCurrent.v1";

    /// <summary>
    /// UTC deadline until which trashed items imported from a backup are protected from automatic
    /// startup purge (ISO 8601, UTC). Preserves each item's original DeletedAt timestamp.
    /// </summary>
    public const string TrashImportProtectedUntil = "Trash.ImportProtectedUntil";
}
