using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading;

namespace ValheimServerGuide.State
{
    /// Runs on the authoritative process: the backup schedule and the backup, list and restore
    /// commands (CRIT-27). Every entry point is called on the main thread.
    public static class ProgressAdmin
    {
        private const int ListLimit = 30;

        private static int _running;
        private static DateTime _nextCheck = DateTime.MinValue;
        private static readonly ConcurrentQueue<Action> _finished = new ConcurrentQueue<Action>();

        /// Pumped from Plugin.Update.
        public static void Tick()
        {
            while (_finished.TryDequeue(out var done))
            {
                try { done(); }
                catch (Exception ex) { Plugin.Log.LogWarning($"[backup] could not report result: {ex.Message}"); }
            }

            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            var now = DateTime.UtcNow;
            if (now < _nextCheck) return;
            _nextCheck = now.AddSeconds(60);

            if (!Plugin.BackupEnabled.Value) return;
            var interval = TimeSpan.FromHours(Plugin.BackupIntervalHours.Value);
            if (ProgressBackup.IsDue(PlayerProgressStore.Directory, interval, now))
                StartBackup(ProgressBackup.Auto, null);
        }

        /// Flushes pending progress, then copies on a worker thread.
        private static bool StartBackup(string kind, Action<string> reply)
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return false;

            PlayerProgressStore.SaveAll();
            var dir = PlayerProgressStore.Directory;
            var keep = Plugin.BackupsToKeep.Value;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                ProgressBackup.RunResult result = null;
                string failure = null;
                try
                {
                    result = ProgressBackup.RunAll(dir, kind, keep);
                    ProgressBackup.MarkRan(dir, DateTime.UtcNow);
                }
                catch (Exception ex) { failure = ex.Message; }
                finally { Interlocked.Exchange(ref _running, 0); }

                _finished.Enqueue(() =>
                {
                    var summary = result == null
                        ? $"backup failed: {failure}"
                        : $"backup done: {result.Saved} saved, {result.Unchanged} unchanged, {result.Failed} failed.";
                    if (failure != null) Plugin.Log.LogError($"[backup] {summary}");
                    else Plugin.Log.LogInfo($"[backup] {summary}");
                    if (result != null)
                        foreach (var error in result.Errors) Plugin.Log.LogWarning($"[backup] {error}");
                    reply?.Invoke("vsg_backup: " + summary);
                });
            });
            return true;
        }

        /// `verb` is "backup", "list" or "restore". The caller has already checked for admin.
        public static void Execute(string verb, string who, string backup, Action<string> reply)
        {
            try
            {
                switch (verb)
                {
                    case "backup":
                        reply(StartBackup(ProgressBackup.Manual, reply)
                            ? "vsg_backup: started."
                            : "vsg_backup: a backup is already running.");
                        break;
                    case "list":
                        reply(Describe(who));
                        break;
                    case "restore":
                        reply(Restore(who, backup));
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[backup] {verb} failed: {ex}");
                reply($"vsg_{verb}: failed - {ex.Message}");
            }
        }

        private static string Describe(string who)
        {
            var dir = PlayerProgressStore.Directory;
            var found = ProgressBackup.Find(dir, who);
            if (found.Count == 0) return $"vsg_backups: no progress or backups found for '{who}'.";

            var sb = new StringBuilder();
            foreach (var c in found)
            {
                var names = ProgressBackup.List(dir, c.Id);
                sb.AppendLine($"{c.Name} (character {c.Id}): {names.Count} backup(s), times in UTC, newest first");
                foreach (var name in names.Take(ListLimit)) sb.AppendLine("  " + name);
                if (names.Count > ListLimit) sb.AppendLine($"  ... and {names.Count - ListLimit} older");
            }
            return sb.ToString().TrimEnd();
        }

        private static string Restore(string who, string backup)
        {
            var dir = PlayerProgressStore.Directory;
            var found = ProgressBackup.Find(dir, who);
            if (found.Count == 0) return $"vsg_restore: no progress or backups found for '{who}'.";
            if (found.Count > 1)
                return $"vsg_restore: several characters are named '{who}'. Use the character id: " +
                       string.Join(", ", found.Select(c => c.Id.ToString()));
            var character = found[0];

            // Validate before anything is touched.
            if (!ProgressBackup.TryRead(dir, character.Id, backup, out var file, out var error))
                return $"vsg_restore: cannot use '{backup}' - {error}. Nothing was changed.";

            if (!PlayerProgressStore.Flush(character.Id))
                return "vsg_restore: the current progress could not be saved first. Nothing was changed.";
            var safety = ProgressBackup.SafetyCopy(dir, character.Id, Plugin.BackupsToKeep.Value);

            if (!PlayerProgressStore.Replace(character.Id, file, out var fileKey))
                return "vsg_restore: could not write the progress file. Nothing was changed.";

            var message = $"vsg_restore: restored {file.Progress.Count} key(s) for {character.Name} " +
                          $"(character {character.Id}) from {backup}." +
                          (safety != null ? $" The previous file is kept as {safety}." : "");

            if (PlayerProgress.Mode == PlayerProgress.StoreMode.Local && PlayerProgress.CharacterId == character.Id)
            {
                PlayerProgress.ApplyRestore(character.Id, null);
                message += " Applied to the host's character.";
            }
            else if (Net.GuidanceSync.PushRestore(character.Id, fileKey, file.Progress))
            {
                message += " The player is online: the progress was sent to them, and their changes are " +
                           "ignored until their game confirms. A player on an older version must reconnect.";
            }
            else
            {
                message += " The player is offline: it applies at their next login.";
            }

            Plugin.Log.LogInfo($"[backup] {message}");
            return message;
        }
    }
}
