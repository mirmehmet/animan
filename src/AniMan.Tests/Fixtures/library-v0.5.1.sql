-- Frozen v0.5.1 (8b21e78) SQLite library with synthetic data. Do not regenerate from newer models.

BEGIN TRANSACTION;

CREATE TABLE "__EFMigrationsLock" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK___EFMigrationsLock" PRIMARY KEY,
    "Timestamp" TEXT NOT NULL
);

CREATE TABLE "__EFMigrationsHistory" (
    "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
    "ProductVersion" TEXT NOT NULL
);

CREATE TABLE "Settings" (
    "Key" TEXT NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
    "Value" TEXT NOT NULL
);

CREATE TABLE "TrackingStatuses" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_TrackingStatuses" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "IsDefault" INTEGER NOT NULL,
    "DisplayOrder" INTEGER NOT NULL,
    "Color" TEXT NULL
);

CREATE TABLE "LibraryItems" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_LibraryItems" PRIMARY KEY AUTOINCREMENT,
    "MalId" INTEGER NOT NULL,
    "MediaType" TEXT NOT NULL,
    "StatusId" INTEGER NOT NULL,
    "Score" INTEGER NULL,
    "IsFavorite" INTEGER NOT NULL,
    "RewatchCount" INTEGER NOT NULL,
    "LastRewatchDate" TEXT NULL,
    "StartedAt" TEXT NULL,
    "CompletedAt" TEXT NULL,
    "UserRating" TEXT NULL,
    "AddedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "DeletedAt" TEXT NULL,
    CONSTRAINT "FK_LibraryItems_TrackingStatuses_StatusId" FOREIGN KEY ("StatusId") REFERENCES "TrackingStatuses" ("Id") ON DELETE CASCADE
);

CREATE TABLE "ChapterProgress" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_ChapterProgress" PRIMARY KEY AUTOINCREMENT,
    "LibraryItemId" INTEGER NOT NULL,
    "ChapterNumber" INTEGER NOT NULL,
    "IsRead" INTEGER NOT NULL,
    "ReadAt" TEXT NULL,
    CONSTRAINT "FK_ChapterProgress_LibraryItems_LibraryItemId" FOREIGN KEY ("LibraryItemId") REFERENCES "LibraryItems" ("Id") ON DELETE CASCADE
);

CREATE TABLE "EpisodeProgress" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_EpisodeProgress" PRIMARY KEY AUTOINCREMENT,
    "LibraryItemId" INTEGER NOT NULL,
    "EpisodeNumber" INTEGER NOT NULL,
    "IsWatched" INTEGER NOT NULL,
    "WatchedAt" TEXT NULL,
    CONSTRAINT "FK_EpisodeProgress_LibraryItems_LibraryItemId" FOREIGN KEY ("LibraryItemId") REFERENCES "LibraryItems" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Notes" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Notes" PRIMARY KEY AUTOINCREMENT,
    "LibraryItemId" INTEGER NOT NULL,
    "EpisodeNumber" INTEGER NULL,
    "ChapterNumber" INTEGER NULL,
    "Content" TEXT NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    CONSTRAINT "FK_Notes_LibraryItems_LibraryItemId" FOREIGN KEY ("LibraryItemId") REFERENCES "LibraryItems" ("Id") ON DELETE CASCADE
);

