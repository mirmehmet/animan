# Data compatibility

AniMan upgrades the existing `%APPDATA%\AniMan\` profile in place. `library.db` owns the collection and preferences. `catalog.db` and `covers/` hold cached data that the app can rebuild when the relevant online resources are available. The database and portable backup formats have independent version histories.

| Input | Supported behavior | Regression coverage |
| --- | --- | --- |
| Older SQLite libraries | EF Core applies pending library migrations. An existing library with pending changes requires a verified SQLite copy before migration. | [Migration tests](../src/AniMan.Tests/Integration/MigrationTests.cs) cover library schemas from v0.2.5, v0.2.6 and v0.4.0. [Compatibility tests](../src/AniMan.Tests/Integration/LibraryV051Tests.cs) also open a frozen v0.5.1 library. |
| Portable `.AniMan` files | The reader accepts `schemaVersion` 1 and 2, including a saved v0.5.1 export. New exports use schema 2. Files over 256 MiB or with a newer schema are rejected. | [Frozen backup fixtures](../src/AniMan.Tests/Fixtures/) and [large backup tests](../src/AniMan.Tests/Services/LargeBackupTests.cs). |
| Verified SQLite recovery copies | Restore a copy into a separate profile to verify the contents, then use an app version compatible with that schema. A newer executable may migrate it again when launched. | [Migration failure and recovery tests](../src/AniMan.Tests/Integration/LibraryMigrationBackupTests.cs) open a recovery copy in a separate database and verify the fields before and after retrying migration. |

## Identity and relationships

- The stable title key is `(MediaType, MalId)`. Anime and manga can share a MAL ID. A portable import creates local database IDs and reconnects progress, notes, snapshots and streaming overrides to the correct title. Built-in status IDs and persisted settings keys are compatibility contracts. Portable backups resolve statuses by name.
- Compatibility checks compare user fields as well as counts. Check tracking status, favorite, rating, rewatch history, trash state, metadata snapshot, progress flags and dates, notes and overrides. Portable imports normalize supported values and omit unusable link targets or blank notes.
- `StartedAt`, `CompletedAt` and `LastRewatchDate` are calendar dates. Progress, note, added, updated and trash timestamps represent points in time. Display formatting follows the chosen UI language. Keep storage and import parsing independent of UI culture.
- `UserRating` is a decimal from 0 to 10 with one decimal place. A saved zero is a rating. When `UserRating` is absent, a legacy `Score` from 1 to 10 supplies the displayed rating. [`RatingParser`](../src/AniMan.Core/Common/RatingParser.cs) owns normalization and legacy fallback.
- Trash normally expires 30 days after `DeletedAt`, and expired titles are purged on startup. Importing already-expired trash entries preserves their recorded deletion dates and extends the profile's automatic purge deadline to at least 30 days after import. **Empty Trash** remains a permanent action.

For a schema change, add a migration for the affected context and keep the released migrations and frozen fixtures intact. Cover upgrades and backup round trips with isolated data and verify the restored field values and relationships. See [Backups and recovery](backup-and-recovery.md) before opening an older library, and [Development](development.md) for the compatibility test command.
