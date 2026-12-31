// Things the player changes in the Dashboard that should survive restarts: nameplate choices
// and the parts inserted into each trap. Saved to player.json next to the server.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OMDU.Server;

public sealed class PlayerState
{
    public ulong Avatar { get; set; }
    public ulong Background { get; set; }
    public ulong Badge { get; set; }
    public ulong Title { get; set; }

    // Trap gear GUID -> part GUID per slot. Index 0 is unused by the Dashboard; slots are 1-3.
    public Dictionary<ulong, ulong[]> TrapParts { get; set; } = new();

    public const int SlotCount = 4;

    // ------------------------------------------------------------ progression
    // Bumped to wipe progression once (level, XP, missions, tutorials, stats).
    public const int CurrentProgressVersion = 2;   // 2: owned items, cards, currencies, chests
    public int ProgressVersion { get; set; }
    public bool StarterPending { get; set; }
    // Consumable stock (potions and scrolls) by item GUID; ConsumablesVersion 0 = not set up yet.
    public Dictionary<ulong, uint> Consumables { get; set; } = new();
    public int ConsumablesVersion { get; set; }
    public bool HeroesInitialized { get; set; }   // starter heroes given, the others locked   // starter items still to be given (needs the game data)
    public uint Level { get; set; } = 1;
    public ulong XP { get; set; }
    // "campaign:mission" -> status (Started / Completed)
    public Dictionary<string, eMissionStatus> Missions { get; set; } = new();
    public List<TutorialEntry> Tutorials { get; set; } = new();
    public List<ulong> CompletedOfflineTutorialMaps { get; set; } = new();
    public int Games { get; set; }
    public int Wins { get; set; }

    // Owned progression items (traps, parts, gear, guardians, traits): GUID -> cards/strength.
    public Dictionary<ulong, OwnedItem> Owned { get; set; } = new();
    public ulong Skulls { get; set; }
    public ulong Gold { get; set; }
    public ulong Gibs { get; set; }
    // Earned chests waiting in the Dashboard's inventory, and the 3/5-star chests already earned.
    public List<PendingChest> PendingChests { get; set; } = new();
    public HashSet<string> StarChestsEarned { get; set; } = new();
    public ulong LastMessageId { get; set; }

    // Daily quests (Quests.cs): the quest day, the active quest per slot, slots replaced today.
    public string QuestDay { get; set; } = "";
    public List<ActiveQuest> ActiveQuests { get; set; } = new();
    public HashSet<ulong> QuestsReplacedToday { get; set; } = new();

    // Lifetime totals of the in-match counters the game reports (MatchStats.cs), e.g. MinionKills.
    public Dictionary<string, double> LifetimeStats { get; set; } = new();

    // Daily login rewards (DailyLogin.cs): the month, days logged in this month, last login day.
    public string LoginMonth { get; set; } = "";
    public uint LoginDays { get; set; }
    public string LastLoginDay { get; set; } = "";
    public uint LoginDaysTotal { get; set; }     // all days logged in (achievement 1075)

    // Achievements (Achievements.cs): completed ones, per-match bests / hero totals, chests opened.
    public HashSet<ulong> AchievementsDone { get; set; } = new();
    public Dictionary<ulong, double> AchievementProgress { get; set; } = new();
    public uint ChestsOpened { get; set; }

    // Weekly challenges (Challenges.cs): best score per challenge map, and the week the
    // current challenge was last looked at.
    public Dictionary<ulong, ChallengeRecord> ChallengeBest { get; set; } = new();
    // Best score per Survival / Endless map (the map leaderboards).
    public Dictionary<ulong, ChallengeRecord> MapBest { get; set; } = new();
    // Bests per map and party size ("map:players"); the two above are the older solo-only ones.
    public Dictionary<string, ChallengeRecord> ChallengeBests { get; set; } = new();
    public Dictionary<string, ChallengeRecord> MapBests { get; set; } = new();
    public string ChallengeViewedWeek { get; set; } = "";
    public sealed class ChallengeRecord
    {
        public uint Score { get; set; }
        public uint Stars { get; set; }
        public ulong Hero { get; set; }
        public string When { get; set; } = "";
        public uint Waves { get; set; }
    }

    public sealed class ActiveQuest
    {
        public ulong Id { get; set; }
        public ulong Slot { get; set; }
        public uint Progress { get; set; }
        public bool Completed { get; set; }
    }

    public sealed class OwnedItem
    {
        public ulong Count { get; set; }     // trap cards / part copies
        public uint Strength { get; set; }   // traps: 0 = tier 1 ... 6 = tier 7
        public bool New { get; set; }        // shown as new in the Dashboard until looked at
    }

    public enum ChestKind { HeroWin, Stars, Store, Quest, Login, Achievement, Chaos }

