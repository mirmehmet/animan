using AniMan.Core.Common;
using AniMan.Core.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace AniMan.Infrastructure.Services;

/// <summary>
/// Owns the on-disk cover cache (<c>covers/{malId}_{mediatype}.jpg</c>).
/// Downloads never throw — a failed cover is logged and reported as <c>null</c>,
/// so callers can always proceed without an image.
/// </summary>
public sealed class CoverStore(
    IHttpClientFactory httpClientFactory,
    StoragePaths storagePaths,
    ILogger<CoverStore> logger)
{
    public const int MaxCoverBytes = 10 * 1024 * 1024; // 10 MB

    public string GetLocalPath(int malId, MediaType mediaType) =>
        Path.Combine(storagePaths.CoversPath,
            $"{malId}_{mediaType.ToString().ToLowerInvariant()}.jpg");

    /// <summary>
    /// Returns the canonical cover path if a non-empty file already exists on disk; otherwise <c>null</c>.
    /// </summary>
    public string? GetExistingLocalPath(int malId, MediaType mediaType)
    {
        var filePath = GetLocalPath(malId, mediaType);
        return HasNonEmptyFile(filePath) ? filePath : null;
    }

    /// <summary>Downloads <paramref name="url"/> to the canonical path atomically, overwriting any stale copy.</summary>
    public async Task<string?> DownloadAsync(
        int malId, MediaType mediaType, string? url, CancellationToken ct = default)
    {
        if (url is null) return null;

        // The URL can come from an imported backup file or upstream API — accept only the
        // MyAnimeList and AniList cover CDNs: never file://, localhost, private LAN/metadata IPs,
        // or any other host a data source could use to log who is looking at which cover.
        if (!HttpUrlGuard.IsTrustedCoverUrl(url) || !HttpUrlGuard.IsAllowedWebUrl(url, out var uri))
        {
            logger.LogWarning("Rejected unsafe or untrusted cover URL for {MalId}", malId);
            return null;
        }

        var filePath = GetLocalPath(malId, mediaType);
        var tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(storagePaths.CoversPath);

            var http = httpClientFactory.CreateClient("covers");
            var bytes = await http.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaxCoverBytes)
            {
                logger.LogWarning("Rejected cover payload of invalid size ({Bytes} bytes) for {MalId}",
                    bytes.Length, malId);
                return null;
            }

            if (!IsSupportedImage(bytes))
            {
                // An HTML error page or a truncated body would otherwise be cached as a
                // "valid" cover and never be fetched again.
                logger.LogWarning("Rejected cover payload that is not a JPEG/PNG/WebP/GIF image for {MalId}", malId);
                return null;
            }

            await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
            File.Move(tmpPath, filePath, overwrite: true);
            return filePath;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(tmpPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFile(tmpPath);
            logger.LogWarning(ex, "Cover download failed for {MalId} — continuing without cover", malId);
            return null;
        }
    }

    /// <summary>Returns the canonical path if a valid non-empty cover exists on disk, otherwise downloads it.</summary>
    public async Task<string?> EnsureAsync(
        int malId, MediaType mediaType, string? url, CancellationToken ct = default)
    {
        if (GetExistingLocalPath(malId, mediaType) is { } existing)
            return existing;

        return await DownloadAsync(malId, mediaType, url, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes the canonical cover file for the given media item if present on disk.</summary>
    public void Delete(int malId, MediaType mediaType) =>
        TryDeleteFile(GetLocalPath(malId, mediaType));

    /// <summary>Removes cover files in <c>covers/</c> that are not present in <paramref name="referencedFullPaths"/>.</summary>
    public void SweepUnreferenced(ISet<string> referencedFullPaths)
    {
        if (!Directory.Exists(storagePaths.CoversPath))
            return;

        foreach (var file in Directory.GetFiles(storagePaths.CoversPath, "*.jpg"))
        {
            var fullPath = Path.GetFullPath(file);
            if (!referencedFullPaths.Contains(fullPath))
                TryDeleteFile(fullPath);
        }
    }

    /// <summary>
    /// Deletes half-written downloads (<c>*.tmp</c>) left behind by a crash or power loss.
    /// Only files older than an hour, so a download still running elsewhere is never cut.
    /// </summary>
    public void DeleteLeftoverTempFiles()
    {
        if (!Directory.Exists(storagePaths.CoversPath))
            return;

        var cutoff = DateTime.UtcNow.AddHours(-1);
        foreach (var file in Directory.GetFiles(storagePaths.CoversPath, "*.tmp"))
        {
            if (File.GetLastWriteTimeUtc(file) < cutoff)
                TryDeleteFile(file);
        }
    }

    /// <summary>Checks the file signature of the formats the cover CDNs serve and WPF can decode.</summary>
    internal static bool IsSupportedImage(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith(JpegSignature)
        || bytes.StartsWith(PngSignature)
        || bytes.StartsWith("GIF8"u8)
        || (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool HasNonEmptyFile(string path) =>
        new FileInfo(path) is { Exists: true, Length: > 0 };

    private void TryDeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete cover file {Path}", filePath);
        }
    }
}
