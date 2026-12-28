using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using ValheimServerGuide.Config;
using ValheimServerGuide.Display;
using ValheimServerGuide.Net;
using ValheimServerGuide.Rewards;
using ValheimServerGuide.State;

namespace ValheimServerGuide.Triggers
{
    /// Central match-and-fire logic. Triggers raise a TriggerEvent here; we look up
    /// matching entries from the current config, check gates, and dispatch.
    /// Player-scope: fires locally, persists via PlayerProgress into the server-owned
    /// per-character progress file, optional discord ping.
    /// Global-scope: sends an RPC to the server which marks a world-wide global key
    /// and broadcasts a "play now" RPC to every connected client (including the
    /// originator), so everybody sees the same display.
    /// Chain entries (steps: list): step N fires only after step N-1; progress persists
    /// via ChainState -> PlayerProgress and streams to the server on each advance.
    public static class GuidanceDispatcher
    {
        // ---- Candidate index -----------------------------------------------------
        //
        // Raise() used to walk every entry in the config on every event. That is fine at a
        // dozen quests and silly at two hundred: opening a chest evaluated all 197 entries to
        // discover that none of them listen for `chest_opened` at all.
        //
        // MatchesTrigger's very first test is `t.Type == evt.Type`, and the one special case
        // above it (`timed` with no trigger.id) also requires the entry's own type to be
        // `timed`. So trigger type is a hard precondition for every non-chain match, and
        // bucketing by it cannot change which entries fire. Entries with no trigger, or no
        // trigger type, are dropped from the buckets outright - Matches() returns false for
        // them regardless.
        //
        // Chains are deliberately NOT bucketed. Which trigger a chain listens for depends on
        // the step the player has reached, so its effective type changes as it advances, and
        // HandleChain carries a repair path (MarkComplete on an out-of-range step index) that
        // ran on every event before. They stay in every candidate list, exactly as before.
        //
        // The lists are built in config order, chains interleaved with singles where the YAML
        // declares them, because firing order feeds completedIds and therefore the order of
        // the entry_finished events raised at the end of Raise().
        private static GuidanceConfig _indexedConfig;
        private static readonly Dictionary<string, List<GuidanceEntry>> _candidates =
            new Dictionary<string, List<GuidanceEntry>>(System.StringComparer.OrdinalIgnoreCase);

        /// Entries worth evaluating for `eventType`, in config order. Cached per event type and
        /// rebuilt whenever Plugin.CurrentConfig is replaced - which is the only way the config
        /// ever changes (the loader builds a fresh object; nothing mutates Guidances in place),
        /// so a reference check cannot silently miss a reload the way a manual invalidation hook
        /// could. See invariant 11.
        private static List<GuidanceEntry> CandidatesFor(GuidanceConfig config, string eventType)
        {
            if (!ReferenceEquals(_indexedConfig, config))
            {
                _indexedConfig = config;
                _candidates.Clear();
            }

            var key = eventType ?? string.Empty;
            if (_candidates.TryGetValue(key, out var cached)) return cached;

            var list = new List<GuidanceEntry>();
            foreach (var entry in config.Guidances)
            {
                if (entry == null) continue;
                if (entry.Steps != null && entry.Steps.Count > 0) { list.Add(entry); continue; }
                var type = entry.Trigger?.Type;
                if (!string.IsNullOrEmpty(type) &&
                    string.Equals(type, key, System.StringComparison.OrdinalIgnoreCase))
                    list.Add(entry);
            }

            _candidates[key] = list;
            return list;
        }

