namespace AniMan.Infrastructure;

/// <summary>
/// Where the app keeps its files, in one place (AM-107). Everything lives under
/// <see cref="AppDataPath"/> (%APPDATA%\AniMan): the two databases, cached covers, logs and
/// the library backups taken before a database update. The names must not change: they are
/// where existing users' data already is.
/// </summary>
public record StoragePaths(string AppDataPath, string CoversPath)
{
    /// <summary>The standard layout under <paramref name="appDataPath"/>.</summary>
    public static StoragePaths ForRoot(string appDataPath) => new(appDataPath, Path.Combine(appDataPath, "covers"));

    public string CatalogDbPath => Path.Combine(AppDataPath, "catalog.db");
    public string LibraryDbPath => Path.Combine(AppDataPath, "library.db");
    public string LogsPath => Path.Combine(AppDataPath, "logs");
    public string BackupsPath => Path.Combine(AppDataPath, "backups");

    /// <summary>Creates the folders the app writes into at startup (backups are created when needed).</summary>
    public void CreateFolders()
    {
        Directory.CreateDirectory(AppDataPath);
        Directory.CreateDirectory(CoversPath);
        Directory.CreateDirectory(LogsPath);
    }
}
