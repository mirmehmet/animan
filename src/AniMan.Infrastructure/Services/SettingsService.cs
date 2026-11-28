using AniMan.Core.Domain.Models;
using AniMan.Core.Interfaces;
using AniMan.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using AniMan.Core.Common;

namespace AniMan.Infrastructure.Services;

public sealed class SettingsService(
    IDbContextFactory<LibraryDbContext> dbFactory,
    ILogger<SettingsService> logger) : ISettingsService, IDisposable
{
    private const int DefaultCacheRefreshDays = 7;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int? _cachedRefreshDays;

    public async Task<string> GetAsync(string key, string defaultValue = "", CancellationToken ct = default)
    {
        // Read failures fall back to the default — settings reads run during
        // startup and must never prevent the app from launching.
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var setting = await db.Settings.FindAsync([key], ct).ConfigureAwait(false);
            return setting?.Value ?? defaultValue;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read setting {Key}, using default", key);
            return defaultValue;
        }
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var existing = await db.Settings.FindAsync([key], ct).ConfigureAwait(false);
            if (existing is null)
                db.Settings.Add(new AppSetting { Key = key, Value = value });
            else
                existing.Value = value;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            if (string.Equals(key, SettingKeys.CacheRefreshDays, StringComparison.Ordinal))
                _cachedRefreshDays = ParseAndClampRefreshDays(value);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void InvalidateCache() => _cachedRefreshDays = null;

    public Task<string> GetThemeAsync(CancellationToken ct = default) => GetAsync(SettingKeys.Theme, "system", ct);
    public Task SetThemeAsync(string theme, CancellationToken ct = default) => SetAsync(SettingKeys.Theme, theme, ct);
    public Task<string> GetLanguageAsync(CancellationToken ct = default) => GetAsync(SettingKeys.Language, "en", ct);
    public Task SetLanguageAsync(string language, CancellationToken ct = default) => SetAsync(SettingKeys.Language, language, ct);

    public async Task<int> GetCacheRefreshDaysAsync(CancellationToken ct = default)
    {
        if (_cachedRefreshDays is { } cached)
            return cached;

        var val = await GetAsync(SettingKeys.CacheRefreshDays, DefaultCacheRefreshDays.ToString(), ct).ConfigureAwait(false);
        var days = ParseAndClampRefreshDays(val);
        _cachedRefreshDays = days;
        return days;
    }

    public Task<string> GetStartupPageAsync(CancellationToken ct = default) => GetAsync(SettingKeys.StartupPage, "Dashboard", ct);
    public Task SetStartupPageAsync(string page, CancellationToken ct = default) => SetAsync(SettingKeys.StartupPage, page, ct);
    public Task<string> GetFontAsync(CancellationToken ct = default) => GetAsync(SettingKeys.FontFamily, "Segoe UI", ct);
    public Task SetFontAsync(string fontFamily, CancellationToken ct = default) => SetAsync(SettingKeys.FontFamily, fontFamily, ct);

    public void Dispose() => _writeLock.Dispose();

    private static int ParseAndClampRefreshDays(string? value) =>
        int.TryParse(value, out var days) ? Math.Clamp(days, 1, 365) : DefaultCacheRefreshDays;
}
