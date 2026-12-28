namespace AniMan.Core.Common;

/// <summary>How long a title stays in the trash before it is deleted for good.</summary>
public static class TrashPolicy
{
    public const int RetentionDays = 30;

    /// <summary>
    /// Effective purge deadline for a trashed item. Normally <c>deletedAtUtc + 30 days</c>;
    /// if an import grace deadline is later, the item is protected until that deadline so
    /// older trashed items restored from a backup are not purged on the very next startup.
    /// </summary>
    public static DateTime PurgeAfterUtc(DateTime deletedAtUtc, DateTime? importProtectedUntilUtc = null)
    {
        var standard = DateTime.SpecifyKind(deletedAtUtc, DateTimeKind.Utc).AddDays(RetentionDays);
        if (importProtectedUntilUtc is { } hold)
        {
            var holdUtc = DateTime.SpecifyKind(hold, DateTimeKind.Utc);
            if (holdUtc > standard)
                return holdUtc;
        }
        return standard;
    }

    /// <summary>True when a trashed item has passed its effective purge deadline.</summary>
    public static bool IsExpired(DateTime deletedAtUtc, DateTime nowUtc, DateTime? importProtectedUntilUtc = null)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        return PurgeAfterUtc(deletedAtUtc, importProtectedUntilUtc) < now;
    }

    /// <summary>Whole days left before an item deleted at <paramref name="deletedAtUtc"/> is purged (never negative).</summary>
    public static int DaysLeft(DateTime deletedAtUtc, DateTime nowUtc, DateTime? importProtectedUntilUtc = null)
    {
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var remainingDays = (PurgeAfterUtc(deletedAtUtc, importProtectedUntilUtc) - now).TotalDays;
        return remainingDays <= 0 ? 0 : (int)Math.Ceiling(remainingDays);
    }
}
