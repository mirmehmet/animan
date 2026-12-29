using System.Collections.Concurrent;
using AniMan.Core.Interfaces;

namespace AniMan.Infrastructure.Services;

internal sealed class CatalogRefresh(ISettingsService settingsService, BackgroundWork backgroundWork)
{
    // Transient services must agree on which titles are already refreshing.
    private static readonly ConcurrentDictionary<(string Kind, int MalId), byte> InFlightRefreshes = new();

    internal static bool TryBegin(string kind, int malId) => InFlightRefreshes.TryAdd((kind, malId), 0);
    internal static void End(string kind, int malId) => InFlightRefreshes.TryRemove((kind, malId), out _);

    /// <summary>
    /// Runs a fire-and-forget cache refresh at most once per (kind, id) at a time. It gets the
    /// app's shutdown token and is logged, not thrown, if it fails (see <see cref="BackgroundWork"/>).
    /// </summary>
    internal void Queue(string kind, int malId, Func<CancellationToken, Task> refresh)
    {
        if (backgroundWork.Stopping.IsCancellationRequested || !TryBegin(kind, malId))
            return;

        backgroundWork.Run($"{kind} refresh for {malId}", async ct =>
        {
            try
            {
                await refresh(ct).ConfigureAwait(false);
            }
            finally
            {
                End(kind, malId);
            }
        });
    }

    internal async Task<bool> IsStaleAsync(DateTime fetchedAt, CancellationToken ct)
    {
        var refreshDays = await settingsService.GetCacheRefreshDaysAsync(ct).ConfigureAwait(false);
        return fetchedAt.AddDays(refreshDays) < DateTime.UtcNow;
    }
}
