using System.Globalization;
using AniMan.Core.Common;
using AniMan.Core.Domain;
using AniMan.Core.Domain.Enums;
using AniMan.Core.Statistics;
using AniMan.Localization;
using AniMan.ViewModels.Detail;
using AniMan.ViewModels.Library;
using AniMan.ViewModels.Stats;
using Microsoft.Extensions.Logging.Abstractions;

namespace AniMan.ViewModelTests;

[CollectionDefinition("Application language", DisableParallelization = true)]
public sealed class ApplicationLanguageCollection;

[Collection("Application language")]
public class LocalizedDisplayTests
{
    [Theory]
    [InlineData("en", "1,234", "8.5", "8.75")]
    [InlineData("tr", "1.234", "8,5", "8,75")]
    public Task StatsAndLibrary_UseTheAppLanguageForCountsAndScores(
        string language, string count, string rating, string malScore) => InLanguage(language, async () =>
    {
        var services = new TestServices();
        var title = new StatsItem(new StatsEntry
        {
            StatusId = TrackingStatusIds.Completed,
            Rating = 8.5m,
            MalScore = 8.75,
            Genres = ["Comedy"],
            Year = 2024,
            UnitsDone = 1
        }, null, null);
        var titles = Enumerable.Repeat(title, 1234).ToArray();
        services.Tracking.Setup(t => t.GetStatsAsync(MediaType.Anime, default))
            .ReturnsAsync(Result<IReadOnlyList<StatsItem>>.Success(titles));

        var stats = new StatsViewModel(services.Tracking.Object, services.Version.Object);
        await stats.LoadAsync();

        stats.Tiles.Single(t => t.Label == LocalizationManager.Get("Stats_Completed")).Value.Should().Be(count);
        stats.Tiles.Single(t => t.Label == LocalizationManager.Get("Stats_MeanScore")).Value.Should().Be(rating);
        stats.StatusSegments.Single().Tooltip.Should().Contain(count);
        stats.ScoreColumns.Single(c => c.Count > 0).Tooltip.Should().Contain(count);
        stats.TopGenres.Single().Tooltip.Should().Contain(count);
        stats.YearColumns.Single().Tooltip.Should().Contain(count);
        stats.TasteRows.Single().Tooltip.Should().Contain(count).And.Contain(rating).And.Contain(malScore);
        new LibraryCardViewModel { UserRating = 8.5m }.UserRatingText.Should().Be(rating);
    });

    [Theory]
    [InlineData("en", "Last exported backup:")]
    [InlineData("tr", "Dışa aktarılan son yedek:")]
    public Task ProgressAndBackup_DisplayTheLocalDateInTheAppLanguage(string language, string backupLabel) =>
        InLanguage(language, async () =>
        {
            var timestamp = new DateTime(2024, 11, 23, 13, 42, 0, DateTimeKind.Utc);
            var culture = CultureInfo.GetCultureInfo(language);
            var services = new TestServices();
            services.Settings.Setup(s => s.GetAsync(SettingKeys.LastBackupAt, "", default))
                .ReturnsAsync(timestamp.ToString("O", CultureInfo.InvariantCulture));

            using var gate = new SemaphoreSlim(1);
            var row = new ProgressRowViewModel(services.Tracking.Object, NullLogger.Instance, gate, false);
            row.InitDone(true, timestamp);
            var settings = services.CreateSettings();
            await settings.RefreshLastBackupAsync();

            row.DoneAtDisplay.Should().Be(timestamp.ToLocalTime().ToString("d", culture));
            settings.LastBackupText.Should().Be($"{backupLabel} {timestamp.ToLocalTime().ToString("g", culture)}");
        });

    private static Task InLanguage(string language, Func<Task> test) => ViewModelTest.Run(async () =>
    {
        var previous = LocalizationManager.Culture;
        var previousDefault = CultureInfo.DefaultThreadCurrentCulture;
        var previousDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        LocalizationManager.SetCulture(language);
        try
        {
            await test();
        }
        finally
        {
            LocalizationManager.SetCulture(previous.Name);
            CultureInfo.DefaultThreadCurrentCulture = previousDefault;
            CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUi;
        }
    });
}
