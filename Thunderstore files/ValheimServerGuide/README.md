# ValheimServerGuide

Turn your Valheim server into a guided experience. Write a YAML file on your server and players receive quest objectives, NPC dialogues, lore popups, and rewards — triggered automatically as they play, using only Valheim's own UI.

No custom assets. No custom UI skins. Just your words, delivered through Hugin, the chat, and dramatic cinematic screens.

---

## What it does

**Guides players through your content.** When a player crafts their first weapon, enters a dangerous biome, discovers the trader, or kills a boss — show them a message. Give them a quest. Give them a reward.

**Runs entirely from the server.** You write one YAML file. Every player connected to your server receives it automatically. Update it and save — all players get the new version instantly without restarting.

**Uses vanilla Valheim UI.** Messages appear as Hugin (the raven) popups, system toasts, chat lines, rune-tablet screens, or the dramatic intro cinematic style. Nothing looks out of place.

---

## Quick setup

1. Install this mod on your **server** (and on every player's game via r2modman).
2. Start the server. It creates `BepInEx/config/ValheimServerGuide/guidance.yaml` automatically.
3. Edit that file to add your guidance entries. You can split guidance across as many `*.yaml` / `*.yml` files as you like — including in nested subfolders — and they are all merged.
4. Save. All players receive the update without a restart.

The mod works in **single-player and host & play** as well — the host acts as the server.

Your server also keeps each character's quest progress in `BepInEx/config/ValheimServerGuide/PlayerProgress/`, one file per character. **Include that folder in your backups** — it is your players' quest progress, not config you can regenerate.

The server also backs these files up by itself, once a day, into `PlayerProgress/Backups/`. Admins can use:

| Command | Effect |
|---|---|
| `vsg_backup` | Back up everyone now |
| `vsg_backups <player>` | List a player's backups |
| `vsg_restore <player> <backup>` | Put a backup back, whether the player is online or not |

A restore brings back quest progress, not items or rewards. These backups sit beside the originals, so keep your own off-server backups too.

---

## What you can create

**Triggered messages** — Show a Hugin raven popup, a toast, or a dramatic full-screen text when a player does something specific:

- Crafts an item for the first time
- Enters a biome
- Kills a creature
- Reaches a skill milestone
- Discovers the trader
- Opens a chest
- And many more...

**Multi-step quests** — Chain triggers into a quest with steps. "Gather 10 wood → craft a workbench → build a wall." Each step has its own trigger. A quest pins itself to a draggable on-screen panel (F10) the moment it starts, and players can pin or unpin any quest from the in-game Codex (the **Quests** button on the inventory screen, or F3 → **Pin to Tracker**). The Codex list scrolls, and finished guides can be hidden to keep it short.

**NPC conversations** — Shift + E on Haldor, Hildir, or BogWitch to open a dialogue panel. Give them choices. Fire quests. Grant rewards.

**Item turn-ins** — Have players bring a specific item to a trader NPC to complete a quest step.

**Rewards** — Grant items, skill experience, or status-effect buffs when an entry or quest completes.

**World events** — Mark an entry as `scope: global` and the first player to trigger it fires the display for *every* connected player simultaneously. Perfect for boss kills and world milestones.

**Discord announcements** — Post to a Discord channel when something happens (server-side only; your webhook URL is never exposed to players).

---

## Example

A raven popup when a player crafts their first bronze sword:

```yaml
- id: first_bronze_sword
  trigger:
    type: craft
    item: SwordBronze
  display:
    mode: raven
    topic: "Bronze Edge"
    text: "Forged in fire, this blade cleaves the Black Forest's beasts."
  once: true
```

A world event when the first boss falls:

```yaml
- id: world_eikthyr_fell
  scope: global
  trigger:
    type: kill
    creature: Eikthyr
  display:
    mode: intro
    topic: "The Stag-King Falls"
    text: "Eikthyr is slain. The realm trembles. Your trial begins, traveler."
  once: true
  announce:
    discord: "⚔️ **{playerName}** has slain **Eikthyr** — the first boss has fallen!"
```

Text tokens such as `{playerName}` (or `{player_name}` — the two are aliases), `{creatureName}`, `{itemName}`, and `{biome}` are substituted when the entry fires.

_New in 0.18.0:_ **player settings in the Codex, and a Raven tab that keeps up.** The Guide Codex header now has `A-`/`A+` text size (60–200%, for the Codex *and* the F10 quest tracker), a `Tracker: On/Off` toggle to hide the quest tracker, and a `Quests button: On/Off` toggle — all saved per player, no config editor needed. The inventory's Quests button can be **dragged** anywhere and stays there across logins. And the vanilla compendium's **Raven tab** now follows your YAML: edited ravens update their page, deleted ones are removed, `display.compendium: false` keeps a raven out of it, and `raven_compendium_remove:` cleans up old leftovers.

_New in 0.17.0:_ **new quests pin themselves to the tracker.** When a multi-step quest starts, it now appears on the F10 progress panel straight away, and the panel opens far enough to show it — players no longer have to discover the Codex and pin it by hand before the tracker shows anything. Unpinning still works and is never overruled. Turn it off per quest with `auto_track: false`, or per player with `HudTracker → AutoPinNewQuests`.

_New in 0.16.1:_ **guidance now reaches your players no matter how big your config gets.** The server used to send the whole config as one network message, and Steam refuses any message over 512 KiB — so once a config crossed that line (197 entries was enough) it was rejected and retried every frame, forever. Players got no guidance at all, the server console filled with send errors, and because everything else to that player queued behind the stuck message, the game appeared to pause whenever anyone opened a chest or a crafting station. The config is now compressed and sent in chunks. **Update your server and your players together for this one** — older clients cannot read the new format. Also: entries are indexed by trigger type, so an interaction only checks the quests that could actually match it instead of all of them.

_New in 0.16.0:_ **Valheim 1.0 (Unity 6) support.** This release and everything after it require Valheim 1.0 and cannot run against an older game — update your dedicated server before your players. Reward granting was corrected for a changed game function that would otherwise have flagged earned rewards as cheated, and the BepInEx/Jötunn dependency pins were moved to their Unity 6 builds.

_New in 0.15.0:_ **rewards on a dialogue choice now actually happen.** If you put a `rewards:` block on a choice inside a node-based conversation it was thrown away while the file was being read — no error, no log line, no reward, in every version up to 0.14.0. Flat `conversation.choices:` were always fine, so quest chains built the newer way quietly never paid out. Your YAML needs no changes; a node choice now rewards the moment it is picked, whether it ends the conversation or carries on to another node, and pays at most once per conversation so a looping tree cannot be farmed. Also new: a **Quests button on the inventory screen** opens the Guide Codex, which until now was reachable only by a hotkey nobody had been told about. F3 still works.

_New in 0.14.0:_ **NPC dialogue options with no text are fixed**, and the choice buttons now match Valheim's own dialog buttons. A node choice written `text:` used to render a blank button (only `label:` was accepted there); both spellings work now, in every conversation shape. Choices also get one full-width row each instead of being packed three across, which is what used to wrap an ordinary reply onto three lines and inflate the button to match. Bounty triggers gained an optional `tier:` filter (1–5) plus the `{tier}`, `{tierName}`, `{method}` and `{bountyBiome}` tokens.

_Fixed in 0.13.1:_ **`type: distance` entries now fire on dedicated servers.** Valheim only builds its list of world locations on the machine that generated the world, so a player connected to a dedicated server never received it and the trigger sat silent no matter how close they walked. It now also spots locations standing in the world around the player, and map-icon locations (boss altars, vendors) at any range. On a dedicated server, a very large `radius:` on a location with no map icon is still bounded by how much world the player has loaded.

_New in 0.13.0:_ the **rune reading card and the NPC dialogue panel now match the Guide Codex** — all three are drawn in Valheim's player-inventory window, using its font, its orange-on-parchment colours, its carved wood frame and its real buttons (hover, pressed and disabled states included). Nothing is added to the download; it is read off the running game and falls back to a plain dark panel if it cannot be. Text is a step larger to suit that font, and **buttons now grow to fit a label that wraps onto a second line** instead of the text running out past the button's edge. Any `rune:` size or colour you set yourself still wins — only the defaults moved.

_New in 0.12.0:_ **quest progress is saved on the server**, in one readable file per character under `BepInEx/config/ValheimServerGuide/PlayerProgress/`. Previously it rode along inside each player's own character save, which meant quests finished in single-player showed up as already done when they rejoined your server. Existing progress migrates automatically the first time each character logs in — nothing resets. Back this folder up (or point `ProgressPath` outside `config/`): it *is* your players' quest progress.

_New in 0.12.0:_ the **Guide Codex is drawn in the game's own window** — the player inventory's carved frame, interior boxes, buttons and font, so it matches your install and adds nothing to the download. Its text is a size or two larger to suit that font, its buttons are sized for their labels, and the window now scales with your resolution and GUI scale instead of coming out oversized. Rune readings also use the `width:` you set — the first one of each session used to come out as a narrow column.

_New in 0.12.0:_ the **Guide Codex list scrolls** instead of paging — one continuous list with a scrollbar that appears only when there is more to see. The mouse wheel no longer zooms the camera while the Codex is open, every scrolling area in the mod moves a sensible distance per notch (the detail pane, "Upcoming Steps" and the rune reading could not be wheel-scrolled at all before), and **no game HUD element covers a mod panel any more** — the stamina bar used to draw over NPC dialogue, and the crosshair sat in the middle of every panel. The crosshair and hover text now hide while a panel is open and return when it closes.

_New in 0.11.0:_ the Guide Codex list no longer collapses its rows into blank gaps once the list outgrows the panel. (This version fixed it by **paging** the list; the unreleased note above replaces that with scrolling.) Players can **hide** guides they are done with (`[ ] Hide from list`) and bring them back with `[ ] Show hidden`. New public `vsg_refresh` command rebuilds the Codex and re-pulls the server's config — no admin needed.

_New in 0.10.0:_ panels now size themselves to your text — the NPC conversation panel grows to fit and scrolls instead of cutting long dialogue off, `message` at `position: Center` word-wraps, and no display mode truncates any more. Plus a new `highlight:` block that colours chosen words or phrases inside any text, so the hotkey, the cost or the warning survives a skim.

_New in 0.9.1:_ `{playerName}` now expands everywhere author-written text is shown — the Guide Codex, the HUD tracker, NPC conversation headers and choice buttons, raven/intro topics, NPC hover text, and every reward message — instead of only in the message shown at the moment an entry fires.

_New in 0.9.0:_ the **rune** display mode is now a fully customizable, game-themed panel — set your own header/body/list fonts, colors, and alignment per entry, add a bullet list, and enjoy a smooth fade in/out. Plus seven new Lost Scrolls II trigger types for party duels, the party ladder, and bracket tournaments.

---

## Documentation

Full configuration guides, all trigger types, display mode options, quest chains, NPC conversation setup, reward configuration, and admin commands are covered in the [Wiki](https://github.com/yesu0725/Valheim-ServerGuide/wiki).

---

## Disclaimer

This mod is **created using AI**. No other mods were copied during the process. All feature ideas come from the uploader and are mainly to cater to the needs of the **TaegukGaming community server**. If any features or ideas look similar to other mods, these are not intentional.

This mod is **free to use as is**. Voluntary support is appreciated.

---

**Version:** 0.19.0
**Source / issues / wiki:** https://github.com/yesu0725/Valheim-ServerGuide
