-- 0.1.6: mirror safety check, automatic log clean-up, skipped pairs, and which physical disk
-- each run backed up to. Additive columns only, so an older version of the app can still open a
-- database this migration has already run on.

ALTER TABLE AppSettings ADD COLUMN MirrorSafetyEnabled INTEGER NOT NULL DEFAULT 1;
ALTER TABLE AppSettings ADD COLUMN MirrorSafetyDeletePercent INTEGER NOT NULL DEFAULT 75;
ALTER TABLE AppSettings ADD COLUMN MirrorSafetySourceDropPercent INTEGER NOT NULL DEFAULT 25;
ALTER TABLE AppSettings ADD COLUMN LogRetentionDays INTEGER NOT NULL DEFAULT 90; -- 0 = keep forever

ALTER TABLE FolderPairRunResult ADD COLUMN WasSkipped INTEGER NOT NULL DEFAULT 0;
ALTER TABLE FolderPairRunResult ADD COLUMN DestinationVolumeLabel TEXT NULL;
ALTER TABLE FolderPairRunResult ADD COLUMN DestinationVolumeSerial TEXT NULL;

-- Where this run copied from and to. Looking that up through the folder pair would rewrite
-- history whenever the pair is edited. For runs already recorded, the pair's current paths are
-- the best that is known.
ALTER TABLE FolderPairRunResult ADD COLUMN SourcePath TEXT NULL;
ALTER TABLE FolderPairRunResult ADD COLUMN DestinationPath TEXT NULL;
UPDATE FolderPairRunResult SET
    SourcePath = (SELECT p.SourcePath FROM FolderPair p WHERE p.Id = FolderPairRunResult.FolderPairId),
    DestinationPath = (SELECT p.DestinationPath FROM FolderPair p WHERE p.Id = FolderPairRunResult.FolderPairId);
