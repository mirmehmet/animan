using System.Text.Json;
using AniMan.Core.Domain.Enums;

namespace AniMan.Infrastructure.Services;

/// <summary>Only the parsed entries from this inspection may be written to the library.</summary>
internal sealed record BackupValidation(
    IReadOnlyList<StatusDto> Statuses,
    IReadOnlyList<(LibraryItemDto Item, MediaType Type)> Items,
    IReadOnlyList<(int Row, string Field)> Errors,
    IReadOnlyList<int> DuplicateRows,
    IReadOnlyList<int> MissingMetadataRows,
    IReadOnlyList<int> DateOrderWarnings)
{
    public static BackupValidation Inspect(
        LibraryBackup<JsonElement> backup, JsonSerializerOptions options, CancellationToken ct)
    {
        var items = new List<(LibraryItemDto, MediaType)>();
        var errors = new List<(int, string)>();
        var duplicates = new List<int>();
        var missingMetadata = new List<int>();
        var dateWarnings = new List<int>();
        var seen = new HashSet<(int, MediaType)>();
        var row = 0;
        foreach (var entry in backup.Items ?? [])
        {
            ct.ThrowIfCancellationRequested();
            row++;
            LibraryItemDto? item;
            try
            {
                // A bad date or field type must not hide other recoverable rows.
                item = entry.Deserialize<LibraryItemDto>(options);
            }
            catch (JsonException ex)
            {
                errors.Add((row, ex.Path ?? "$"));
                continue;
            }

            if (item is null || item.MalId <= 0)
                errors.Add((row, "$.malId"));
            else if (!ExportService.TryParseMediaType(item.MediaType, out var type))
                errors.Add((row, "$.mediaType"));
            else if (InvalidField(item) is { } field)
                errors.Add((row, field));
            else if (!seen.Add((item.MalId, type)))
                duplicates.Add(row);
            else
            {
                items.Add((item, type));
                if (string.IsNullOrWhiteSpace(item.Snapshot?.Title))
                    missingMetadata.Add(row);
                // A completed title can be started again later. Preserve both dates.
                if (item.CompletedAt < item.StartedAt)
                    dateWarnings.Add(row);
            }
        }
        return new(backup.Statuses ?? [], items, errors, duplicates, missingMetadata, dateWarnings);
    }

    private static string? InvalidField(LibraryItemDto item)
    {
        if (item.Episodes?.Any(e => e is null || e.EpisodeNumber <= 0) == true) return "$.episodes";
        if (item.Chapters?.Any(c => c is null || c.ChapterNumber <= 0) == true) return "$.chapters";
        if (item.Notes?.Any(n => n is null || n.EpisodeNumber <= 0 || n.ChapterNumber <= 0) == true)
            return "$.notes";
        if (item.StreamingOverrides?.Any(o => o is null) == true) return "$.streamingOverrides";
        return null;
    }
}