    // Chaos Trials: the keys this account holds (active ones), and its best runs per difficulty.
    public List<Chaos.Key> ChaosKeys { get; set; } = new();
    public ulong LastChaosKeyId { get; set; }
    public HashSet<uint> ChaosStarterGiven { get; set; } = new();   // difficulties a starter key was given for
    public Dictionary<uint, Chaos.Best> ChaosBest { get; set; } = new();
    public uint ChaosTrialsWon { get; set; }
    public double SabotageMmr { get; set; } = -1;   // -1 = not ranked yet (no Sabotage match played)
    public uint SabotageGames { get; set; }
    public uint SabotageWins { get; set; }
    public bool ReplayPrologue { get; set; }   // after /reset all: SkipPrologue leaves this account's Prologue alone until it's played
    public Dictionary<string, uint> SabotageCardUses { get; set; } = new();   // card (archetype, lower case) -> times played
    public sealed class PendingChest
    {
        public ulong Id { get; set; }
        public ChestKind Kind { get; set; }
        public uint Bucket { get; set; }
        public ulong Hero { get; set; }
        public ulong Map { get; set; }
        public uint Stars { get; set; }
        public ulong ChestGuid { get; set; }     // store chests: which chest (EventChests.xml)
        public ulong OfferId { get; set; }
        public ulong QuestId { get; set; }       // quest rewards: which quest and slot
        public ulong QuestSlot { get; set; }
        public uint LoginDay { get; set; }       // daily login rewards: which day
        public ulong AchievementId { get; set; } // achievement rewards: which achievement
        public ulong KeyId { get; set; }         // Chaos chests: which key, tier in Stars
        public DateTime Created { get; set; }
    }

    // Best result per hero per map (Dashboard: map stars, hero victories, best time).
    public List<MapResult> MapResults { get; set; } = new();
    public Dictionary<ulong, HeroTotals> Heroes { get; set; } = new();

    public sealed class MapResult
    {
        public ulong Hero { get; set; }
        public ulong Map { get; set; }
        public uint Stars { get; set; }
        public bool Won { get; set; }
        public uint BestSeconds { get; set; }
        public uint BestWaves { get; set; }       // Endless: most waves defeated
        public DateTime PlayedOn { get; set; }
    }

    public sealed class HeroTotals
    {
        public ulong Games { get; set; }
        public ulong Wins { get; set; }
    }

    public sealed class TutorialEntry
    {
        public string Scene { get; set; } = "";
        public ulong Tab { get; set; }
        public bool InProgress { get; set; }
        public bool IsComplete { get; set; }
        public ulong NextSection { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // One save per account. The connection (or match result) being handled picks its account's
    // slot with Activate; everything else just uses Current. Without an active slot (start-up,
    // single player) the first loaded save is used.
    private sealed class Slot { public PlayerState State = new(); public string Path; public readonly object Gate = new(); }
    private static readonly Slot DefaultSlot = new();
    private static readonly System.Threading.AsyncLocal<Slot> ActiveSlot = new();
    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.OrdinalIgnoreCase);
    private static Slot S => ActiveSlot.Value ?? DefaultSlot;
    private static object Gate => S.Gate;
    private static string _path { get => S.Path; set => S.Path = value; }
    public static PlayerState Current { get => S.State; private set => S.State = value; }
    public static string ActivePath => S.Path;
    public static void Deactivate() => ActiveSlot.Value = null;

    // Makes the save at path the active one for this request; loads it the first time.
    // Returns true when it was loaded just now (so the caller can run first-load setup).
    public static bool Activate(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        lock (Slots)
        {
            if (Slots.TryGetValue(path, out Slot slot)) { ActiveSlot.Value = slot; return false; }
            if (string.Equals(DefaultSlot.Path, path, StringComparison.OrdinalIgnoreCase)) { Slots[path] = DefaultSlot; ActiveSlot.Value = DefaultSlot; return false; }
            slot = new Slot();
            Slots[path] = slot;
            ActiveSlot.Value = slot;
            Load(path);
            return true;
        }
    }

    public static void Load(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        if (File.Exists(path))
        {
            try { Current = JsonSerializer.Deserialize<PlayerState>(File.ReadAllText(path)) ?? new(); }
            catch (Exception e) { Log.Error($"Could not read {path}: {e.Message}. Starting fresh."); Current = new(); }
        }
        if (Current.ProgressVersion < CurrentProgressVersion)
        {
            Current.ProgressVersion = CurrentProgressVersion;
            Current.Level = 1; Current.XP = 0;
            Current.Missions = new(); Current.Tutorials = new(); Current.CompletedOfflineTutorialMaps = new();
            Current.Games = 0; Current.Wins = 0;
            Current.MapResults = new(); Current.Heroes = new();
            Current.Owned = new(); Current.PendingChests = new(); Current.StarChestsEarned = new();
            var start = ServerConfig.Current.Progression;
            Current.Skulls = start.StartSkulls; Current.Gold = start.StartGold; Current.Gibs = start.StartGibs;
            Current.StarterPending = true;
            Current.ConsumablesVersion = 0;   // a reset account gets the starter consumables again
            Save();
            Log.Info("Progression reset: level 1, no missions or tutorials completed");
        }
        Log.Info($"Player state loaded from {path} ({Current.TrapParts.Count} traps with parts, level {Current.Level}, " +
                 $"{Current.Missions.Count(m => m.Value == eMissionStatus.Completed)} missions completed, {Current.Games} games / {Current.Wins} wins)");
    }

