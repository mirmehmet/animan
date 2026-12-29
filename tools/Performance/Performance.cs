using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AniMan;

// Compiled only for the Performance configuration. No arbitrary storage path is accepted.
internal static partial class Performance
{
    private static readonly string[] Args = Environment.GetCommandLineArgs();
    private static readonly Guid Run = Guid.ParseExact(Args[1], "N");
    private static readonly int Size = int.Parse(Args[2], CultureInfo.InvariantCulture);
    private static readonly int Trial = int.Parse(Args[3], CultureInfo.InvariantCulture);
    private static readonly string Mode = Args[4];
    internal static readonly StoragePaths Profile = StoragePaths.ForRoot(Path.Combine(
        Path.GetTempPath(), "AniMan.Performance", Run.ToString("N"), Size.ToString(CultureInfo.InvariantCulture)));
    private static readonly Process Current = Process.GetCurrentProcess();

    internal static void Fail(Exception ex)
    {
        File.WriteAllText(Path.Combine(Profile.AppDataPath, "failure.txt"), ex.ToString());
        Application.Current.Shutdown(1);
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private readonly record struct Sample(long Start, TimeSpan Cpu)
    {
        internal static Sample Begin() => new(Stopwatch.GetTimestamp(), Current.TotalProcessorTime);

        internal void End(string operation, string cache)
        {
            var elapsed = Stopwatch.GetElapsedTime(Start).TotalMilliseconds;
            Record(operation, cache, elapsed, Current.TotalProcessorTime - Cpu);
        }
    }

    private static void Record(string operation, string cache, double ms, TimeSpan cpu)
    {
        Current.Refresh();
        var line = FormattableString.Invariant(
            $"{Size},{Trial},{operation},{cache},{ms:F2},{cpu.TotalMilliseconds:F2},{Current.WorkingSet64 / 1048576d:F1},{Current.PeakWorkingSet64 / 1048576d:F1}");
        File.AppendAllText(Path.Combine(Profile.AppDataPath, "samples.csv"), line + Environment.NewLine);
    }

    internal static void UseOfflineSource(IServiceCollection services) =>
        services.PostConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new Offline()));

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"mal_id":900001,"title":"Season","themes":[],"demographics":[]}]}""",
                    System.Text.Encoding.UTF8, "application/json")
            });
    }

    internal static async Task<bool> RunWorkerAsync(IServiceProvider services)
    {
        Check(Size is 100 or 500 or 1000 or 5000, "Invalid fixture size");
        switch (Mode)
        {
            case "seed": await SeedAsync(services); break;
            case "data": await DataAsync(services); break;
            case "ui": return false;
            default: throw new ArgumentException("Expected seed, data or ui");
        }
        return true;
    }

    private static async Task SeedAsync(IServiceProvider services)
    {
        var factory = services.GetRequiredService<IDbContextFactory<LibraryDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Check(!await db.LibraryItems.AnyAsync(), "Fixture already exists");
        var path = Profile.CoversPath + Path.DirectorySeparatorChar;
        var pixels = new byte[300 * 400 * 3];
        new Random(22).NextBytes(pixels);
        var image = BitmapSource.Create(300, 400, 96, 96, PixelFormats.Bgr24, null, pixels, 900);
        var encoder = new JpegBitmapEncoder { QualityLevel = 60 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        var bytes = buffer.ToArray();
        for (int i = 1; i <= Size; i++)
            File.WriteAllBytes(Path.Combine(path, FormattableString.Invariant($"{i}.jpg")), bytes);

        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM ids WHERE i < {Size})
            INSERT INTO LibraryItems(Id, MalId, MediaType, StatusId, IsFavorite, RewatchCount, AddedAt, UpdatedAt, UserRating)
            SELECT i, i, CASE WHEN i%2=1 THEN 'Anime' ELSE 'Manga' END,
                   CASE WHEN i%5=0 THEN 3 ELSE 2-i%2 END, i%7=0, 0,
                   '2026-01-01 00:00:00', datetime('2026-02-01','+'||i||' minutes'), 5+i%6 FROM ids;
            INSERT INTO Snapshots(LibraryItemId, Title, Type, Status, Year, Genres, TotalEpisodes, TotalChapters,
                CoverLocalPath, SnapshotAt, DataVersion, MalScore, DurationMinutes, Themes, Demographics)
            SELECT Id, printf('Series %05d',Id), CASE WHEN Id%2=1 THEN 'TV' ELSE 'Manga' END,
                'Finished', 2000+Id%25, CASE WHEN Id%3=0 THEN '["Action","Comedy"]' ELSE '["Drama"]' END,
                CASE WHEN Id%2=1 THEN 60 END, CASE WHEN Id=2 THEN 2000 WHEN Id%2=0 THEN 60 END,
                {path}||Id||'.jpg', UpdatedAt, {MediaDataVersion.Current}, 8.2, 24, '[]', '[]' FROM LibraryItems;
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<50)
            INSERT INTO EpisodeProgress(LibraryItemId,EpisodeNumber,IsWatched,WatchedAt)
            SELECT Id,i,1,datetime(UpdatedAt,'+'||i||' days') FROM LibraryItems,n WHERE MediaType='Anime';
            WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<50)
            INSERT INTO ChapterProgress(LibraryItemId,ChapterNumber,IsRead,ReadAt)
            SELECT Id,i,1,datetime(UpdatedAt,'+'||i||' days') FROM LibraryItems,n WHERE MediaType='Manga';
            """);
        await transaction.CommitAsync();
        Check(await db.EpisodeProgress.CountAsync() == Size * 25 && await db.ChapterProgress.CountAsync() == Size * 25,
            "Wrong progress count");
        var settings = services.GetRequiredService<ISettingsService>();
        // Model a current installation, after the one-off repair for older fallback metadata.
        await settings.SetAsync(Core.Common.SettingKeys.RepairFallbackStampedCurrent, "2026-02-01T00:00:00.0000000Z");
        await settings.SetStartupPageAsync("Dashboard");
        await settings.SetThemeAsync("dark");
        await settings.SetLanguageAsync("en");
    }
}
