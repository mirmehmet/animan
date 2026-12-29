using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

/// <summary>All catalog writers and full resets share one gate across transient service instances.</summary>
internal sealed class CatalogWrites(IDbContextFactory<CatalogDbContext> catalogFactory, ILogger<CatalogService> logger)
{
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    /// <summary>
    /// Runs <paramref name="work"/> while holding the catalog write gate, so no cache refresh
    /// writes in between (used by the full data reset). <paramref name="work"/> must not call
    /// back into CatalogService writes — the gate is not re-entrant.
    /// </summary>
    internal static async Task RunExclusiveAsync(Func<Task> work, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    internal Task ExecuteAsync(Func<CatalogDbContext, Task> write, CancellationToken ct) =>
        RunExclusiveAsync(async () =>
        {
            await using var db = await catalogFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await write(db).ConfigureAwait(false);
        }, ct);

    /// <summary>
    /// Runs a cache write that must never sink an already-successful API response.
    /// The fetched data is the product; the cache is only an optimisation, so a
    /// write failure is logged and swallowed. Cancellation still propagates — that
    /// is the caller giving up, not the cache failing.
    /// </summary>
    internal async Task TryCacheAsync(string what, Func<Task> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex, "Caching {What} failed — serving fetched data uncached", what);
        }
    }
}