    // /reset all and /reset keepprologue: the current account starts over, as a new account. The
    // Prologue (missions, tutorials) is kept if asked. Friends, guild and name live elsewhere and stay.
    // The old save is copied next to it first (player.json.before-reset-<time>).
    public static string ResetAll(bool keepPrologue)
    {
        lock (Gate)
        {
            string backup = _path + ".before-reset-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            try { if (File.Exists(_path)) File.Copy(_path, backup, overwrite: true); } catch (Exception e) { Log.Warn($"Reset: could not back up {_path}: {e.Message}"); backup = ""; }
            PlayerState old = Current;
            var start = ServerConfig.Current.Progression;
            var fresh = new PlayerState
            {
                ProgressVersion = CurrentProgressVersion,
                Skulls = start.StartSkulls, Gold = start.StartGold, Gibs = start.StartGibs,
                StarterPending = true, ConsumablesVersion = 0,
            };
            if (keepPrologue)
            {
                fresh.Missions = new(old.Missions.Where(kv => kv.Key.StartsWith("1:")));
                fresh.Tutorials = old.Tutorials;
                fresh.CompletedOfflineTutorialMaps = old.CompletedOfflineTutorialMaps;
            }
            else fresh.ReplayPrologue = true;
            Current = fresh;
            Save();
            return backup;
        }
    }

    // ------------------------------------------------------------ progression helpers

    public static void Mutate(Action<PlayerState> change)
    {
        lock (Gate) { change(Current); Save(); }
    }

    public static eMissionStatus MissionStatus(ulong campaign, ulong mission)
    {
        lock (Gate) return Current.Missions.TryGetValue($"{campaign}:{mission}", out var st) ? st : eMissionStatus.None;
    }

    public static void SetMission(ulong campaign, ulong mission, eMissionStatus status)
    {
        Mutate(p =>
        {
            string k = $"{campaign}:{mission}";
            if (p.Missions.TryGetValue(k, out var old) && old == eMissionStatus.Completed) return; // never downgrade
            p.Missions[k] = status;
        });
        Log.Info($"Campaign {campaign} mission {mission}: {status}");
    }

    public static void SetTutorial(eSceneID scene, ulong tab, bool inProgress, bool complete, ulong next)
    {
        Mutate(p =>
        {
            var e = p.Tutorials.FirstOrDefault(t => t.Scene == scene.ToString() && t.Tab == tab);
            if (e == null) p.Tutorials.Add(e = new TutorialEntry { Scene = scene.ToString(), Tab = tab });
            if (e.IsComplete && !complete) return;   // never un-complete
            e.InProgress = inProgress; e.IsComplete = complete; e.NextSection = next;
        });
        Log.Info($"Tutorial {scene}/{tab}: {(complete ? "complete" : inProgress ? $"in progress (section {next})" : "not started")}");
    }

    public static List<PacketTutorialProgress> TutorialPackets()
    {
        lock (Gate)
            return Current.Tutorials
                .Where(t => Enum.TryParse<eSceneID>(t.Scene, out _))
                .Select(t => new PacketTutorialProgress
                {
                    SceneID = Enum.Parse<eSceneID>(t.Scene),
                    TabID = t.Tab, InProgress = t.InProgress, IsComplete = t.IsComplete, NextSection = t.NextSection,
                }).ToList();
    }

    public static void RecordMatch(ulong hero, ulong map, bool won, uint stars, uint seconds, uint? endlessWaves = null)
    {
        Mutate(p =>
        {
            if (!p.Heroes.TryGetValue(hero, out var h)) p.Heroes[hero] = h = new HeroTotals();
            h.Games++;
            if (won) h.Wins++;
            var r = p.MapResults.FirstOrDefault(x => x.Hero == hero && x.Map == map);
            if (r == null) p.MapResults.Add(r = new MapResult { Hero = hero, Map = map });
            r.PlayedOn = DateTime.UtcNow;
            if (endlessWaves is uint w)
            {
                // Endless has no win: stars come from waves defeated.
                r.BestWaves = Math.Max(r.BestWaves, w);
                r.Stars = Math.Max(r.Stars, stars);
            }
            if (won)
            {
                r.Stars = Math.Max(r.Stars, stars);
                r.BestSeconds = r.Won && r.BestSeconds > 0 ? Math.Min(r.BestSeconds, seconds) : seconds;
                r.Won = true;
            }
        });
    }

