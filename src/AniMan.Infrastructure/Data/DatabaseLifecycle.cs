using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AniMan.Infrastructure.Data;

public sealed class DatabaseLifecycle(
    IDbContextFactory<CatalogDbContext> catalogFactory,
    IDbContextFactory<LibraryDbContext> libraryFactory,
    StoragePaths paths)
{
    /// <returns>The verified pre-update library copy, if an upgrade required one.</returns>
    public async Task<string?> InitializeAsync(CancellationToken ct = default)
    {
        await using var catalog = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await catalog.Database.MigrateAsync(ct).ConfigureAwait(false);

        await using var library = await libraryFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await LibraryMigrationBackup.MigrateWithBackupAsync(library, paths.BackupsPath, ct)
            .ConfigureAwait(false);
    }

    public static void ClearConnectionPools() => SqliteConnection.ClearAllPools();
}
