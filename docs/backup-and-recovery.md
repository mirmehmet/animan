# Backups and recovery

Use a portable `.AniMan` backup to move a collection between installations. Use a verified SQLite recovery copy to recover the library database as it existed before an update or Replace.

| Backup | Contents | Location |
| --- | --- | --- |
| Portable `.AniMan` export | Titles including trash, statuses, ratings, progress, notes, metadata and streaming overrides. Settings, cached cover images and `catalog.db` are outside the export. | The file path chosen in Settings. The file is readable, unencrypted JSON. |
| Automatic SQLite recovery copy | A verified copy of `library.db`, including its settings and SQLite changes still in the WAL at backup time. Covers, the catalog and logs are separate files. | `%APPDATA%\AniMan\backups\library-…-before-update.db` or `library-…-before-replace.db`. |

## Export and import a collection

1. In **Settings → Data & Backup**, click **Back Up** and save to a folder you control, ideally outside the AniMan profile. AniMan validates the new file before placing it at the chosen path. The portable file size limit is 256 MiB. Check for **Backup created** and the updated last export time. Store the file where only people you trust with your notes can access it.
2. On the destination, click **Choose File** under **Import Backup**, choose the `.AniMan` file and select **Merge** or **Replace**. Use Merge to add titles while keeping the destination collection. Active destination titles and titles already in both trash lists are kept. When a backup has an active copy of a title in your local trash, you can leave it in trash (the default), restore the local copy or replace it with the backup copy. This last choice replaces local notes and progress for that title.
3. **Replace** clears the destination titles, trash and custom statuses, then imports the backup records. Review both title counts in the confirmation. If the destination has titles or custom statuses, AniMan creates and verifies a recovery copy before writing. If the file mixes valid and invalid records, Replace stops and can offer to Merge only the valid records. Empty and wholly invalid files cannot replace the library.
4. Read the import summary and allow AniMan to restart after success. Check a few titles in both media types for statuses, progress, notes, ratings and trash state. Cover downloads can fail after the library has already been saved. Use **Refresh Data** on the title's page to retry a missing cover when online.

**Delete All Data** clears the library and caches, keeps app preferences, and keeps automatic recovery copies unless you select their separate deletion option. Keep your exported `.AniMan` files outside the profile so they are available even if the profile folder is lost.

## Recover from a failed update or undo a Replace

AniMan verifies each automatic SQLite copy before retaining it. Update and Replace copies rotate independently, with the latest three of each retained during normal cleanup. A fresh database or a launch without pending library migrations needs no update copy. If a required copy cannot be created or verified, the library change stops. After a failed migration, AniMan closes and shows the path of the verified copy when one exists. Recovery requires choosing and restoring a copy yourself.

1. Close AniMan and confirm it has exited. Copy the entire `%APPDATA%\AniMan\` directory to a separate location, including `library.db-wal` and `library.db-shm` if they exist. Keep this archive and the original recovery copy. They preserve the state before your recovery attempt, including changes newer than the recovery copy.
2. Choose the `before-update` copy reported by the error dialog, or the `before-replace` copy from immediately before the import you want to undo. Test a duplicate of that file in a separate Windows account or VM. Create `%APPDATA%\AniMan\` in the isolated account and place the duplicate there as `library.db`. Start from an empty profile directory so no sidecar files from another database are present.
3. Open the isolated profile with the AniMan version that previously used the database schema, or with a newer version that can migrate a copy. If the same update still fails, use the previous version to verify the pre-update copy. Check title counts for anime and manga, then confirm a few statuses, notes, progress dates, ratings, trash entries and preferences. Account for expired trash entries purged on startup.
4. Once verified, close the app again. To put the recovery copy into your regular profile, rename the existing `%APPDATA%\AniMan\` directory to an unused archive name. Create a fresh `%APPDATA%\AniMan\` directory and copy the selected recovery file into it as `library.db`. This keeps the old database and its sidecars together in the archive. Start the app version validated in the isolated run and repeat the checks. AniMan can rebuild the catalog and fetch missing covers as needed. Keep the archived profile until you have confirmed the recovery.

If no verified copy exists, keep the current database and any sidecars together. Look for another known-good SQLite recovery copy or import a portable backup into an isolated profile before attempting to recover the regular profile. See [Data compatibility](data-compatibility.md) for tested input formats.