    public static PushHeroStats HeroStatsPush()
    {
        lock (Gate)
            return new PushHeroStats
            {
                HeroStats = Current.Heroes.Keys.Union(Current.MapResults.Select(r => r.Hero)).Distinct().Select(hero => new PlayerHeroStats
                {
                    HeroCardGUID = hero,   // the Dashboard matches this against the hero's item GUID
                    Games = Current.Heroes.TryGetValue(hero, out var h) ? h.Games : 0,
                    Win = h?.Wins ?? 0,
                    MapStats = Current.MapResults.Where(r => r.Hero == hero).Select(r => new PlayerHeroMapStat
                    {
                        MapGUID = r.Map, HighestStarsEarned = r.Stars, IsWinner = r.Won,
                        PlayedOn = r.PlayedOn, GameTimeSeconds = r.BestSeconds,
                    }).ToList(),
                }).ToList(),
            };
    }

    private static void Save()
    {
        SaveFile.Write(_path, JsonSerializer.Serialize(Current, Json));
    }

    public static List<ulong> SlotsFor(ulong trapGear)
    {
        lock (Gate)
            return Current.TrapParts.TryGetValue(trapGear, out ulong[] s) ? s.ToList() : new ulong[SlotCount].ToList();
    }

    // ---------------------------------------------------------------- handlers

    public static IEnumerable<BotNetMessage> UpdateNameplate(RequestUpdateNameplate r)
    {
        // Only items you own (the Dashboard offers only those; anything else keeps what you had).
        lock (Gate)
        {
            if (ProfileVanity.MayUse(r.SelectedAvatar)) Current.Avatar = r.SelectedAvatar;
            if (ProfileVanity.MayUse(r.SelectedBackground)) Current.Background = r.SelectedBackground;
            if (ProfileVanity.MayUse(r.SelectedBadge)) Current.Badge = r.SelectedBadge;
            if (ProfileVanity.MayUse(r.SelectedTitle)) Current.Title = r.SelectedTitle;
            Save();
        }
        foreach (ulong g in new[] { r.SelectedAvatar, r.SelectedBackground, r.SelectedBadge, r.SelectedTitle })
            if (!ProfileVanity.MayUse(g)) Log.Warn($"Nameplate: {Accounts.CurrentName} doesn't own {g}; not changed");
        Log.Info($"Nameplate saved (avatar {r.SelectedAvatar}, badge {r.SelectedBadge}, background {r.SelectedBackground}, title {r.SelectedTitle})");
        yield return Reply.To(r, new ResponseUpdateNameplate { Status = eNameplateOperationStatus.Success });
    }

    public static IEnumerable<BotNetMessage> InsertPart(Session s, RequestInsertPartIntoSlot r)
    {
        bool ok = SetPart(r.TrapProtoGUID, r.SlotNumber, r.PartProtoGUID);
        yield return Reply.To(r, new ResponseInsertPartIntoSlot { WasPartInserted = ok });
        if (ok) yield return InventoryPush(s, r.TrapProtoGUID);
    }

    public static IEnumerable<BotNetMessage> RemovePart(Session s, RequestRemovePartFromSlot r)
    {
        bool ok = SetPart(r.TrapProtoGUID, r.SlotNumber, 0);
        yield return Reply.To(r, new ResponseRemovePartFromSlot { WasPartRemoved = ok });
        if (ok) yield return InventoryPush(s, r.TrapProtoGUID);
    }

    private static bool SetPart(ulong trap, uint slot, ulong part)
    {
        if (slot < 1 || slot >= SlotCount) { Log.Warn($"Part slot {slot} out of range for trap {trap}"); return false; }
        lock (Gate)
        {
            if (!Current.TrapParts.TryGetValue(trap, out ulong[] slots)) Current.TrapParts[trap] = slots = new ulong[SlotCount];
            slots[slot] = part;
            if (slots.All(x => x == 0)) Current.TrapParts.Remove(trap);
            Save();
        }
        Log.Info(part == 0 ? $"Trap {trap}: slot {slot} emptied" : $"Trap {trap}: part {part} put in slot {slot}");
        return true;
    }

    // Sends just the changed trap so the Dashboard redraws it with its new parts.
    private static BotNetMessage InventoryPush(Session s, ulong trap) =>
        Reply.Push(s, new PushPlayerInventoryUpdate
        {
            Items = GameData.CurrentInventory().Where(i => i.InventoryProtoGUID == trap).ToList(),   // with its tier, not just its parts
        });
}
