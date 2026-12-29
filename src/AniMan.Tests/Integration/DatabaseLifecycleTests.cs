using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using AniMan.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AniMan.Tests.Integration;

public class DatabaseLifecycleTests
{
    [Fact]
    public async Task InitializeAsync_FreshInstallAndRestart_MigratesBothStoresAndKeepsPreferences()
    {
        using var storage = new TestStorage();
        storage.Paths.CreateFolders();
        ServiceProvider Start() => new ServiceCollection()
            .AddLogging()
            .AddInfrastructure(storage.Paths)
            .BuildServiceProvider();

        using var first = Start();
        await using var catalog = first.GetRequiredService<IDbContextFactory<CatalogDbContext>>().CreateDbContext();
        await using var library = first.GetRequiredService<IDbContextFactory<LibraryDbContext>>().CreateDbContext();
        try
        {
            (await first.GetRequiredService<DatabaseLifecycle>().InitializeAsync()).Should().BeNull();
            (await catalog.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
            (await catalog.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
            (await library.Database.GetAppliedMigrationsAsync()).Should().NotBeEmpty();
            (await library.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
            var settings = first.GetRequiredService<ISettingsService>();
            await settings.SetLanguageAsync("tr");
            await settings.SetStartupPageAsync("Anime");
            await settings.SetAsync("LibraryCardSize", "4");
            using var restarted = Start();
            (await restarted.GetRequiredService<DatabaseLifecycle>().InitializeAsync()).Should().BeNull();
            var saved = restarted.GetRequiredService<ISettingsService>();
            (await saved.GetLanguageAsync()).Should().Be("tr");
            (await saved.GetStartupPageAsync()).Should().Be("Anime");
            (await saved.GetAsync("LibraryCardSize")).Should().Be("4");
            Directory.Exists(storage.Paths.BackupsPath).Should().BeFalse();
        }
        finally
        {
            // Release only this test's file handles, leaving parallel tests alone.
            SqliteConnection.ClearPool((SqliteConnection)catalog.Database.GetDbConnection());
            SqliteConnection.ClearPool((SqliteConnection)library.Database.GetDbConnection());
        }
    }
}
