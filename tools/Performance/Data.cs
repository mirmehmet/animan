using System.IO;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AniMan;

internal static partial class Performance
{
    private static async Task DataAsync(IServiceProvider services)
    {
        var tracking = services.GetRequiredService<ITrackingService>();
        var export = services.GetRequiredService<IExportService>();
        var file = Path.Combine(Profile.AppDataPath, "synthetic.json");
        foreach (var pass in new[] { "first", "repeat" })
        {
            var timer = Sample.Begin();
            var anime = await tracking.GetLibraryOverviewAsync(MediaType.Anime);
            var manga = await tracking.GetLibraryOverviewAsync(MediaType.Manga);
            timer.End("overview", pass);
            Check(anime.Value?.Count == Size / 2 && manga.Value?.Count == Size / 2, "Incomplete overview");

            timer = Sample.Begin();
            var episodes = await tracking.GetLibraryAsync(MediaType.Anime);
            var chapters = await tracking.GetLibraryAsync(MediaType.Manga);
            timer.End("full", pass);
            Check(episodes.Value?.Sum(i => i.EpisodeProgress.Count) == Size * 25 &&
                chapters.Value?.Sum(i => i.ChapterProgress.Count) == Size * 25, "Incomplete progress");

            timer = Sample.Begin();
            var result = await export.ExportAsync(file);
            Check(result.IsSuccess, result.Error ?? "Export failed");
            timer.End("export", pass);
        }

        // The import target is always new, even if an earlier worker was interrupted.
        var destination = StoragePaths.ForRoot(Path.Combine(Profile.AppDataPath, Guid.NewGuid().ToString("N")));
        destination.CreateFolders();
        using var target = new ServiceCollection().AddLogging().AddInfrastructure(destination).BuildServiceProvider();
        await target.GetRequiredService<DatabaseLifecycle>().InitializeAsync();
        var restore = target.GetRequiredService<IExportService>();
        var import = Sample.Begin();
        var summary = await restore.ImportAsync(file, ImportMode.Merge);
        Check(summary.Value?.Imported == Size, summary.Error ?? "Incomplete import");
        import.End("import", "empty");
        await using var db = await target.GetRequiredService<IDbContextFactory<LibraryDbContext>>().CreateDbContextAsync();
        Check(await db.LibraryItems.CountAsync() == Size && await db.EpisodeProgress.CountAsync() == Size * 25 &&
            await db.ChapterProgress.CountAsync() == Size * 25, "Incomplete restored fixture");
    }
}
