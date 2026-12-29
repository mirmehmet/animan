using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using AniMan.Core.Domain.Enums;
using AniMan.Navigation;
using AniMan.ViewModels.Dashboard;
using AniMan.ViewModels.Detail;
using AniMan.ViewModels.Library;
using AniMan.ViewModels.Stats;
using AniMan.Views.Dashboard;
using AniMan.Views.Library;
using AniMan.Views.Stats;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui;

namespace AniMan;

internal static partial class Performance
{
    internal static void Observe(MainWindow window, IServiceProvider services)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -16000;
        window.Top = -16000;
        window.Loaded += async (_, _) =>
        {
            try
            {
                RecordStartup("window");
                await VisitAsync(services);
                File.WriteAllText(Path.Combine(Profile.AppDataPath, "display.txt"),
                    FormattableString.Invariant($"{window.ActualWidth}x{window.ActualHeight} DIP, DPI scale {VisualTreeHelper.GetDpi(window).DpiScaleX}"));
                Application.Current.Shutdown();
            }
            catch (Exception ex) { Fail(ex); }
        };
    }

    private static void RecordStartup(string name) =>
        Record(name, "process", (DateTime.UtcNow - Current.StartTime.ToUniversalTime()).TotalMilliseconds,
            Current.TotalProcessorTime);

    private static async Task WaitAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            Check(timer.Elapsed < TimeSpan.FromSeconds(120), "Page did not become ready");
            await Task.Delay(10);
        }
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }

    private static async Task VisitAsync(IServiceProvider services)
    {
        var nav = services.GetRequiredService<INavigationService>();
        var home = services.GetRequiredService<DashboardViewModel>();
        await WaitAsync(() => home.LoadCommand.ExecutionTask is not null);
        await home.LoadCommand.ExecutionTask!;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Check(home.HasLibraryData && !home.HasSeasonError && home.LibraryErrorMessage is null, "Dashboard failed");
        RecordStartup("startup");

        async Task Navigate<T>(IAsyncRelayCommand command) where T : FrameworkElement
        {
            Check(nav.Navigate(typeof(T)), typeof(T).Name);
            var page = services.GetRequiredService<T>();
            await WaitAsync(() => page.IsLoaded && command.ExecutionTask is not null);
            await command.ExecutionTask!;
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        }

        async Task Library<T>(LibraryViewModelBase vm, string pass) where T : FrameworkElement
        {
            var timer = Sample.Begin();
            await Navigate<T>(vm.LoadCommand);
            Check(vm.LoadErrorMessage is null && vm.Items.Count == Size / 2, "Card count mismatch");
            timer.End(vm.MediaType + "Page", pass);
            await WaitAsync(() => vm.Items.Take(8).All(c => c.CoverImage is not null));
            timer.End(vm.MediaType + "First8", pass);
            // Record the settled population separately from first-view latency.
            var count = -1;
            var stable = 0;
            while (stable < 3 && count < vm.Items.Count)
            {
                await Task.Delay(100);
                var next = vm.Items.Count(c => c.CoverImage is not null);
                stable = count == next ? stable + 1 : 0;
                count = next;
            }
            File.AppendAllText(Path.Combine(Profile.AppDataPath, "covers.csv"),
                $"{Trial},{vm.MediaType},{pass},{count}{Environment.NewLine}");
        }

        foreach (var pass in new[] { "first", "repeat" })
        {
            await Library<AnimeLibraryPage>(services.GetRequiredService<AnimeLibraryViewModel>(), pass);
            var timer = Sample.Begin();
            var stats = services.GetRequiredService<StatsViewModel>();
            await Navigate<StatsPage>(stats.LoadCommand);
            Check(stats.HasData && stats.LoadErrorMessage is null, "Stats failed");
            timer.End("stats", pass);

            await Library<MangaLibraryPage>(services.GetRequiredService<MangaLibraryViewModel>(), pass);
            var detail = services.GetRequiredService<DetailNavigator>();
            timer = Sample.Begin();
            detail.Open(2, MediaType.Manga, 2, "Nav_Dashboard");
            await WaitAsync(() => detail.ActivePage is { IsLoaded: true, DataContext: DetailViewModel
                { IsLoading: false, Pager.Count: 2000, Pager.Visible.Count: 100, HasLoadError: false } });
            timer.End("detail2000", pass);
            var pager = ((DetailViewModel)detail.ActivePage!.DataContext).Pager;
            Check(pager.Loaded.Count() == 100, "Off-page chapter rows were materialized");

            timer = Sample.Begin();
            await Navigate<DashboardPage>(home.LoadCommand);
            Check(home.HasLibraryData && home.LibraryErrorMessage is null, "Dashboard failed");
            timer.End("dashboardReturn", pass);
        }
    }
}
