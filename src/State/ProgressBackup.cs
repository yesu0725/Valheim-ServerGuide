using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ValheimServerGuide.State
{
    /// File side of progress backup and restore (CRIT-27):
    ///
    ///   <progress folder>/Backups/<characterId>/<yyyyMMdd-HHmmss-fff>-<auto|manual|prerestore>.bak
    ///
    /// The .bak extension and the subfolder keep backups out of everything that reads live
    /// progress (top-level *.yml only) or guidance config (*.yml / *.yaml). Paths are built
    /// only from a numeric character id and from names found by listing the folder, never from
    /// text a player or admin typed.
    public static class ProgressBackup
    {
        public const string FolderName = "Backups";
        public const string Extension = ".bak";
        private const string LastRunFile = "last-run.txt";

        public const string Auto = "auto";
        public const string Manual = "manual";
        public const string PreRestore = "prerestore";
        private const string StampFormat = "yyyyMMdd-HHmmss-fff";

        private static readonly Regex NamePattern =
            new Regex(@"^[0-9]{8}-[0-9]{6}-[0-9]{3}-(auto|manual|prerestore)$", RegexOptions.CultureInvariant);

        /// Serialises the worker thread (scheduled backup) and the main thread (restore).
        private static readonly object Gate = new object();

        public class RunResult
        {
            public int Saved, Unchanged, Failed;
            public List<string> Errors = new List<string>();
        }

        public class Character
        {
            public long Id;
            public string Name;
        }

        private static string CharacterFolder(string progressDir, long id)
            => Path.Combine(progressDir, FolderName, id.ToString(CultureInfo.InvariantCulture));

        /// Live progress files as (name part, character id, path).
        private static IEnumerable<Tuple<string, long, string>> LiveFiles(string progressDir)
        {
            if (!Directory.Exists(progressDir)) yield break;
            foreach (var path in Directory.GetFiles(progressDir, "*.yml"))
            {
                if (!path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) continue;
                var key = Path.GetFileNameWithoutExtension(path);
                var split = key.LastIndexOf('_');
                if (split < 0) continue;
                if (!long.TryParse(key.Substring(split + 1), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var id)) continue;
                yield return Tuple.Create(key.Substring(0, split), id, path);
            }
        }

        public static string FindLivePath(string progressDir, long id)
            => LiveFiles(progressDir).Where(f => f.Item2 == id).Select(f => f.Item3).FirstOrDefault();

        /// Backup names for one character, newest first.
        public static List<string> List(string progressDir, long id)
        {
            var folder = CharacterFolder(progressDir, id);
            if (!Directory.Exists(folder)) return new List<string>();
            return Directory.GetFiles(folder, "*" + Extension)
                .Where(p => p.EndsWith(Extension, StringComparison.Ordinal))
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => NamePattern.IsMatch(n))
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .ToList();
        }

        /// Characters matching a character id or a player name. Only characters that have a
        /// live file or a backup can be returned.
        public static List<Character> Find(string progressDir, string query)
        {
            var known = new Dictionary<long, string>();
            foreach (var f in LiveFiles(progressDir)) known[f.Item2] = f.Item1;

            var root = Path.Combine(progressDir, FolderName);
            if (Directory.Exists(root))
                foreach (var folder in Directory.GetDirectories(root))
                {
                    if (!long.TryParse(Path.GetFileName(folder), NumberStyles.AllowLeadingSign,
                            CultureInfo.InvariantCulture, out var id) || known.ContainsKey(id)) continue;
                    // No live file: take the name from the newest backup that still parses.
                    foreach (var name in List(progressDir, id))
                    {
                        if (!TryRead(progressDir, id, name, out var file, out _)) continue;
                        known[id] = PlayerProgressFile.Sanitize(file.PlayerName);
                        break;
                    }
                }

            query = (query ?? "").Trim();
            if (query.Length == 0) return new List<Character>();
            if (long.TryParse(query, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var wanted)
                && known.ContainsKey(wanted))
                return new List<Character> { new Character { Id = wanted, Name = known[wanted] } };

            var sanitized = PlayerProgressFile.Sanitize(query);
            return known.Where(k => string.Equals(k.Value, sanitized, StringComparison.OrdinalIgnoreCase))
                .Select(k => new Character { Id = k.Key, Name = k.Value })
                .OrderBy(c => c.Id)
                .ToList();
        }

        /// Reads one backup. `name` must be exactly one of the listed backups.
        public static bool TryRead(string progressDir, long id, string name,
                                   out PlayerProgressFile file, out string error)
        {
            file = null;
            error = null;
            lock (Gate)
            {
                if (!List(progressDir, id).Contains(name, StringComparer.Ordinal))
                {
                    error = "no backup by that name";
                    return false;
                }
                try
                {
                    var yaml = ReadShared(Path.Combine(CharacterFolder(progressDir, id), name + Extension));
                    file = Validate(yaml, id);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        private static PlayerProgressFile Validate(string yaml, long id)
        {
            var file = PlayerProgressFile.Parse(yaml);
            if (file == null || file.Progress == null)
                throw new InvalidDataException("the file holds no progress section");
            if (file.CharacterId != id)
                throw new InvalidDataException("the file belongs to a different character");
            return file;
        }

        /// Backs up every live file. A file that does not parse is reported and left out, so
        /// rotation can never replace good backups with a broken one.
        public static RunResult RunAll(string progressDir, string kind, int keep)
        {
            var result = new RunResult();
            foreach (var live in LiveFiles(progressDir).ToList())
            {
                try
                {
                    lock (Gate)
                    {
                        var yaml = ReadShared(live.Item3);
                        Validate(yaml, live.Item2);
                        var newest = List(progressDir, live.Item2).FirstOrDefault(n => !IsPreRestore(n));
                        if (newest != null && SameContent(yaml, ReadShared(
                                Path.Combine(CharacterFolder(progressDir, live.Item2), newest + Extension))))
                        {
                            result.Unchanged++;
                        }
                        else
                        {
                            Write(progressDir, live.Item2, yaml, kind);
                            result.Saved++;
                        }
                        Rotate(progressDir, live.Item2, keep, preRestore: false);
                    }
                }
                catch (Exception ex)
                {
                    result.Failed++;
                    result.Errors.Add($"{Path.GetFileName(live.Item3)}: {ex.Message}");
                }
            }
            return result;
        }

        /// Copy of the current live file, taken before a restore overwrites it. The text is
        /// copied as it is, so even a damaged file is preserved. Returns null when there is no
        /// live file. Throws when the copy cannot be written.
        public static string SafetyCopy(string progressDir, long id, int keep)
        {
            lock (Gate)
            {
                var live = FindLivePath(progressDir, id);
                if (live == null) return null;
                var name = Write(progressDir, id, ReadShared(live), PreRestore);
                Rotate(progressDir, id, keep, preRestore: true);
                return name;
            }
        }

        private static string Write(string progressDir, long id, string content, string kind)
        {
            var folder = CharacterFolder(progressDir, id);
            Directory.CreateDirectory(folder);

            var at = DateTime.UtcNow;
            // List order is what "newest" means, so a new backup always sorts after the last one,
            // even within one millisecond or after the server clock was set back.
            var newest = List(progressDir, id).FirstOrDefault();
            if (newest != null && DateTime.TryParseExact(newest.Substring(0, 19), StampFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
                && at < last.AddMilliseconds(1))
                at = last.AddMilliseconds(1);
            var name = at.ToString(StampFormat, CultureInfo.InvariantCulture) + "-" + kind;

            var target = Path.Combine(folder, name + Extension);
            var temp = target + ".tmp";
            File.WriteAllText(temp, content);
            File.Move(temp, target);
            return name;
        }

        /// Keeps the newest `keep` of one class. Scheduled and manual backups share a count;
        /// pre-restore copies have their own, so restoring cannot push out the daily history.
        private static void Rotate(string progressDir, long id, int keep, bool preRestore)
        {
            foreach (var name in List(progressDir, id)
                         .Where(n => IsPreRestore(n) == preRestore)
                         .Skip(Math.Max(1, keep)))
                File.Delete(Path.Combine(CharacterFolder(progressDir, id), name + Extension));
        }

        private static bool IsPreRestore(string name)
            => name.EndsWith("-" + PreRestore, StringComparison.Ordinal);

        /// Equal apart from the save timestamp.
        private static bool SameContent(string a, string b)
            => string.Equals(Comparable(a), Comparable(b), StringComparison.Ordinal);

        private static string Comparable(string yaml)
            => string.Join("\n", yaml.Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => !l.StartsWith("last_saved:", StringComparison.Ordinal)));

        /// Never blocks the game's own save: others may write, replace or delete meanwhile.
        private static string ReadShared(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd();
        }

        // ── Schedule: remembered on disk, so a server that restarts daily still backs up daily ──

        public static bool IsDue(string progressDir, TimeSpan interval, DateTime utcNow)
        {
            try
            {
                var path = Path.Combine(progressDir, FolderName, LastRunFile);
                if (!File.Exists(path)) return true;
                if (!DateTime.TryParse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var last)) return true;
                // A time far in the future means the clock changed; do not stop backing up.
                return utcNow - last >= interval || last - utcNow > interval;
            }
            catch (IOException) { return false; }
        }

        public static void MarkRan(string progressDir, DateTime utcNow)
        {
            var folder = Path.Combine(progressDir, FolderName);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, LastRunFile), utcNow.ToString("o", CultureInfo.InvariantCulture));
        }
    }
}
