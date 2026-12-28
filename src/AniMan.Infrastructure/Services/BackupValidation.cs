using System.Text;
using System.Text.Json;
using AniMan.Core.Domain.Enums;

namespace AniMan.Infrastructure.Services;

/// <summary>
/// Validated backup contents produced before modifying the library. Small backups stay in
/// memory; larger backups spill validated entries to a temporary NDJSON file so memory stays
/// bounded and the imported data still cannot change if the source file is edited later.
/// </summary>
internal sealed class BackupValidation : IDisposable
{
    private readonly List<(LibraryItemDto Item, MediaType Type)>? _inMemoryItems;
    private readonly string? _stagedFilePath;
    private readonly JsonSerializerOptions? _serializerOptions;
    private bool _disposed;

    internal BackupValidation(
        IReadOnlyList<StatusDto> statuses,
        int validCount,
        IReadOnlyList<(int Row, string Field)> errors,
        IReadOnlyList<int> duplicateRows,
        IReadOnlyList<int> missingMetadataRows,
        IReadOnlyList<int> dateOrderWarnings,
        List<(LibraryItemDto Item, MediaType Type)>? inMemoryItems,
        string? stagedFilePath,
        JsonSerializerOptions? serializerOptions)
    {
        Statuses = statuses;
        ValidCount = validCount;
        Errors = errors;
        DuplicateRows = duplicateRows;
        MissingMetadataRows = missingMetadataRows;
        DateOrderWarnings = dateOrderWarnings;
        _inMemoryItems = inMemoryItems;
        _stagedFilePath = stagedFilePath;
        _serializerOptions = serializerOptions;
    }

    public IReadOnlyList<StatusDto> Statuses { get; }
    public int ValidCount { get; }
    public IReadOnlyList<(int Row, string Field)> Errors { get; }
    public IReadOnlyList<int> DuplicateRows { get; }
    public IReadOnlyList<int> MissingMetadataRows { get; }
    public IReadOnlyList<int> DateOrderWarnings { get; }
    public bool IsDisposed => _disposed;
    internal bool IsSpilledToDisk => _stagedFilePath is not null;
    internal string? StagedFilePath => _stagedFilePath;

    /// <summary>Materializes items (intended for small backups and unit tests).</summary>
    public IReadOnlyList<(LibraryItemDto Item, MediaType Type)> Items =>
        _inMemoryItems ?? EnumerateItems().ToList();

    /// <summary>Streams validated entries one at a time without loading the entire backup into RAM.</summary>
    public IEnumerable<(LibraryItemDto Item, MediaType Type)> EnumerateItems(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_inMemoryItems is not null)
        {
            foreach (var entry in _inMemoryItems)
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
            }
            yield break;
        }

        if (_stagedFilePath is null)
            yield break;

        using var reader = new StreamReader(_stagedFilePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length == 0) continue;
            var entry = JsonSerializer.Deserialize<StagedItem>(line, _serializerOptions)
                ?? throw new InvalidDataException("Staged backup entry could not be read.");
            yield return (entry.Item, entry.Type);
        }
    }

    internal static string? InvalidField(LibraryItemDto item)
    {
        if (item.Episodes?.Any(e => e is null || e.EpisodeNumber <= 0) == true) return "$.episodes";
        if (item.Chapters?.Any(c => c is null || c.ChapterNumber <= 0) == true) return "$.chapters";
        if (item.Notes?.Any(n => n is null || n.EpisodeNumber <= 0 || n.ChapterNumber <= 0) == true)
            return "$.notes";
        if (item.StreamingOverrides?.Any(o => o is null) == true) return "$.streamingOverrides";
        return null;
    }

    internal sealed record StagedItem(LibraryItemDto Item, MediaType Type);

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    ~BackupValidation() => Dispose(disposing: false);

    private void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;
        TryDeleteFile(_stagedFilePath);
    }

    internal static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temporary staging file.
        }
    }
}
