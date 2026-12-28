using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using ValheimServerGuide.Commands;
using ValheimServerGuide.Config;
using ValheimServerGuide.Display;
using ValheimServerGuide.Net;
using ValheimServerGuide.Triggers;

namespace ValheimServerGuide
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency(Jotunn.Main.ModGuid)]
    public class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.valheimserverguide";
        public const string PluginName = "ValheimServerGuide";
        /// The version players see: BepInEx registers the plugin under it, the startup log line
        /// reports it, and mod managers display it. Must match <Version> in the .csproj — the
        /// VerifyPluginVersion build target fails the build if it does not.
        public const string PluginVersion = "0.19.1";

        public static Plugin Instance { get; private set; }
        public static ManualLogSource Log { get; private set; }
        public static GuidanceConfig CurrentConfig { get; internal set; } = GuidanceConfig.Empty;

        // BepInEx config — independent of the vanilla "tutorials enabled" toggle.
        public static ConfigEntry<bool> RavenEnabled { get; private set; }
        public static ConfigEntry<string> IntroMusicName { get; private set; }
        public static ConfigEntry<float> IntroMusicDuration { get; private set; }
        public static ConfigEntry<float> IntroFadeInDuration { get; private set; }
        public static ConfigEntry<float> IntroPreDelay { get; private set; }
        public static ConfigEntry<float> IntroDisplaySeconds { get; private set; }
        public static ConfigEntry<float> IntroFadeOutDuration { get; private set; }
        public static ConfigEntry<string> ChatColor { get; private set; }

        // Codex (Phase 05)
        public static ConfigEntry<bool> CodexEnabled { get; private set; }
        public static ConfigEntry<string> CodexKey { get; private set; }
        public static ConfigEntry<int> CodexFontScale { get; private set; }
        public static ConfigEntry<bool> InventoryButtonEnabled { get; private set; }
        public static ConfigEntry<string> InventoryButtonPosition { get; private set; }

        // HUD Tracker (Phase 04 / 04b)
        public static ConfigEntry<bool> TrackerEnabled { get; private set; }
        public static ConfigEntry<bool> TrackerVisible { get; private set; }
        public static ConfigEntry<string> TrackerPosition { get; private set; }
        public static ConfigEntry<int> TrackerMaxVisible { get; private set; }
        public static ConfigEntry<string> TrackerHotkey { get; private set; }
        public static ConfigEntry<bool> TrackerBadgeEnabled { get; private set; }
        public static ConfigEntry<bool> AutoPinNewQuests { get; private set; }

        // Player progress storage (server-side quest progress files)
        public static ConfigEntry<string> ProgressPath { get; private set; }

        // Progress backups (server-side, CRIT-27)
        public static ConfigEntry<bool> BackupEnabled { get; private set; }
        public static ConfigEntry<int> BackupIntervalHours { get; private set; }
        public static ConfigEntry<int> BackupsToKeep { get; private set; }

        // Discord — server-side only. URL is a secret; do not surface to clients.
        public static ConfigEntry<string> DiscordWebhookUrl { get; private set; }
        public static ConfigEntry<string> DiscordDefaultTemplate { get; private set; }
        public static ConfigEntry<string> DiscordBotUsername { get; private set; }
        public static ConfigEntry<bool> DiscordGuideEnabled { get; private set; }
        public static ConfigEntry<string> DiscordGuideFormat { get; private set; }
        public static ConfigEntry<bool> DiscordQuestStartEnabled { get; private set; }
        public static ConfigEntry<string> DiscordQuestStartWebhookUrl { get; private set; }

        private Harmony _harmony;
        private static GuidanceConfigLoader _loader;
        private static readonly object _loaderLock = new object();
        private static string _configDir;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            RavenEnabled = Config.Bind(
                "Display", "RavenEnabled", true,
                "Enable raven (Hugin) popup mode. Independent of Valheim's 'Tutorials' setting — " +
                "this mod's raven popups will fire even when vanilla raven hints are turned off in game options.");
            IntroMusicName = Config.Bind(
                "Display", "IntroMusicName", "intro",
                "Music track to play while a guidance is shown in 'intro' display mode. " +
                "'intro' is the vanilla Valkyrie-intro track.");
            IntroMusicDuration = Config.Bind(
                "Display", "IntroMusicDuration", 60f,
                "Seconds the intro music stays pinned once it starts. The music plays for at " +
                "least this long even if the player dismisses the on-screen text early. After " +
                "the duration elapses, vanilla MusicMan resumes normal environment-based selection.");
            IntroFadeInDuration = Config.Bind(
                "Display", "IntroFadeInDuration", 3.0f,
                "Seconds to fade the screen to black before the intro text + music start. " +
                "Uses vanilla Hud.m_loadingScreen so no custom assets are needed. Set 0 to disable.");
            IntroPreDelay = Config.Bind(
                "Display", "IntroPreDelay", 1.0f,
                "Seconds to hold on a black screen after the fade-in, before the intro text " +
                "appears. Adds dramatic weight to the transition.");
            IntroDisplaySeconds = Config.Bind(
                "Display", "IntroDisplaySeconds", 15f,
                "How long the intro text stays on screen (seconds) before it auto-fades out. " +
                "The player stays frozen and invulnerable for this whole time, or until they " +
                "press Use/Escape to skip early. Range 1-300.");
            IntroFadeOutDuration = Config.Bind(
                "Display", "IntroFadeOutDuration", 1.0f,
                "Seconds to fade the intro text out when it ends (on skip via Use/Escape or " +
                "when IntroDisplaySeconds elapses). Set 0 for an instant cut.");
            ChatColor = Config.Bind(
                "Display", "ChatColor", "#E0C078",
                "Hex color (with or without leading '#') applied to chat-mode guidance messages, " +
                "so they read distinct from regular say (white) and shout (yellow). Set to empty " +
                "string to disable coloring.");

            TrackerEnabled = Config.Bind(
                "HudTracker", "TrackerEnabled", true,
                "Show the objective tracker widget on the HUD. Set false to hide it entirely " +
                "(the widget GameObject remains in the scene — just inactive).");
            TrackerVisible = Config.Bind(
                "HudTracker", "TrackerVisible", true,
                "Player preference: show the quest tracker (the F10 panel and its badge). Set false " +
                "to hide it; flip it back in game from the Guide Codex header ('Tracker: On/Off'). " +
                "Unlike TrackerEnabled this is never overridden by the server's YAML tracker " +
                "section - but if the server turns the tracker off, this cannot turn it on.");
            TrackerPosition = Config.Bind(
                "HudTracker", "TrackerPosition", "TopRight",
                "Corner the tracker widget anchors to: TopRight | TopLeft | BottomRight | BottomLeft. " +
                "Takes effect on next session start (Hud.Awake).");
            TrackerMaxVisible = Config.Bind(
                "HudTracker", "TrackerMaxVisible", 3,
                "Maximum number of active guide chains shown simultaneously. " +
                "Chains beyond this limit are collapsed into a '+N more' label.");
            TrackerHotkey = Config.Bind(
                "HudTracker", "TrackerHotkey", "F10",
                "KeyCode name for the tracker toggle hotkey (e.g. F9, F10, H). " +
                "See UnityEngine.KeyCode enum for valid values. YAML tracker.hotkey wins when set.");
            TrackerBadgeEnabled = Config.Bind(
                "HudTracker", "TrackerBadgeEnabled", true,
                "Show the persistent corner hint badge (e.g. '[F9] Quests (2)') even when the " +
                "main tracker panel is hidden. YAML tracker.badge_enabled wins when set.");
            AutoPinNewQuests = Config.Bind(
                "HudTracker", "AutoPinNewQuests", true,
                "Pin a multi-step quest to the tracker the moment it starts, so it appears on the " +
                "progress panel without opening the Codex first. Unpinning in the Codex still works " +
                "and is remembered. Set false to pin every quest by hand. A quest whose YAML sets " +
                "auto_track: false is never auto-pinned.");

            CodexEnabled = Config.Bind(
                "Codex", "CodexEnabled", true,
                "Enable the in-game Guide Codex panel. Set false to disable the keybind and " +
                "skip instantiating the panel entirely.");
            CodexKey = Config.Bind(
                "Codex", "CodexKey", "F3",
                "KeyCode name for the Codex toggle hotkey (e.g. F2, F3). " +
                "See UnityEngine.KeyCode enum for valid values.");
            CodexFontScale = Config.Bind(
                "Codex", "CodexFontScale", 100,
                new ConfigDescription(
                    "Text size in the Guide Codex AND the HUD quest tracker (F10), as a percentage of " +
                    "the default (100). Raise it if they are hard to read; rows, headers and buttons " +
                    "grow with the text, and the tracker widens with it. Adjustable in game with the " +
                    "A-/A+ buttons in the Codex header. " +
                    "Applies immediately, even with the Codex open.",
                    new AcceptableValueRange<int>(60, 200)));
            InventoryButtonEnabled = Config.Bind(
                "Codex", "InventoryButtonEnabled", true,
                "Show the 'Quests' button on the inventory screen. Set false to hide it; the Codex " +
                "still opens with CodexKey.");
            InventoryButtonPosition = Config.Bind(
                "Codex", "InventoryButtonPosition", "",
                "Where the inventory 'Quests' button sits, written automatically when you drag it " +
                "(click and drag the button with the inventory open). Clear it to put the button " +
                "back in its default spot, under Lost Scrolls II's 'Tournaments' button.");
            CodexFontScale.SettingChanged += (_, __) =>
            {
                GuidanceCodex.Instance?.Rebuild();
                Display.GuidanceHudTracker.Instance?.ApplyLayout();
                Display.GuidanceHudTracker.Instance?.Refresh();
            };
            TrackerVisible.SettingChanged += (_, __) => Display.GuidanceHudTracker.Instance?.Refresh();
            InventoryButtonEnabled.SettingChanged += (_, __) => InventoryCodexButton.Refresh();
            InventoryButtonPosition.SettingChanged += (_, __) => InventoryCodexButton.Refresh();

            ProgressPath = Config.Bind(
                "PlayerProgress", "ProgressPath", "",
                "Folder holding one quest-progress file per character (server-side save data). " +
                "Leave empty for the default: <BepInEx>/config/" + PluginName + "/PlayerProgress. " +
                "Set an absolute path outside the config tree if your mod manager rewrites config/ " +
                "on update — these files ARE your players' quest progress, so back them up. " +
                "Only the authoritative process uses this (dedicated server, host, or single-player).");

            BackupEnabled = Config.Bind(
                "PlayerProgress", "BackupEnabled", true,
                "Automatically back up quest-progress files into a 'Backups' subfolder of the progress " +
                "folder. vsg_backup and the safety copy taken before a restore work even when this is off. " +
                "Server, host or single-player only.");
            BackupIntervalHours = Config.Bind(
                "PlayerProgress", "BackupIntervalHours", 24,
                new ConfigDescription("Hours between automatic backups. A character whose progress has " +
                    "not changed gets no new backup.", new AcceptableValueRange<int>(1, 168)));
            BackupsToKeep = Config.Bind(
                "PlayerProgress", "BackupsToKeep", 7,
                new ConfigDescription("Backups kept per character; older ones are deleted. The copies " +
                    "taken before a restore are counted separately, with the same limit.",
                    new AcceptableValueRange<int>(1, 90)));

            DiscordWebhookUrl = Config.Bind(
                "Discord", "WebhookUrl", "",
                "Discord webhook URL. Set on the server only — never share this with clients. " +
                "Leave empty to disable all discord announcements.");
            DiscordDefaultTemplate = Config.Bind(
                "Discord", "DefaultTemplate", "**{playerName}** triggered **{topic}**",
                "Default message template when a guidance entry has `announce: { discord: \"\" }` " +
                "(empty string = use default). Tokens: {playerName}, {id}, {topic}, {text}.");
            DiscordBotUsername = Config.Bind(
                "Discord", "BotUsername", "ValheimServerGuide",
                "Username shown for webhook messages in Discord.");
            DiscordGuideEnabled = Config.Bind(
                "Discord", "DiscordGuideEnabled", true,
                "Enable guide-completion webhook POSTs (discord_on_complete). " +
                "Set false to suppress these without affecting kill/event POSTs.");
            DiscordGuideFormat = Config.Bind(
                "Discord", "DiscordGuideFormat", "plain",
                "Format for guide-completion messages: 'plain' (content string) or 'embed' (rich embed).");
            DiscordQuestStartEnabled = Config.Bind(
                "Discord", "QuestStartLogEnabled", true,
                "Enable the quest-start debug log: a separate webhook POST every time a player " +
                "starts a new quest (a chain's first step, or the first fire of any single entry). " +
                "Intended for verifying quests trigger correctly. Requires QuestStartWebhookUrl to be set.");
            DiscordQuestStartWebhookUrl = Config.Bind(
                "Discord", "QuestStartWebhookUrl", "",
                "Discord webhook URL for the quest-start debug log (separate channel from WebhookUrl). " +
                "Server-side only — never share with clients. Leave empty to disable the quest-start log " +
                "regardless of QuestStartLogEnabled.");

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(Assembly.GetExecutingAssembly());

            // Surface the patched-method list so we can see at a glance that
            // Harmony actually attached our hooks (and didn't silently fail).
            foreach (var m in _harmony.GetPatchedMethods())
                Log.LogInfo($"Harmony patched: {m.DeclaringType?.Name}.{m.Name}");

            _configDir = Path.Combine(Paths.ConfigPath, PluginName);

            GuidanceSync.Register();
            GuidanceDisplay.Initialize();
            AdminCommands.Register();
            TimeTrigger.Start();

            // YAML generation policy:
            //   - Dedicated server (Application.isBatchMode == true): start loader immediately.
            //     It's the source of truth and there's no client to wait for.
            //   - Client process: defer. ZNet.Awake postfix decides per-session whether
            //     to start the loader (host/SP -> yes, pure client -> no).
            if (Application.isBatchMode)
            {
                Log.LogInfo("Running in batch mode (dedicated server). Loading guidance YAML now.");
                EnsureLoaderStarted();
            }
            else
            {
                Log.LogInfo("Client process. Guidance YAML will be loaded only if this session hosts a world.");
            }

            Log.LogInfo($"{PluginName} v{PluginVersion} loaded.");
        }

        /// Idempotent: safe to call from both batch-mode Awake and ZNet.Awake (host path).
        public static void EnsureLoaderStarted()
        {
            lock (_loaderLock)
            {
                if (_loader != null) return;
                Directory.CreateDirectory(_configDir);
                _loader = new GuidanceConfigLoader(_configDir);
                _loader.ConfigChanged += Instance.OnConfigChanged;
                _loader.Start();
                Log.LogInfo($"Guidance YAML loader started ({_configDir}).");
            }
        }

        public static void ShutdownLoader()
        {
            lock (_loaderLock)
            {
                if (_loader == null) return;
                _loader.Dispose();
                _loader = null;
                Log.LogInfo("Guidance YAML loader stopped.");
            }
        }

        private void OnConfigChanged(GuidanceConfig newConfig)
        {
            // Server authority guard: a client's local YAML must never override
            // what the remote server has pushed. Only the authoritative process
            // (dedicated server, host, or single-player) accepts local edits.
            var authoritative = ZNet.instance == null || ZNet.instance.IsServer();
            if (!authoritative)
            {
                Log.LogInfo("Local YAML edit ignored — remote server's config takes priority.");
                return;
            }

            CurrentConfig = newConfig;
            GuidanceDisplay.RegisterTutorials(newConfig);
            RavenCompendium.Reconcile("config reloaded");
            TimedTrigger.OnConfigChanged(newConfig);

            // Server pushes the new config to all connected clients.
            if (ZNet.instance != null && ZNet.instance.IsServer())
            {
                GuidanceSync.BroadcastToClients(newConfig);
            }

            // Re-apply tracker layout (position/size/font from the YAML `tracker:` section) and
            // refresh rows so any in-progress chains from the reloaded config appear immediately.
            Display.GuidanceHudTracker.Instance?.ApplyLayout();
            Display.GuidanceHudTracker.Instance?.Refresh();

            // Seed item_acquired count-goal progress from current inventory in case the player
            // already holds qualifying items when the config first loads or reloads.
            Triggers.ItemAcquiredTrigger.CheckAllCountGoals();

            // 10-F: Notify local admins of the reload. Only shown to admin players; non-admins
            // see nothing. The SynchronizationManager.PlayerIsAdmin check uses Jötunn's cached
            // admin list so it works for both host and dedicated-server admin clients.
            if (Player.m_localPlayer != null && MessageHud.instance != null
                && Jotunn.Managers.SynchronizationManager.Instance?.PlayerIsAdmin == true)
            {
                MessageHud.instance.ShowMessage(MessageHud.MessageType.TopLeft,
                    $"[VSG] Guide config reloaded — {newConfig.Guidances.Count} entries loaded.");
            }
        }

        /// Pumps the YAML loader on the Unity main thread. FileSystemWatcher events fire
        /// on a background thread where Unity/ZRoutedRpc calls are illegal (they throw and
        /// get swallowed) — that is why YAML edits previously needed a server restart to
        /// reach connected clients. Tick() applies the debounced reload here so the broadcast
        /// and HUD refresh run on the main thread and propagate live.
        private void Update()
        {
            GuidanceConfigLoader loader;
            lock (_loaderLock) { loader = _loader; }
            loader?.Tick();
            // Safety net: if the OnSpawned hook was missed (m_localPlayer assigned late), bind
            // the progress store here rather than leaving the player unable to fire anything.
            if (Player.m_localPlayer != null && State.PlayerProgress.CharacterId == 0
                && State.PlayerProgress.Mode == State.PlayerProgress.StoreMode.Unbound)
            {
                GuidanceSync.EnsureProgressSession(Player.m_localPlayer);
            }
            // Flush this frame's quest-progress changes to the server (client) and enforce the
            // progress handshake timeout; then write any dirty progress files (host / server).
            State.PlayerProgress.Tick();
            State.PlayerProgressStore.Tick();
            State.ProgressAdmin.Tick();
            GuidanceDisplay.Tick();
            // Emit everything queued for the vanilla centre message this frame as one multi-line
            // toast, so several quests advancing on the same action are all visible.
            Display.CenterToast.Flush();
        }

        private void OnDestroy()
        {
            // Last chance to get progress onto disk — a server shutdown lands here.
            try { State.PlayerProgress.FlushNow(); }
            catch (System.Exception ex) { Log.LogError($"[progress] shutdown flush failed: {ex.Message}"); }
            State.PlayerProgressStore.SaveAll();

            ShutdownLoader();
            _harmony?.UnpatchSelf();
        }
    }
}