CREATE TABLE "Snapshots" (
    "LibraryItemId" INTEGER NOT NULL CONSTRAINT "PK_Snapshots" PRIMARY KEY,
    "Title" TEXT NOT NULL,
    "TitleJapanese" TEXT NULL,
    "Synopsis" TEXT NULL,
    "Type" TEXT NULL,
    "Status" TEXT NULL,
    "Studio" TEXT NULL,
    "TotalEpisodes" INTEGER NULL,
    "TotalChapters" INTEGER NULL,
    "TotalVolumes" INTEGER NULL,
    "AiringStart" TEXT NULL,
    "AiringEnd" TEXT NULL,
    "Season" TEXT NULL,
    "Year" INTEGER NULL,
    "MalScore" REAL NULL,
    "Genres" TEXT NOT NULL,
    "CoverLocalPath" TEXT NULL,
    "CoverOriginalUrl" TEXT NULL,
    "StreamingPlatforms" TEXT NULL,
    "SnapshotAt" TEXT NOT NULL, "AgeRating" TEXT NULL, "Authors" TEXT NULL, "DataVersion" INTEGER NOT NULL DEFAULT 1, "Demographics" TEXT NULL, "DurationMinutes" INTEGER NULL, "Source" TEXT NULL, "Themes" TEXT NULL, "TitleEnglish" TEXT NULL,
    CONSTRAINT "FK_Snapshots_LibraryItems_LibraryItemId" FOREIGN KEY ("LibraryItemId") REFERENCES "LibraryItems" ("Id") ON DELETE CASCADE
);

CREATE TABLE "StreamingOverrides" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_StreamingOverrides" PRIMARY KEY AUTOINCREMENT,
    "LibraryItemId" INTEGER NOT NULL,
    "PlatformName" TEXT NOT NULL,
    "Url" TEXT NULL,
    "AddedAt" TEXT NOT NULL,
    CONSTRAINT "FK_StreamingOverrides_LibraryItems_LibraryItemId" FOREIGN KEY ("LibraryItemId") REFERENCES "LibraryItems" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_ChapterProgress_LibraryItemId_ChapterNumber" ON "ChapterProgress" ("LibraryItemId", "ChapterNumber");

CREATE UNIQUE INDEX "IX_EpisodeProgress_LibraryItemId_EpisodeNumber" ON "EpisodeProgress" ("LibraryItemId", "EpisodeNumber");

CREATE UNIQUE INDEX "IX_LibraryItems_MalId_MediaType" ON "LibraryItems" ("MalId", "MediaType");

CREATE INDEX "IX_LibraryItems_StatusId" ON "LibraryItems" ("StatusId");

CREATE INDEX "IX_Notes_LibraryItemId" ON "Notes" ("LibraryItemId");

CREATE INDEX "IX_StreamingOverrides_LibraryItemId" ON "StreamingOverrides" ("LibraryItemId");

CREATE UNIQUE INDEX "IX_TrackingStatuses_Name" ON "TrackingStatuses" ("Name");

CREATE UNIQUE INDEX "IX_Notes_UniqueTarget"
    ON "Notes" ("LibraryItemId", IFNULL("EpisodeNumber", -1), IFNULL("ChapterNumber", -1));

CREATE TRIGGER "TR_TrackingStatuses_RestrictInUse"
BEFORE DELETE ON "TrackingStatuses"
BEGIN
    SELECT RAISE(ABORT, 'FOREIGN KEY constraint failed')
    WHERE EXISTS (SELECT 1 FROM "LibraryItems" WHERE "StatusId" = OLD."Id");
END;

CREATE INDEX "IX_LibraryItems_MediaType_DeletedAt" ON "LibraryItems" ("MediaType", "DeletedAt");

INSERT INTO __EFMigrationsHistory VALUES ('20260726161715_InitialCreate', '10.0.15');

INSERT INTO __EFMigrationsHistory VALUES ('20261028195010_HardenLibraryConstraints', '10.0.15');

INSERT INTO __EFMigrationsHistory VALUES ('20261122153921_AddExtendedSnapshotMetadata', '10.0.15');

INSERT INTO __EFMigrationsHistory VALUES ('20261128092318_AlignModelWithDatabase', '10.0.15');

INSERT INTO TrackingStatuses VALUES (1, 'Watching', 1, 1, NULL);

INSERT INTO TrackingStatuses VALUES (2, 'Reading', 1, 1, NULL);

INSERT INTO TrackingStatuses VALUES (3, 'Completed', 1, 2, NULL);

INSERT INTO TrackingStatuses VALUES (4, 'On-hold', 1, 3, NULL);

INSERT INTO TrackingStatuses VALUES (5, 'Dropped', 1, 4, NULL);

