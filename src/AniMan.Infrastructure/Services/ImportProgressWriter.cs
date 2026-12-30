using AniMan.Core.Domain.Models;
using Microsoft.Data.Sqlite;

namespace AniMan.Infrastructure.Services;

/// <summary>Writes the mapper's deduplicated marks in the same transaction as their EF-created parents.</summary>
internal sealed class ImportProgressWriter : IDisposable
{
    private readonly SqliteCommand _episodes;
    private readonly SqliteCommand _chapters;
    private readonly List<(LibraryItem Item, ICollection<EpisodeProgress> Episodes, ICollection<ChapterProgress> Chapters)> _batch = [];

    internal ImportProgressWriter(SqliteTransaction transaction)
    {
        _episodes = Prepare(transaction, """
            INSERT INTO EpisodeProgress (LibraryItemId, EpisodeNumber, IsWatched, WatchedAt)
            VALUES ($id, $number, $done, $at)
            """);
        _chapters = Prepare(transaction, """
            INSERT INTO ChapterProgress (LibraryItemId, ChapterNumber, IsRead, ReadAt)
            VALUES ($id, $number, $done, $at)
            """);
    }

    private static SqliteCommand Prepare(SqliteTransaction transaction, string sql)
    {
        var command = new SqliteCommand(sql, transaction.Connection, transaction);
        command.Parameters.Add("$id", SqliteType.Integer);
        command.Parameters.Add("$number", SqliteType.Integer);
        command.Parameters.Add("$done", SqliteType.Integer);
        command.Parameters.Add("$at", SqliteType.Text);
        command.Prepare();
        return command;
    }

    // Before Add: avoid tracking one EF entity for every episode and chapter in the batch.
    internal void Stage(LibraryItem item)
    {
        if (item.EpisodeProgress.Count == 0 && item.ChapterProgress.Count == 0) return;
        _batch.Add((item, item.EpisodeProgress, item.ChapterProgress));
        item.EpisodeProgress = [];
        item.ChapterProgress = [];
    }

    // After SaveChanges: use generated local keys, never IDs from the backup.
    internal void Flush(CancellationToken ct)
    {
        foreach (var (item, episodes, chapters) in _batch)
        {
            foreach (var e in episodes)
                Insert(_episodes, item.Id, e.EpisodeNumber, e.IsWatched, e.WatchedAt, ct);
            foreach (var c in chapters)
                Insert(_chapters, item.Id, c.ChapterNumber, c.IsRead, c.ReadAt, ct);
        }
        _batch.Clear();
    }

    private static void Insert(SqliteCommand command, int id, int number, bool done, DateTime? at, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Match UtcDateTimeValueConverter for local, UTC and legacy unspecified timestamps.
        if (at is { Kind: DateTimeKind.Local } local) at = local.ToUniversalTime();
        command.Parameters[0].Value = id;
        command.Parameters[1].Value = number;
        command.Parameters[2].Value = done;
        command.Parameters[3].Value = (object?)at ?? DBNull.Value;
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Import did not insert exactly one progress row.");
    }

    public void Dispose()
    {
        _episodes.Dispose();
        _chapters.Dispose();
    }
}
