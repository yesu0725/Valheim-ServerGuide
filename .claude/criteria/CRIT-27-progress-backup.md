# CRIT-27 — Progress Backup and Restore

**Files:** `src/State/ProgressBackup.cs`, `src/State/ProgressAdmin.cs`,
`PlayerProgressStore.Flush/Replace`, `GuidanceSync.PushRestore`, `PlayerProgress.ApplyRestore`

In-game test pending (0.19.0).

## Layout

```
PlayerProgress/Backups/<characterId>/<yyyyMMdd-HHmmss-fff>-<auto|manual|prerestore>.bak
PlayerProgress/Backups/last-run.txt
```

`.bak` in a subfolder: the progress loader reads top-level `*.yml` only, and the guidance loader
reads `*.yml` / `*.yaml` only. Times are UTC.

## Rules

- Authoritative process only. Config: `BackupEnabled` (true), `BackupIntervalHours` (24, 1-168),
  `BackupsToKeep` (7, 1-90).
- Dirty records are saved on the main thread, then files are copied on a worker thread. Reads
  share write and delete access so a save is never blocked.
- A file identical to the newest scheduled/manual backup (ignoring `last_saved`) is skipped.
- A file that does not parse is reported and not backed up, so rotation cannot push out good copies.
- Scheduled and manual backups share one count; `prerestore` copies have their own.
- Admin check is server-side (`ZNet.IsAdmin` on the sender), as for the other admin commands.
- Player and backup arguments are only compared against listed files. No path is built from them.

## Restore

1. Parse and validate the chosen backup (progress section present, same character id).
2. Save unsaved changes, then copy the live file as `prerestore`. Either failing aborts.
3. Replace the record on disk and in memory (the host's dictionary is changed in place).
4. Online remote player: `VSG_ProgRestore` with a token. The server drops that peer's deltas until
   `VSG_ProgRestoreAck` returns the token. Delivery is ordered, so everything sent before the ack
   was made against the old state. The client discards unsent deltas and replaces its mirror.

A client older than 0.19.0 never confirms: its changes stay ignored until it reconnects, and it
then receives the restored file.

A restore covers `VSG.*` progress only. Rewards already granted are not taken back, and a quest
that returns to unfinished can grant them again. Global-scope keys are world data and are not included.
