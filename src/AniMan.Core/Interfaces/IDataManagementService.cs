using AniMan.Core.Common;

namespace AniMan.Core.Interfaces;

/// <summary>Scope options for a full data reset.</summary>
/// <param name="DeleteRecoveryBackups">
/// When false (default), automatic recovery backups in the app's backups folder are kept.
/// Exported backup files chosen by the user are never touched regardless of this flag.
/// </param>
public sealed record ResetOptions(bool DeleteRecoveryBackups = false);

/// <summary>
/// Exact outcome of a full data reset so the UI reports what actually happened on disk.
/// </summary>
public sealed record ResetReport(
    bool LibraryCleared,
    bool CatalogCleared,
    int CoversDeleted,
    int CoversFailed,
    bool RecoveryBackupsRequested,
    int RecoveryBackupsDeleted,
    int RecoveryBackupsFailed,
    int RecoveryBackupsKept)
{
    public bool HasPartialFailures => CoversFailed > 0 || RecoveryBackupsFailed > 0;
}

public interface IDataManagementService
{
    /// <summary>Counts automatic recovery backup files currently in the app's backups folder.</summary>
    Task<Result<int>> CountRecoveryBackupsAsync(CancellationToken ct = default);

    /// <summary>Resets user data while keeping automatic recovery backups and preferences.</summary>
    Task<Result<ResetReport>> ResetAllDataAsync(CancellationToken ct = default);

    Task<Result<ResetReport>> ResetAllDataAsync(ResetOptions options, CancellationToken ct = default);
}
