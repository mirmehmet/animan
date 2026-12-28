using System.Windows.Threading;
using AniMan.Core.Interfaces;
using AniMan.ViewModels.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Wpf.Ui;

namespace AniMan.ViewModelTests;

/// <summary>One STA dispatcher per test, without starting App, its service host or a window.</summary>
internal static class ViewModelTest
{
    public static Task Run(Func<Task> test)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.UnhandledException += (_, e) =>
                {
                    e.Handled = true;
                    finished.TrySetException(e.Exception);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
                };
                var run = dispatcher.InvokeAsync(async () =>
                {
                    try { await test(); }
                    finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
                }).Task.Unwrap();
                Dispatcher.Run();
                run.GetAwaiter().GetResult();
                finished.TrySetResult();
            }
            catch (Exception ex)
            {
                finished.TrySetException(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}

internal sealed class TestServices
{
    public Mock<ITrackingService> Tracking { get; } = new(MockBehavior.Strict);
    public Mock<ISettingsService> Settings { get; } = new();
    public Mock<ISnackbarService> Notices { get; } = new();
    public Mock<ILibraryVersion> Version { get; } = new();

    public SettingsViewModel CreateSettings() => new(Settings.Object, Tracking.Object,
        Mock.Of<IDataManagementService>(), Mock.Of<IExportService>(), Notices.Object,
        NullLogger<SettingsViewModel>.Instance);
}