INSERT INTO TrackingStatuses VALUES (6, 'Plan to watch', 1, 5, NULL);

INSERT INTO TrackingStatuses VALUES (7, 'Plan to read', 1, 5, NULL);

INSERT INTO LibraryItems (Id,MalId,MediaType,StatusId,Score,UserRating,IsFavorite,RewatchCount,LastRewatchDate,StartedAt,CompletedAt,AddedAt,UpdatedAt,DeletedAt) VALUES
(1,501,'Anime',1,NULL,'8.5',1,0,NULL,'2026-10-01',NULL,'2026-10-01','2026-12-01',NULL),
(2,501,'Manga',2,NULL,'9.2',0,0,NULL,'2026-10-10',NULL,'2026-10-10','2026-12-01',NULL),
(3,503,'Anime',3,9,NULL,0,1,'2026-12-01','2026-09-01','2026-09-02','2026-09-01','2026-12-01',NULL),
(4,504,'Manga',4,NULL,NULL,1,0,NULL,NULL,NULL,'2026-11-01','2026-11-01',NULL),
(5,505,'Anime',5,NULL,NULL,0,0,NULL,NULL,NULL,'2026-11-01','2026-12-20','2026-12-20'),
(6,506,'Anime',6,NULL,NULL,0,0,NULL,NULL,NULL,'2026-11-01','2026-11-01',NULL),
(7,507,'Manga',7,NULL,NULL,0,0,NULL,NULL,NULL,'2026-11-01','2026-11-01',NULL);

INSERT INTO Snapshots (LibraryItemId,Title,TitleJapanese,Genres,TotalEpisodes,TotalChapters,SnapshotAt,DataVersion,TitleEnglish,DurationMinutes,Authors) VALUES
(1,'Işık Yolu','光の道','["Adventure"]',12,NULL,'2026-12-01',2,'Path of Light',24,NULL),
(2,'Kış Defteri','冬のノート','["Drama"]',NULL,NULL,'2026-12-01',2,NULL,NULL,'["Ay Işık"]'),
(3,'Günbatımı',NULL,'[]',1,NULL,'2026-12-01',1,NULL,NULL,NULL),
(4,'Rüzgâr',NULL,'[]',NULL,50,'2026-11-01',2,NULL,NULL,NULL),
(5,'Sis',NULL,'[]',8,NULL,'2026-11-01',2,NULL,NULL,NULL),
(6,'Şafak',NULL,'[]',NULL,NULL,'2026-11-01',-1,NULL,NULL,NULL),
(7,'Kıyı',NULL,'[]',NULL,10,'2026-11-01',2,NULL,NULL,NULL);

INSERT INTO EpisodeProgress (LibraryItemId,EpisodeNumber,IsWatched,WatchedAt) VALUES
(1,1,1,'2026-10-01 22:10:00'),(1,2,0,NULL),(3,1,1,'2026-09-02'),(5,2,1,'2026-11-02');
INSERT INTO ChapterProgress (LibraryItemId,ChapterNumber,IsRead,ReadAt) VALUES
(2,1,1,'2026-10-10'),(2,3,1,'2026-12-01');
INSERT INTO Notes (LibraryItemId,EpisodeNumber,ChapterNumber,Content,CreatedAt,UpdatedAt) VALUES
(1,NULL,NULL,'Işık ve gölge','2026-10-01','2026-12-01'),
(1,1,NULL,'İlk bölüm · 光','2026-10-01','2026-10-01'),
(2,NULL,3,'Kar yağdı · 雪','2026-12-01','2026-12-01'),
(5,NULL,NULL,'Çöp kutusundaki not','2026-11-02','2026-11-02');
INSERT INTO StreamingOverrides (LibraryItemId,PlatformName,Url,AddedAt) VALUES
(1,'Example','https://example.org/series/501','2026-10-01');
INSERT INTO Settings (Key,Value) VALUES
('Language','tr'),('Theme','dark'),('StartupPage','Manga'),('CacheRefreshDays','14'),('LibraryCardSize','2');
COMMIT;
