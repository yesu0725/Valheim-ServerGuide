using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ValheimServerGuide.State
{
    /// On-disk shape of one character's progress file.
    /// Everything above `progress:` is human-readable bookkeeping — only `progress:` is read back
    /// into the game, so an admin can safely hand-edit a quest key without breaking anything.
    ///
    /// No game or BepInEx references here or in ProgressBackup, so both can be tested on their own.
    public class PlayerProgressFile
    {
        public string PlayerName { get; set; }
        public long CharacterId { get; set; }
        public bool MigratedFromCharacterFile { get; set; }
        public string MigratedAt { get; set; }
        public string LastSaved { get; set; }
        public Dictionary<string, string> Progress { get; set; } = new Dictionary<string, string>();

        /// Throws on malformed YAML; returns null for an empty document.
        public static PlayerProgressFile Parse(string yaml)
            => new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build()
                .Deserialize<PlayerProgressFile>(yaml);

        /// The player name as it appears in file names.
        public static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "player";
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.Trim().Select(c => invalid.Contains(c) || c == '_' ? '-' : c).ToArray();
            var cleaned = new string(chars).Trim('.', ' ');
            return string.IsNullOrEmpty(cleaned) ? "player" : cleaned;
        }
    }
}
