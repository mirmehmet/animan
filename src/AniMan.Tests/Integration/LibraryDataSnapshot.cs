using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace AniMan.Tests.Integration;

/// <summary>Read the old database independently of EF, before the current model can touch it.</summary>
internal sealed class LibraryDataSnapshot
{
    private static readonly string[] Tables =
    [
        "LibraryItems", "TrackingStatuses", "Snapshots", "EpisodeProgress",
        "ChapterProgress", "Notes", "StreamingOverrides", "Settings"
    ];

    private readonly Dictionary<string, List<Dictionary<string, object>>> _tables = new();

    public static LibraryDataSnapshot Capture(SqliteConnection connection)
    {
        var snapshot = new LibraryDataSnapshot();
        foreach (var table in Tables)
        {
            // All eight tables have a single-column primary key in the first column.
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY 1";
            using var reader = command.ExecuteReader();
            var rows = snapshot._tables[table] = [];
            while (reader.Read())
                rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, reader.GetValue));
        }
        return snapshot;
    }

    public void AssertPreserved(SqliteConnection connection)
    {
        var after = Capture(connection);
        foreach (var (table, rows) in _tables)
        {
            var actual = after._tables[table];
            actual.Should().HaveCount(rows.Count, "migration must preserve rows in {0}", table);
            for (var i = 0; i < rows.Count; i++)
            {
                // New columns are allowed. Old values, including local ids and foreign keys, must survive.
                foreach (var (column, value) in rows[i])
                    actual[i].Should().Contain(column, value, "row {0} of {1} must survive migration", i, table);
            }
        }
        AssertForeignKeys(connection);
    }

    public static void AssertForeignKeys(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check";
        using var reader = command.ExecuteReader();
        if (reader.Read())
            Assert.Fail($"Broken reference from {reader[0]} row {reader[1]} to {reader[2]}");
    }
}