        public static void Raise(TriggerEvent evt)
        {
            var player = Player.m_localPlayer;
            if (player == null)
            {
                Plugin.Log.LogDebug($"[dispatch] {evt.Type}/{evt.Subject} ignored: no local player.");
                return;
            }

            // Nothing may fire until this character's progress has arrived from the server.
            // Firing against an empty store would re-run every `once` quest and then persist
            // those duplicate fires back to the server file.
            if (!PlayerProgress.IsReady)
            {
                Plugin.Log.LogDebug($"[dispatch] {evt.Type}/{evt.Subject} deferred: progress not loaded yet.");
                return;
            }

            var config = Plugin.CurrentConfig;
            if (config?.Guidances == null || config.Guidances.Count == 0)
            {
                Plugin.Log.LogDebug($"[dispatch] {evt.Type}/{evt.Subject} ignored: empty config.");
                return;
            }

            var fired = 0;
            var completedIds = new List<string>();

            foreach (var entry in CandidatesFor(config, evt.Type))
            {
                // Chain entries are handled separately from single entries.
                if (entry.Steps != null && entry.Steps.Count > 0)
                {
                    if (HandleChain(entry, evt, player, completedIds)) fired++;
                    continue;
                }

                if (!Matches(entry, evt)) continue;

                // item_acquired entries with a count goal (single or multi) are handled by
                // ItemAcquiredTrigger.CheckCountGoals and must not fire on each individual pickup.
                if (string.Equals(evt.Type, "item_acquired", System.StringComparison.OrdinalIgnoreCase)
                    && entry.Trigger != null
                    && ItemAcquiredTrigger.GetEffectiveGoals(entry.Trigger) != null)
                {
                    Plugin.Log.LogDebug($"[dispatch] '{entry.Id}' item_acquired count-goal — delegated to count path.");
                    continue;
                }

                // kill entries with a count goal (count > 1) accumulate via KillCountTracker and
                // must not fire on each individual kill.
                if (string.Equals(evt.Type, "kill", System.StringComparison.OrdinalIgnoreCase)
                    && entry.Trigger != null && entry.Trigger.Count > 1)
                {
                    Plugin.Log.LogDebug($"[dispatch] '{entry.Id}' kill count-goal — delegated to count path.");
                    continue;
                }

                if (!RequirementsMet(entry, player)) { Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' skipped: requires not met."); continue; }
                if (StopConditionMet(entry, player)) { Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' skipped: stop_when met."); continue; }
                if (entry.Once && SeenTracker.HasFired(player, entry.Id, entry.Scope)) { Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' skipped: already fired (once)."); continue; }
                if (!SeenTracker.CooldownReady(entry.Id, entry.Cooldown, Time.time)) { Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' skipped: cooldown."); continue; }

                var maxFires = entry.Trigger?.MaxFires ?? 0;
                if (maxFires > 0 && SeenTracker.GetFireCount(player, entry.Id) >= maxFires)
                {
                    Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' skipped: max_fires ({maxFires}) reached.");
                    continue;
                }

                if (SeenTracker.IsGlobalScope(entry.Scope))
                {
                    Plugin.Log.LogInfo($"[dispatch] '{entry.Id}' (global) -> server.");
                    GuidanceSync.SendTriggerGlobal(entry.Id, player.GetPlayerName());
                    MaybeLogQuestStart(player, entry);
                    SeenTracker.MarkCooldown(entry.Id, entry.Cooldown, Time.time);
                    // Global entries complete on the receiving client (PlayGlobalReceived),
                    // so we do not add to completedIds here.
                    fired++;
                    continue;
                }

                // Player scope — local display + state.
                Plugin.Log.LogInfo($"[dispatch] firing '{entry.Id}' via mode '{entry.Display?.Mode}'.");
                var rawText = !string.IsNullOrEmpty(entry.Message) ? entry.Message : entry.Display?.Text;
                var rendered = RenderDisplay(entry, null, rawText, evt, player.GetPlayerName());
                GuidanceDisplay.Show(entry, rendered);

                if (entry.Once) SeenTracker.MarkFired(player, entry.Id, entry.Scope);
                if (maxFires > 0) SeenTracker.IncrementFireCount(player, entry.Id);
                SeenTracker.MarkCooldown(entry.Id, entry.Cooldown, Time.time);
                DebugFireLog.Record(player.GetPlayerName(), entry.Id);
                MaybeLogQuestStart(player, entry);

                if (entry.Announce?.Discord != null)
                    GuidanceSync.SendAnnounceRequest(entry.Id, player.GetPlayerName());

                if (entry.DiscordOnComplete)
                    GuidanceSync.SendCompleteAnnounce(entry.Id, player.GetPlayerName());

                if (entry.Rewards != null && entry.Rewards.Count > 0)
                    RewardDispatcher.Grant(entry.Rewards, player,
                        s => TemplateText(s, evt, player.GetPlayerName()),
                        s => TextHighlighter.Apply(s, entry));

                completedIds.Add(entry.Id);
                fired++;
            }

            if (fired == 0)
                Plugin.Log.LogInfo($"[dispatch] {evt.Type}/{evt.Subject} matched no guidance entries.");

            // Raise entry_finished events after the loop to avoid modifying the iteration
            // and to bound any completion-chain recursion to one extra Raise() call per entry.
            foreach (var id in completedIds)
                Raise(new TriggerEvent { Type = "entry_finished", Subject = id });
        }

        /// Handles one event against a chain entry. Returns true when a step fired or counter changed.
        private static bool HandleChain(GuidanceEntry entry, TriggerEvent evt, Player player, List<string> completedIds)
        {
            if (ChainState.IsComplete(player, entry.Id)) return false;

            if (!PrerequisiteChecker.AllSatisfied(entry.Requires, player, Plugin.CurrentConfig))
            {
                Plugin.Log.LogDebug($"[chain] '{entry.Id}' prerequisites not met.");
                return false;
            }

            var stepIndex = ChainState.GetStep(player, entry.Id);
            if (stepIndex >= entry.Steps.Count)
            {
                // Safety: shouldn't happen if MarkComplete is always called, but guard anyway.
                ChainState.MarkComplete(player, entry.Id);
                return false;
            }

            var step = entry.Steps[stepIndex];
            if (step?.Trigger == null) return false;

            // Route to counter or normal path.
            if (step.ProgressGoal > 0)
                return HandleCounterStep(entry, step, stepIndex, evt, player, completedIds);
            return HandleNormalStep(entry, step, stepIndex, evt, player, completedIds);
        }

        /// Normal step: fires as soon as the step's trigger matches.
        private static bool HandleNormalStep(GuidanceEntry entry, GuidanceStep step, int stepIndex,
            TriggerEvent evt, Player player, List<string> completedIds)
        {
            if (!MatchesTrigger(step.Trigger, evt)) return false;
            if (stepIndex == 0) MaybeLogQuestStart(player, entry);
            FireStepDisplay(entry, step, stepIndex, evt, player);
            AdvanceChain(entry, stepIndex, player, completedIds);
            if (stepIndex == 0) AutoPinOnStart(player, entry);
            return true;
        }

        /// Counter step: primary trigger activates the counter; each progress_trigger match
        /// increments it; the step message fires only when the counter reaches progress_goal.
        private static bool HandleCounterStep(GuidanceEntry entry, GuidanceStep step, int stepIndex,
            TriggerEvent evt, Player player, List<string> completedIds)
        {
            // Misconfigured: no progress_trigger supplied — fall back to normal step and warn once.
            if (step.ProgressTrigger == null)
            {
                Plugin.Log.LogWarning($"[chain] '{entry.Id}' step {stepIndex} has progress_goal " +
                    "but no progress_trigger — treating as normal step.");
                return HandleNormalStep(entry, step, stepIndex, evt, player, completedIds);
            }

            var counter = ChainState.GetCounter(player, entry.Id, stepIndex);

            if (counter < 0)
            {
                // Not yet activated. Wait for the primary trigger.
                if (!MatchesTrigger(step.Trigger, evt)) return false;
                if (stepIndex == 0) MaybeLogQuestStart(player, entry);

                // Seed from existing inventory when progress is counted by item_acquired.
                var seed = 0;
                if (step.ProgressTrigger != null &&
                    string.Equals(step.ProgressTrigger.Type, "item_acquired",
                        System.StringComparison.OrdinalIgnoreCase))
                {
                    seed = System.Math.Min(
                        ItemAcquiredTrigger.CountInInventory(player, step.ProgressTrigger.Item),
                        step.ProgressGoal);
                }

                ChainState.SetCounter(player, entry.Id, stepIndex, seed);
                Plugin.Log.LogInfo($"[chain] '{entry.Id}' step {stepIndex} counter activated (seed: {seed}/{step.ProgressGoal}).");
                GuidanceHudTracker.Instance?.Refresh(fromProgress: true);

                if (seed >= step.ProgressGoal)
                {
                    FireStepDisplay(entry, step, stepIndex, evt, player);
                    ChainState.ClearCounter(player, entry.Id, stepIndex);
                    AdvanceChain(entry, stepIndex, player, completedIds);
                }
                if (stepIndex == 0) AutoPinOnStart(player, entry);
                return true;
            }
            else
            {
                // Activated — count progress trigger events.
                if (!MatchesTrigger(step.ProgressTrigger, evt)) return false;
                var newCount = System.Math.Min(counter + 1, step.ProgressGoal);
                ChainState.SetCounter(player, entry.Id, stepIndex, newCount);
                Plugin.Log.LogInfo($"[chain] '{entry.Id}' step {stepIndex} counter: {newCount}/{step.ProgressGoal}.");
                GuidanceHudTracker.Instance?.Refresh(fromProgress: true);

                if (newCount >= step.ProgressGoal)
                {
                    FireStepDisplay(entry, step, stepIndex, evt, player);
                    ChainState.ClearCounter(player, entry.Id, stepIndex);
                    AdvanceChain(entry, stepIndex, player, completedIds);
                }
                return true;
            }
        }

        /// Heading (and Raven tab label) of a raven: its own topic, else the guide's title. The
        /// internal id is only a last resort. A chain step without a topic adds "(2/3)", so the
        /// steps of one guide stay separate pages under the Raven tab.
        internal static string RavenTopic(GuidanceEntry entry, DisplaySpec display, int stepIndex = -1)
        {
            if (display?.Topic != null) return display.Topic;
            var name = string.IsNullOrWhiteSpace(entry.Title) ? entry.Id : entry.Title;
            return stepIndex < 0 ? name : $"{name} ({stepIndex + 1}/{entry.Steps.Count})";
        }

        /// Builds the synthetic entry and calls GuidanceDisplay.Show for one chain step.
        private static void FireStepDisplay(GuidanceEntry entry, GuidanceStep step, int stepIndex,
            TriggerEvent evt, Player player)
        {
            var effectiveDisplay = step.Display ?? entry.Display ?? new DisplaySpec();
            var rawText = !string.IsNullOrEmpty(step.Message) ? step.Message : effectiveDisplay.Text;
            var rendered = RenderDisplay(entry, step, rawText, evt, player.GetPlayerName(),
                stepNum: stepIndex + 1, total: entry.Steps.Count);

            // Each step uses a unique key so raven Tutorial.m_texts entries don't collide.
            var stepKey = entry.Id + "_s" + stepIndex;
            var stepEntry = new GuidanceEntry
            {
                Id = stepKey,
                Display = new DisplaySpec
                {
                    Mode = effectiveDisplay.Mode,
                    Topic = GuidanceDisplay.IsRaven(effectiveDisplay.Mode)
                        ? RavenTopic(entry, effectiveDisplay, stepIndex) : effectiveDisplay.Topic,
                    Text = rendered,
                    Position = effectiveDisplay.Position,
                },
                Scope = entry.Scope,
                Once = false,
            };

            Plugin.Log.LogInfo($"[chain] '{entry.Id}' step {stepIndex} firing via '{effectiveDisplay.Mode}'.");
            GuidanceDisplay.Show(stepEntry, rendered);

            if (entry.Announce?.Discord != null)
                GuidanceSync.SendAnnounceRequest(entry.Id, player.GetPlayerName());
        }

        /// Moves the chain to the next step, or marks it complete when all steps are done.
        private static void AdvanceChain(GuidanceEntry entry, int stepIndex, Player player, List<string> completedIds)
        {
            var nextStep = stepIndex + 1;
            if (nextStep >= entry.Steps.Count)
            {
                ChainState.MarkComplete(player, entry.Id);
                ChainState.SetCompletedVersion(player, entry.Id, entry.Version);
                Plugin.Log.LogInfo($"[chain] '{entry.Id}' complete (all {entry.Steps.Count} steps done).");
                GuidanceHudTracker.Instance?.FlashCompletion(entry.Id);
                DebugFireLog.Record(player.GetPlayerName(), entry.Id);
                if (entry.DiscordOnComplete)
                    GuidanceSync.SendCompleteAnnounce(entry.Id, player.GetPlayerName());
                if (entry.Rewards != null && entry.Rewards.Count > 0)
                    RewardDispatcher.Grant(entry.Rewards, player);
                completedIds.Add(entry.Id);
            }
            else
            {
                ChainState.SetStep(player, entry.Id, nextStep);
                Plugin.Log.LogInfo($"[chain] '{entry.Id}' advanced to step {nextStep}/{entry.Steps.Count}.");
                GuidanceHudTracker.Instance?.Refresh(fromProgress: true);
            }
        }

        /// Called by the VSG_PlayGlobal RPC handler on every client.
        public static void PlayGlobalReceived(string entryId, string sourcePlayerName)
        {
            var config = Plugin.CurrentConfig;
            var entry = config?.Guidances?.Find(g => g.Id == entryId);
            if (entry == null) { Plugin.Log.LogWarning($"[global] received play for unknown id '{entryId}'."); return; }

            Plugin.Log.LogInfo($"[global] showing '{entryId}' (triggered by {sourcePlayerName}).");
            var rawText = !string.IsNullOrEmpty(entry.Message) ? entry.Message : entry.Display?.Text;
            var rendered = RenderDisplay(entry, null, rawText, evt: null, playerName: sourcePlayerName);
            GuidanceDisplay.Show(entry, rendered);
            if (Player.m_localPlayer != null)
                DebugFireLog.Record(Player.m_localPlayer.GetPlayerName(), entry.Id);

            // Global entries complete on each receiving client — raise entry_finished here.
            Raise(new TriggerEvent { Type = "entry_finished", Subject = entryId });
        }

        /// Returns true when all gates (requires, stop_when, once, cooldown, max_fires) pass.
        /// Used by NpcConversationTrigger to validate an entry before opening the panel.
        internal static bool CheckGates(GuidanceEntry entry, Player player)
        {
            // Same reason as Raise(): an unloaded store reads as "nothing done yet".
            if (!PlayerProgress.IsReady) return false;
            if (!RequirementsMet(entry, player)) return false;
            if (StopConditionMet(entry, player)) return false;
            if (entry.Once && SeenTracker.HasFired(player, entry.Id, entry.Scope)) return false;
            if (!SeenTracker.CooldownReady(entry.Id, entry.Cooldown, Time.time)) return false;
            var maxFires = entry.Trigger?.MaxFires ?? 0;
            if (maxFires > 0 && SeenTracker.GetFireCount(player, entry.Id) >= maxFires) return false;
            return true;
        }

        /// Fire an entry directly by ID, bypassing trigger matching.
        /// Respects once/requires/stop_when/cooldown. Used after a conversation choice selects goto.
        internal static void FireById(string entryId)
        {
            var player = Player.m_localPlayer;
            if (player == null) return;
            var config = Plugin.CurrentConfig;
            var entry = config?.Guidances?.Find(g =>
                string.Equals(g.Id, entryId, System.StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                Plugin.Log.LogWarning($"[dispatch] FireById: entry '{entryId}' not found.");
                return;
            }
            if (!CheckGates(entry, player))
            {
                Plugin.Log.LogInfo($"[dispatch] FireById: '{entryId}' gates blocked.");
                return;
            }

            Plugin.Log.LogInfo($"[dispatch] FireById firing '{entryId}'.");
            var rawText = !string.IsNullOrEmpty(entry.Message) ? entry.Message : entry.Display?.Text;
            var rendered = RenderDisplay(entry, null, rawText, null, player.GetPlayerName());
            GuidanceDisplay.Show(entry, rendered);

            if (entry.Once) SeenTracker.MarkFired(player, entry.Id, entry.Scope);
            var maxFiresB = entry.Trigger?.MaxFires ?? 0;
            if (maxFiresB > 0) SeenTracker.IncrementFireCount(player, entry.Id);
            SeenTracker.MarkCooldown(entry.Id, entry.Cooldown, Time.time);
            DebugFireLog.Record(player.GetPlayerName(), entry.Id);
            MaybeLogQuestStart(player, entry);

            Raise(new TriggerEvent { Type = "entry_finished", Subject = entryId });
        }

        /// Fire a single, already-selected entry against a trigger event (for templating).
        /// Unlike Raise(), this does NOT scan/fire other matching entries — the caller has
        /// already chosen exactly one entry (e.g. NpcItemSubmitTrigger.FindEntry, which prefers
        /// a specific item match over a catch-all). Gates are assumed already checked by the caller.
        /// Handles player + global scope and raises entry_finished afterward.
        internal static void FireEntry(GuidanceEntry entry, TriggerEvent evt)
        {
            var player = Player.m_localPlayer;
            if (player == null || entry == null) return;
            if (!PlayerProgress.IsReady)
            {
                Plugin.Log.LogDebug($"[dispatch] FireEntry '{entry.Id}' deferred: progress not loaded yet.");
                return;
            }

            if (SeenTracker.IsGlobalScope(entry.Scope))
            {
                Plugin.Log.LogInfo($"[dispatch] FireEntry '{entry.Id}' (global) -> server.");
                GuidanceSync.SendTriggerGlobal(entry.Id, player.GetPlayerName());
                MaybeLogQuestStart(player, entry);
                SeenTracker.MarkCooldown(entry.Id, entry.Cooldown, Time.time);
                return;
            }

            Plugin.Log.LogInfo($"[dispatch] FireEntry firing '{entry.Id}' via mode '{entry.Display?.Mode}'.");
            var rawText = !string.IsNullOrEmpty(entry.Message) ? entry.Message : entry.Display?.Text;
            var rendered = RenderDisplay(entry, null, rawText, evt, player.GetPlayerName());
            GuidanceDisplay.Show(entry, rendered);

            if (entry.Once) SeenTracker.MarkFired(player, entry.Id, entry.Scope);
            var maxFires = entry.Trigger?.MaxFires ?? 0;
            if (maxFires > 0) SeenTracker.IncrementFireCount(player, entry.Id);
            SeenTracker.MarkCooldown(entry.Id, entry.Cooldown, Time.time);
            DebugFireLog.Record(player.GetPlayerName(), entry.Id);
            MaybeLogQuestStart(player, entry);

            if (entry.Announce?.Discord != null)
                GuidanceSync.SendAnnounceRequest(entry.Id, player.GetPlayerName());
            if (entry.DiscordOnComplete)
                GuidanceSync.SendCompleteAnnounce(entry.Id, player.GetPlayerName());

            if (entry.Rewards != null && entry.Rewards.Count > 0)
                RewardDispatcher.Grant(entry.Rewards, player,
                        s => TemplateText(s, evt, player.GetPlayerName()),
                        s => TextHighlighter.Apply(s, entry));

            Raise(new TriggerEvent { Type = "entry_finished", Subject = entry.Id });
        }

        /// Pins a chain to the HUD tracker the moment it starts (its first step fired, or its first
        /// counter step activated), so the player sees the new quest on the progress panel without
        /// having to find it in the Codex first. Only ever called for step 0, which runs once per
        /// chain, so a player who unpins the quest is never overruled. Skipped when the chain
        /// finished in the same event (a one-step chain, or a counter seeded straight to its goal):
        /// the tracker never shows a complete chain, and the pin would just linger in the save.
        private static void AutoPinOnStart(Player player, GuidanceEntry entry)
        {
            if (player == null || entry == null || !entry.AutoTrack) return;
            if (!(Plugin.AutoPinNewQuests?.Value ?? true)) return;
            if (string.IsNullOrEmpty(entry.Title)) return;          // the tracker cannot show an untitled row
            if (ChainState.IsComplete(player, entry.Id)) return;
            if (TrackedQuestState.IsTracked(player, entry.Id)) return;

            Plugin.Log.LogInfo($"[chain] '{entry.Id}' started — auto-pinned to the tracker.");
            if (GuidanceHudTracker.Instance != null)
                GuidanceHudTracker.Instance.SetTracked(entry.Id, true); // also opens the panel to Titles
            else
                TrackedQuestState.SetTracked(player, entry.Id, true);
        }

        /// Quest-start debug log (separate Discord webhook). Fires exactly once per character
        /// per quest — the first time the player begins it (a chain's first step, or the first
        /// fire of any single entry). Latched in QuestStartLogState so repeat fires, cooldown
        /// re-fires, and later chain steps don't re-log. The webhook URL is server-side, so we
        /// forward the id + player + current location to the server, which resolves base quest
        /// info from its config and posts. Cleared by vsg_reset so a quest can be re-tested.
        private static void MaybeLogQuestStart(Player player, GuidanceEntry entry)
        {
            if (player == null || entry == null || string.IsNullOrEmpty(entry.Id)) return;
            if (QuestStartLogState.WasLogged(player, entry.Id)) return;
            QuestStartLogState.MarkLogged(player, entry.Id);

            var pos = player.transform.position;
            var biome = player.GetCurrentBiome().ToString();
            GuidanceSync.SendQuestStartLog(entry.Id, player.GetPlayerName(), biome, pos);
        }

        private static bool Matches(GuidanceEntry entry, TriggerEvent evt)
        {
            if (entry.Trigger == null) return false;

            // `timed` identifies itself by trigger.id, and TimedTrigger schedules under
            // `trigger.id ?? entry.id`. MatchesTrigger only sees the TriggerSpec, so an entry that
            // omitted trigger.id compared against a null id and never matched — the timer fired on
            // schedule and nothing listened. Resolve the same fallback here.
            if (Eq(entry.Trigger.Type, "timed") && string.IsNullOrEmpty(entry.Trigger.Id))
                return Eq(evt.Type, "timed") && Eq(entry.Id, evt.Subject);

            return MatchesTrigger(entry.Trigger, evt);
        }

        internal static bool MatchesTrigger(TriggerSpec t, TriggerEvent evt)
        {
            if (t == null) return false;
            if (!string.Equals(t.Type, evt.Type, System.StringComparison.OrdinalIgnoreCase)) return false;

            switch (evt.Type.ToLowerInvariant())
            {
                case "craft":            return Eq(t.Item, evt.Subject);
                case "pickup":           return Eq(t.Item, evt.Subject);
                case "kill":             return Eq(t.Creature, evt.Subject);
                case "tamed_creature":   return string.IsNullOrEmpty(t.Creature) ? true : Eq(t.Creature, evt.Subject);
                case "crafting_table_used": return string.IsNullOrEmpty(t.Station) ? true : Eq(t.Station, evt.Subject);
                case "cooking_used":     return string.IsNullOrEmpty(t.Station) ? true : Eq(t.Station, evt.Subject);
                case "portal_used":      return string.IsNullOrEmpty(t.Tag) ? true : Eq(t.Tag, evt.Subject);
                case "ward_activated":
                case "sign_read":
                case "tombstone_picked":
                case "ship_sailed":      return true;
                case "build":            return Eq(t.Piece, evt.Subject);
                case "biome":            return Eq(t.Biome, evt.Subject);
                case "equip":            return Eq(t.Item, evt.Subject);
                case "boss_defeated":    return Eq(t.Creature, evt.Subject);
                case "item_acquired":    return WildcardMatch(t.Item, evt.Subject);
                case "location_entered": return WildcardMatch(t.Location, evt.Subject);
                case "distance":         return WildcardMatch(t.Location, evt.Subject);
                case "npc_interacted":
                case "npc_conversation": return Eq(t.Npc, evt.Subject);
                case "npc_item_submit":
                {
                    if (!Eq(t.Npc, evt.Subject)) return false;
                    // Empty trigger.item = match any item submitted to this NPC.
                    if (string.IsNullOrEmpty(t.Item)) return true;
                    var evtItem = evt.Extra != null && evt.Extra.ContainsKey("item")
                        ? evt.Extra["item"]?.ToString() : null;
                    return Eq(t.Item, evtItem);
                }
                case "skill_level":      return MatchSkillLevel(t, evt.Subject);
                case "timed":            return Eq(t.Id, evt.Subject);
                case "entry_finished":   return Eq(t.Entry, evt.Subject);
                // Lost Scrolls II integration (see docs in that project's ServerGuide-Integration.md).
                // Subject = caste name for recruited/duel_won; "Caste:Level" for level_up.
                case "dvergr_recruited":
                case "dvergr_duel_won":
                case "dvergr_rank_changed":
                // dvergr_rank_first: fired only when a companion reaches #1 (Discord "new champion").
                case "dvergr_rank_first": return string.IsNullOrEmpty(t.Caste) ? true : Eq(t.Caste, evt.Subject);
                case "dvergr_level_up":  return MatchDvergrLevelUp(t, evt.Subject);
                // Party duels (subject = owner name) — no caste filter.
                case "dvergr_party_duel_won":
                case "dvergr_party_rank_changed":
                // dvergr_party_rank_first: fired only when a party reaches #1.
                case "dvergr_party_rank_first": return true;
                // Tournaments (subject = caste name or "party") — optional caste filter.
                case "dvergr_tournament_joined":
                case "dvergr_tournament_match":
                case "dvergr_tournament_won": return string.IsNullOrEmpty(t.Caste) ? true : Eq(t.Caste, evt.Subject);
                // Bounty hunting (subject = the bounty's tier, "1".."5") — optional
                // `tier:` filter so one guidance entry per tier can carry its own
                // reward bundle. dvergr_bounty_valcoin is fired ONLY when the payout
                // roll already succeeded, so its entry needs no chance logic of its own.
                case "dvergr_bounty_resolved":
                case "dvergr_bounty_valcoin": return t.Tier <= 0 ? true : Eq(t.Tier.ToString(), evt.Subject);
                // Type-only matches — no subject filter.
                case "first_login":
                case "chest_opened":
                case "player_death":
                    return true;
                default: return true;
            }
        }

        private static bool Eq(string a, string b)
            => !string.IsNullOrEmpty(a) && string.Equals(a, b, System.StringComparison.OrdinalIgnoreCase);

        /// Supports a trailing `*` wildcard: `"Trophy*"` matches any subject starting with `"Trophy"`.
        private static bool WildcardMatch(string pattern, string value)
        {
            if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(value)) return false;
            if (pattern.EndsWith("*"))
            {
                var prefix = pattern.Substring(0, pattern.Length - 1);
                return value.StartsWith(prefix, System.StringComparison.OrdinalIgnoreCase);
            }
            return string.Equals(pattern, value, System.StringComparison.OrdinalIgnoreCase);
        }

        /// Subject format: `"SkillName:level"` (e.g. `"Woodcutting:2"`).
        private static bool MatchSkillLevel(Config.TriggerSpec t, string subject)
        {
            if (string.IsNullOrEmpty(t.Skill) || string.IsNullOrEmpty(subject)) return false;
            var sep = subject.IndexOf(':');
            if (sep < 0) return false;
            var skillPart = subject.Substring(0, sep);
            var levelStr = subject.Substring(sep + 1);
            if (!int.TryParse(levelStr, out var level)) return false;
            return string.Equals(t.Skill, skillPart, System.StringComparison.OrdinalIgnoreCase)
                   && t.Level == level;
        }

        /// Subject format: `"Caste:level"` (e.g. `"Rogue:3"`), mirroring MatchSkillLevel.
        /// Caste filter is optional; Level filter is optional (0 = any level — fires on every level-up).
        private static bool MatchDvergrLevelUp(Config.TriggerSpec t, string subject)
        {
            if (string.IsNullOrEmpty(subject)) return false;
            var sep = subject.IndexOf(':');
            if (sep < 0) return false;
            var castePart = subject.Substring(0, sep);
            var levelStr = subject.Substring(sep + 1);
            if (!int.TryParse(levelStr, out var level)) return false;
            if (!string.IsNullOrEmpty(t.Caste) && !Eq(t.Caste, castePart)) return false;
            if (t.Level > 0 && t.Level != level) return false;
            return true;
        }

        private static bool RequirementsMet(GuidanceEntry entry, Player player)
            => PrerequisiteChecker.AllSatisfied(entry.Requires, player, Plugin.CurrentConfig);

        private static bool StopConditionMet(GuidanceEntry entry, Player player)
        {
            if (entry.StopWhen == null || entry.StopWhen.Count == 0) return false;
            foreach (var id in entry.StopWhen)
                if (SeenTracker.HasFired(player, id, "player")) return true;
            return false;
        }

        /// Expand template variables in a message string. Unknown variables are left as-is.
        /// step/total are 1-based chain step numbers; pass -1 when not in a chain context.
        internal static string TemplateText(string template, TriggerEvent evt, string playerName,
            int step = -1, int total = -1)
        {
            if (string.IsNullOrEmpty(template)) return template;

            // Current biome from the local player.
            var biomeName = "";
            var lp = Player.m_localPlayer;
            if (lp != null)
                biomeName = lp.GetCurrentBiome().ToString();

            // Skill/level from skill_level events: Subject = "SkillName:level".
            var skillName = "";
            var levelStr  = "";
            if (evt != null && string.Equals(evt.Type, "skill_level",
                    System.StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(evt.Subject))
            {
                var sep = evt.Subject.IndexOf(':');
                if (sep >= 0)
                {
                    skillName = evt.Subject.Substring(0, sep);
                    levelStr  = evt.Subject.Substring(sep + 1);
                }
            }

            // Lost Scrolls II ranking/tournament extras (docs in that project).
            string Extra(string key) =>
                evt?.Extra != null && evt.Extra.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

            // Every trigger fills DisplayName straight from the game (Character.m_name,
            // ItemDrop.m_shared.m_name, Trader.m_name…), and those are localization TOKENS —
            // "$enemy_greyling", not "Greyling". Resolve here, at the single point where they
            // reach player-facing text, so no trigger has to remember to do it.
            var displayName = TriggerUtils.LocalizeName(evt?.DisplayName ?? evt?.Subject ?? "");

            var result = template
                .Replace("{playerName}", playerName ?? "")
                .Replace("{player_name}", playerName ?? "")
                .Replace("{itemName}", displayName)
                .Replace("{creatureName}", displayName)
                .Replace("{biome}", string.IsNullOrEmpty(biomeName) ? (evt?.Subject ?? "") : biomeName)
                .Replace("{skill}", skillName)
                .Replace("{level}", levelStr)
                .Replace("{rank}", Extra("rank"))
                .Replace("{rating}", Extra("rating"))
                .Replace("{companionName}", Extra("companionName"))
                .Replace("{ownerName}", Extra("ownerName"))
                .Replace("{partyName}", Extra("partyName"))
                .Replace("{winSize}", Extra("winSize"))
                .Replace("{opponentOwner}", Extra("opponentOwner"))
                .Replace("{mvpCaste}", Extra("mvpCaste"))
                .Replace("{round}", Extra("round"))
                .Replace("{opponent}", Extra("opponent"))
                .Replace("{mode}", Extra("mode"))
                .Replace("{bracketSize}", Extra("bracketSize"))
                // Bounty hunting. {bountyBiome} is explicit rather than reusing
                // {biome}: that one reports the LOCAL PLAYER's current biome, which
                // is only incidentally the bounty's.
                .Replace("{tier}", Extra("tier"))
                .Replace("{tierName}", Extra("tierName"))
                .Replace("{method}", Extra("method"))
                .Replace("{bountyBiome}", Extra("bountyBiome"))
                .Replace("{caste}", evt?.Subject ?? "");

            if (step >= 0)  result = result.Replace("{step}",  step.ToString());
            if (total >= 0) result = result.Replace("{total}", total.ToString());

            return result;
        }

        /// Template + highlight, in that order: the display pipeline for anything shown on
        /// screen. Highlighting runs last so `highlight:` rules can match text that a token
        /// produced (a player name, a creature name) and never see the tokens themselves.
        ///
        /// Discord paths deliberately call TemplateText directly instead — a webhook post must
        /// not carry TMP `&lt;color&gt;` markup (CRIT-08).
        internal static string RenderDisplay(GuidanceEntry entry, GuidanceStep step, string template,
            TriggerEvent evt, string playerName, int stepNum = -1, int total = -1)
            => TextHighlighter.Apply(TemplateText(template, evt, playerName, stepNum, total), entry, step);

        /// RenderDisplay for the UI surfaces that render outside a fire path — same highlight
        /// rules, but only the event-free tokens (see TemplateLocal).
        internal static string RenderLocal(GuidanceEntry entry, string template, GuidanceStep step = null)
            => TextHighlighter.Apply(TemplateLocal(template), entry, step);

        /// Expand the variables that are knowable without a trigger event, for UI surfaces that
        /// render config text outside a fire path (Guide Codex, HUD tracker, conversation
        /// chrome, raven topic/label, hover text). Without this they print a raw
        /// "{playerName}" / "{player_name}" to the screen.
        ///
        /// Deliberately NOT TemplateText(template, null, name): with a null event that would
        /// blank every event-derived token ({creatureName}, {rank}, …) instead of leaving it
        /// alone. Here an unresolvable token is left verbatim, so nothing silently disappears
        /// from a Codex entry the dispatcher renders correctly when it actually fires.
        internal static string TemplateLocal(string template)
        {
            if (string.IsNullOrEmpty(template)) return template;
            var lp = Player.m_localPlayer;
            if (lp == null) return template;

            var name = lp.GetPlayerName();
            if (!string.IsNullOrEmpty(name))
                template = template
                    .Replace("{playerName}", name)
                    .Replace("{player_name}", name);

            var biome = lp.GetCurrentBiome().ToString();
            if (!string.IsNullOrEmpty(biome))
                template = template.Replace("{biome}", biome);

            return template;
        }

        /// Check every completed chain for a version bump. When entry.Version > the stored
        /// completion version, re-deliver the last step's message as a notification so the player
        /// sees the updated content. Chain progress is never reset. Called on player login.
        public static void CheckVersionUpdates(Player player, GuidanceConfig config)
        {
            if (player == null || config?.Guidances == null) return;
            // An unbound store reports every chain as incomplete, so this would find nothing.
            // PlayerProgress re-runs it once a client's progress file arrives.
            if (!PlayerProgress.IsReady) return;
            foreach (var entry in config.Guidances)
            {
                if (entry.Steps == null || entry.Steps.Count == 0) continue;
                if (!ChainState.IsComplete(player, entry.Id)) continue;

                var seenVersion = ChainState.GetCompletedVersion(player, entry.Id);
                if (entry.Version <= seenVersion) continue;

                // Re-deliver the last step's message (or entry title) as a notification.
                var lastStep = entry.Steps[entry.Steps.Count - 1];
                var rawText = !string.IsNullOrEmpty(lastStep.Message) ? lastStep.Message
                    : lastStep.Display?.Text ?? entry.Title ?? entry.Id;
                var rendered = RenderDisplay(entry, lastStep, rawText, null, player.GetPlayerName());

                if (MessageHud.instance != null)
                {
                    Display.GuidanceDisplay.EnsureTopLeftMessageWraps();
                    MessageHud.instance.ShowMessage(MessageHud.MessageType.TopLeft, rendered);
                }

                Plugin.Log.LogInfo($"[dispatch] Version update for '{entry.Id}': " +
                    $"seen v{seenVersion}, current v{entry.Version}. Re-delivered notification.");
                ChainState.SetCompletedVersion(player, entry.Id, entry.Version);
            }
        }
    }

    /// On player spawn, check whether any completed chains have a config version bump
    /// and re-deliver updated messages as notifications. On a client the progress store is
    /// still in flight here, so PlayerProgress.OnBecameReady runs this again once it lands.
    [HarmonyPatch(typeof(Player), nameof(Player.OnSpawned))]
    internal static class PlayerOnSpawnedDispatchPatch
    {
        private static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            GuidanceDispatcher.CheckVersionUpdates(__instance, Plugin.CurrentConfig);
            ItemAcquiredTrigger.CheckAllCountGoals();
            SkillLevelTrigger.CheckAllSkillLevels();
        }
    }

    public class TriggerEvent
    {
        public string Type;          // craft | pickup | kill | build | biome | ...
        public string Subject;       // prefab name / biome name / "Skill:level"
        // Display name as the game stores it — normally a localization TOKEN ("$enemy_greyling").
        // RenderTemplate resolves it via TriggerUtils.LocalizeName; anything else that shows this
        // to a player must do the same.
        public string DisplayName;
        public Dictionary<string, object> Extra;
    }
}
