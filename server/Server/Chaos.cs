// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Chaos Trials (the game calls them keystones). A Chaos Key is a pre-rolled run: a difficulty
// (Apprentice .. Rift Lord), a map, a tier (1-12), lives and a set of modifiers ("conditions").
//   * Winning a tier moves the key up: a new map, more modifiers, Chaos chests, score added.
//   * Losing (or leaving) costs a life; with no lives left, or tier 12 won, the key is used up.
// The rules come from the game's own data (DataMap.xml): per difficulty and tier the modifier
// budget and the maximum number of modifiers; per modifier its cost (negative = helps you), its
// weight, the tiers it needs and which difficulties and other modifiers exclude it. How a key
// rolls follows DK's OMDUWorld research (GPLv3): pick by weight, keep within both limits.
//
// In the match the game hook (launcher/omdu_hook.c) puts the modifiers in from omdu_chaos.txt,
// which GameLaunch writes for Chaos matches; the tier and lives go in DefaultGame.ini.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static partial class Chaos
{
    // ---------------------------------------------------------------- saved per account

    public sealed class Key
    {
        public ulong Id { get; set; }
        public ulong Proto { get; set; }            // RDBKeystoneTemplate GUID
        public uint Bucket { get; set; }            // 1 Apprentice .. 4 Rift Lord
        public ulong Map { get; set; }
        public int Level { get; set; } = 1;         // the tier (1-12)
        public int LivesStarting { get; set; }
        public int LivesRemaining { get; set; }
        public ulong Score { get; set; }
        public uint Rerolls { get; set; }
        public List<ulong> Mods { get; set; } = new();
        public List<ulong> PlayedMaps { get; set; } = new();
        public bool IsNew { get; set; } = true;
        public DateTime Updated { get; set; } = DateTime.UtcNow;
    }

    public sealed class Best
    {
        public ulong KeyId { get; set; }
        public ulong Score { get; set; }
        public int Level { get; set; }
    }

    // ---------------------------------------------------------------- the game's data

    public sealed record LevelRule(int MaxMods, int Budget, int MinionLevel);
    public sealed class Template
    {
        public ulong Guid, CardGuid; public uint Bucket; public int SuggestedLevel, MinGrantLevel;
        public Dictionary<int, LevelRule> Levels = new();
        public LevelRule At(int level) => Levels.TryGetValue(level, out var r) ? r : Levels[Levels.Keys.Max()];
    }
    public sealed class Modifier
    {
        public ulong Guid; public string Path = ""; public int Cost, Weight, MinTier;
        public HashSet<uint> ExcludedBuckets = new(); public HashSet<ulong> Excluded = new();
    }

    public const int MaxTier = 12;
    public static readonly Dictionary<uint, Template> Templates = new();   // by difficulty
    public static readonly Dictionary<ulong, Modifier> Modifiers = new();
    private static readonly Random Rng = new();

    public static void Load()
    {
        string path = Path.Combine(ServerConfig.Current.DashboardDataPath, "Resources", "DataMap.xml");
        if (!File.Exists(path)) { Log.Warn("Chaos Trials: DataMap.xml not found, no keys"); return; }
        XElement root = XDocument.Load(path).Root;
        static int I(XElement e, string n) => int.TryParse(e.Element(n)?.Value, out int v) ? v : 0;
        static ulong U(XElement e, string n) => ulong.TryParse(e.Element(n)?.Value, out ulong v) ? v : 0;
        foreach (XElement t in root.Descendants("RDBKeystoneTemplate"))
        {
            var tpl = new Template { Guid = U(t, "GUID"), CardGuid = U(t, "CardGUID"), Bucket = (uint)I(t, "BucketID"), SuggestedLevel = I(t, "OnslaughtSuggestedLevel"), MinGrantLevel = I(t, "MinGrantLevel") };
            foreach (XElement l in t.Descendants("KeystoneLevelDefinition"))
                tpl.Levels[I(l, "Level")] = new LevelRule(I(l, "MaxNumberOfModifiers"), I(l, "ModifierBudget"), I(l, "MinionScalingLevel"));
            if (tpl.Bucket > 0 && tpl.Levels.Count > 0) Templates[tpl.Bucket] = tpl;
        }
        foreach (XElement m in root.Descendants("RDBKeystoneModifierTemplate"))
        {
            string name = m.Element("Name")?.Value ?? "";
            var mod = new Modifier
            {
                Guid = U(m, "GUID"), Cost = I(m, "Cost"), Weight = I(m, "Weight"), MinTier = I(m, "MinimumAllowedTier"),
                // The name is the localisation key of the modifier archetype: <path>.DisplayName.
                Path = name.EndsWith(".DisplayName") ? name[..^".DisplayName".Length] : name,
            };
            foreach (XElement b in m.Element("ExcludedBucketIds")?.Elements() ?? Enumerable.Empty<XElement>())
                if (uint.TryParse(b.Value, out uint v)) mod.ExcludedBuckets.Add(v);
            foreach (XElement g in m.Element("ExcludedModifiers")?.Elements() ?? Enumerable.Empty<XElement>())
                if (ulong.TryParse(g.Value, out ulong v)) mod.Excluded.Add(v);
            if (mod.Guid != 0) Modifiers[mod.Guid] = mod;
        }
        Log.Info($"Chaos Trials: {Templates.Count} key types, {Modifiers.Count} modifiers");
    }

    // ---------------------------------------------------------------- rolling

    // Survival maps of a difficulty (each battleground variant belongs to one).
    public static List<ulong> MapPool(uint bucket) =>
        GameData.Maps.Where(m => m.GameType == eMapGameType.MapGameType_Survival && GameData.BucketOf(m.MapID) == bucket)
            .Select(m => (ulong)m.MapID).ToList();

    // A map this key has not played yet; once all have been played, any of them (wiki).
    private static ulong PickMap(uint bucket, List<ulong> played)
    {
        var pool = MapPool(bucket);
        var fresh = pool.Where(m => !played.Contains(m)).ToList();
        if (fresh.Count == 0) fresh = pool;
        return fresh.Count == 0 ? 0 : fresh[Rng.Next(fresh.Count)];
    }

    // Adds modifiers to `have` until the tier's budget or modifier count is reached. Picks by weight
    // (weighted sampling without replacement), honouring the tier and difficulty limits and the
    // modifiers that exclude each other. Returns only the new ones.
    private static List<ulong> Roll(uint bucket, int level, List<ulong> have)
    {
        LevelRule rule = Templates[bucket].At(level);
        int total = have.Sum(g => Modifiers.TryGetValue(g, out var m) ? m.Cost : 0);
        var blocked = new HashSet<ulong>(have);
        foreach (ulong g in have) if (Modifiers.TryGetValue(g, out var m)) blocked.UnionWith(m.Excluded);
        var order = Modifiers.Values
            .Where(m => m.Weight > 0 && m.Path.Length > 0 && !m.ExcludedBuckets.Contains(bucket) && level >= m.MinTier)
            .Select(m => (Key: Math.Pow(Rng.NextDouble(), 1.0 / m.Weight), Mod: m))
            .OrderByDescending(x => x.Key).Select(x => x.Mod);
        var added = new List<ulong>();
        foreach (Modifier m in order)
        {
            if (have.Count + added.Count >= rule.MaxMods || total >= rule.Budget) break;
            if (blocked.Contains(m.Guid) || total + m.Cost > rule.Budget) continue;
            added.Add(m.Guid);
            total += m.Cost;
            blocked.Add(m.Guid);
            blocked.UnionWith(m.Excluded);
        }
        return added;
    }

    // A new key (Grant). Needs PlayerState.Mutate around it.
    public static Key NewKey(PlayerState p, uint bucket, bool bought = false)
    {
        if (!Templates.TryGetValue(bucket, out Template tpl)) return null;
        var cfg = ServerConfig.Current.Chaos;
        var key = new Key
        {
            Id = (Accounts.CurrentSuid << 32) | ++p.LastChaosKeyId,
            Proto = tpl.Guid, Bucket = bucket, Level = 1,
            LivesStarting = (int)cfg.Lives, LivesRemaining = (int)cfg.Lives, Rerolls = bought ? cfg.Rerolls : 0,
        };
        key.Map = PickMap(bucket, key.PlayedMaps);
        key.Mods = Roll(bucket, 1, new List<ulong>());
        p.ChaosKeys.Add(key);
        Log.Info($"Chaos Key granted: {BucketName(bucket)}, map {key.Map}, {key.Mods.Count} modifiers ({string.Join(", ", key.Mods.Select(Name))})");
        return key;
    }

    public static string BucketName(uint b) => b switch { 1 => "Apprentice", 2 => "War Mage", 3 => "Master", 4 => "Rift Lord", _ => $"tier {b}" };
    private static string Name(ulong mod) => Modifiers.TryGetValue(mod, out var m) ? m.Path.Split('.').Last() : mod.ToString();

    // Difficulties the account has reached (the levels the tiers unlock at).
    public static IEnumerable<uint> Unlocked() => Enumerable.Range(1, (int)Math.Max(1, Progression.HighestTier())).Select(i => (uint)i);

    // ---------------------------------------------------------------- Dashboard

    public static KeystoneDetailPacket Packet(Key k) => new()
    {
        ID = k.Id, ProtoGUID = k.Proto, MapGUID = k.Map, IsNew = k.IsNew, Level = k.Level,
        LivesStarting = k.LivesStarting, LivesRemaining = k.LivesRemaining, RunningScore = k.Score,
        RerollsRemaining = k.Rerolls, ModifierGUIDs = k.Mods.ToList(), UpdatedOn = k.Updated,
    };

    public static PushPlayerKeystone KeysPush() => new()
    {
        Keystones = PlayerState.Current.ChaosKeys.Select(Packet).ToList(),
    };

    public static Key Find(ulong id) => PlayerState.Current.ChaosKeys.FirstOrDefault(k => k.Id == id);

    // At login: starter keys (one per difficulty reached, once), then the key list.
    public static IEnumerable<BotNetMessage> LoginPackets(Session s)
    {
        if (Templates.Count == 0) yield break;
        if (ServerConfig.Current.Chaos.StarterKeys)
            PlayerState.Mutate(p =>
            {
                foreach (uint b in Unlocked())
                    if (p.ChaosStarterGiven.Add(b)) NewKey(p, b);
            });
        yield return Reply.Push(s, KeysPush());
        // Shown as new once.
        if (PlayerState.Current.ChaosKeys.Any(k => k.IsNew))
            PlayerState.Mutate(p => { foreach (var k in p.ChaosKeys) k.IsNew = false; });
    }

    // ---------------------------------------------------------------- matches

    // A Chaos match in progress, per player (by join key). Everyone in one attempt at a key shares
    // its Attempt; Before is the key as it was when the match started.
    public sealed class Run
    {
        public ulong OwnerSuid, KeyId; public uint Bucket; public int Level; public bool IsOwner;
        public string Attempt = ""; public KeystoneDetailPacket Before;
    }
    public static readonly ConcurrentDictionary<int, Run> Runs = new();

    // What an attempt did to the key, once the first result for it is in (by Run.Attempt). The
    // rest of the party gets the same change on their results screen and the key isn't changed twice.
    private sealed class KeyChange { public string Event = ""; public KeystoneDetailPacket Before; public BaseAwardEntry Entry; }
    private static readonly ConcurrentDictionary<string, KeyChange> Changes = new();
    private static readonly object ChangeGate = new();

    // The game's settings and the modifier list for the hook. Empty when not a Chaos match.
    public static (Dictionary<string, string> Ini, List<string> Paths) MatchSettings(Key k) =>
        k == null ? (new Dictionary<string, string>(), new List<string>()) :
        (new Dictionary<string, string>
        {
            ["DefaultOfflineKeystoneTier"] = $"{k.Level}.000000",
            ["DefaultOfflineKeystoneBucketNameLocKey"] = $"Bucket_{k.Bucket}_Name",
            ["DefaultOfflineKeystoneAttemptsRemaining"] = k.LivesRemaining.ToString(),
            ["DefaultOfflineKeystoneAttemptsAllowed"] = k.LivesStarting.ToString(),
        },
        k.Mods.Where(Modifiers.ContainsKey).Select(g => Modifiers[g].Path).ToList());

    // What happened to the key, for the results screen.
    public sealed class Outcome
    {
        public string Event = "";              // upgrade, deplete, deactivate
        public KeystoneDetailPacket Before;
        public BaseAwardEntry Entry;
        public List<PlayerState.PendingChest> Chests = new();
        public uint Bucket; public int Level;
    }

    // Settles a finished Chaos match for the current account: the chests for a won tier go to
    // everyone in the party. The key (the owner's) changes once per attempt, by the first result
    // that comes in: from any player when the match ended, but a player other than the owner who
    // left early (`left`) leaves the key alone. Everyone's results show that same change.
    public static Outcome Settle(Run run, bool won, ulong score, bool left = false)
    {
        var o = new Outcome { Bucket = run.Bucket, Level = run.Level };
        PlayerState.Mutate(p =>
        {
            if (won)
            {
                p.ChaosTrialsWon++;
                var cfg = ServerConfig.Current.Chaos;
                int copies = run.Level >= 12 ? 20 : run.Level >= 10 ? 5 : run.Level >= 5 ? 3 : run.Level >= 3 ? 2 : 1;   // DK's OMDUWorld
                for (int i = 0; i < copies; i++)
                    o.Chests.Add(new PlayerState.PendingChest
                    {
                        Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Chaos, Bucket = run.Bucket, Stars = (uint)run.Level,
                        KeyId = run.KeyId, ChestGuid = 4000 + run.Bucket * 100 + (ulong)run.Level, Created = DateTime.UtcNow,
                    });
                p.PendingChests.AddRange(o.Chests);
            }
        });
        KeyChange c;
        lock (ChangeGate)
        {
            if (!Changes.TryGetValue(run.Attempt, out c))
            {
                if (left && !run.IsOwner) { o.Before = run.Before; return o; }
                Accounts.Account owner = Accounts.BySuid(run.OwnerSuid);
                c = owner == null ? new KeyChange() : Accounts.With(owner, () => ChangeKey(run, won, score));
                c.Before ??= run.Before;
                if (run.Attempt != "") Changes[run.Attempt] = c;
                if (Changes.Count > 200) foreach (string a in Changes.Keys.Take(100).ToList()) Changes.TryRemove(a, out _);
            }
            else if (!run.IsOwner || !left) Log.Info($"Chaos Key: the party's result for this attempt is already in ({(c.Event == "" ? "no change" : c.Event)})");
        }
        o.Event = c.Event; o.Before = c.Before; o.Entry = c.Entry;
        return o;
    }

    // The key change itself, run as the key's owner.
    private static KeyChange ChangeKey(Run run, bool won, ulong score)
    {
        var o = new KeyChange();
        PlayerState.Mutate(p =>
        {
            Key k = p.ChaosKeys.FirstOrDefault(x => x.Id == run.KeyId);
            if (k == null) return;
            o.Before = Packet(k);
            k.Updated = DateTime.UtcNow;
            if (won)
            {
                k.Score += score;
                if (!k.PlayedMaps.Contains(k.Map)) k.PlayedMaps.Add(k.Map);
                RecordBest(p, k);
                if (k.Level >= MaxTier)
                {
                    p.ChaosKeys.Remove(k);
                    o.Event = "deactivate";
                    o.Entry = new KeystoneDeactivateEntry { HardAwardType = HardAwardTypes.KeystoneDeactivate, Quantity = 1, KeystoneDetailID = k.Id, RunningScore = k.Score, LivesStarting = k.LivesStarting, LivesRemaining = k.LivesRemaining };
                    Log.Info($"Chaos Key {BucketName(k.Bucket)} completed all {MaxTier} tiers, score {k.Score:N0}");
                    return;
                }
                k.Level++;
                k.Map = PickMap(k.Bucket, k.PlayedMaps);
                List<ulong> added = Roll(k.Bucket, k.Level, k.Mods);
                k.Mods.AddRange(added);
                o.Event = "upgrade";
                o.Entry = new KeystoneUpgradeEntry
                {
                    HardAwardType = HardAwardTypes.KeystoneUpgrade, Quantity = 1, KeystoneDetailID = k.Id, Level = k.Level, MapGUID = k.Map,
                    LivesStarting = k.LivesStarting, LivesRemaining = k.LivesRemaining, Score = k.Score, NewModifierGUIDs = added,
                };
                Log.Info($"Chaos Key {BucketName(k.Bucket)} up to tier {k.Level}: map {k.Map}, +{added.Count} modifiers ({string.Join(", ", added.Select(Name))}), score {k.Score:N0}");
            }
            else
            {
                k.LivesRemaining--;
                if (k.LivesRemaining <= 0)
                {
                    p.ChaosKeys.Remove(k);
                    RecordBest(p, k);
                    o.Event = "deactivate";
                    o.Entry = new KeystoneDeactivateEntry { HardAwardType = HardAwardTypes.KeystoneDeactivate, Quantity = 1, KeystoneDetailID = k.Id, RunningScore = k.Score, LivesStarting = k.LivesStarting, LivesRemaining = 0 };
                    Log.Info($"Chaos Key {BucketName(k.Bucket)} out of lives at tier {k.Level}, score {k.Score:N0}");
                }
                else
                {
                    o.Event = "deplete";
                    o.Entry = new KeystoneDepleteEntry { HardAwardType = HardAwardTypes.KeystoneDeplete, Quantity = 1, KeystoneDetailID = k.Id, LivesRemaining = k.LivesRemaining };
                    Log.Info($"Chaos Key {BucketName(k.Bucket)} lost a life at tier {k.Level}: {k.LivesRemaining} left");
                }
            }
        });
        return o;
    }

    private static void RecordBest(PlayerState p, Key k)
    {
        if (!p.ChaosBest.TryGetValue(k.Bucket, out Best b) || k.Score > b.Score)
            p.ChaosBest[k.Bucket] = new Best { KeyId = k.Id, Score = k.Score, Level = k.Level };
    }

    // ---------------------------------------------------------------- chests

    public static (int Draws, uint Skulls) ChestSize(PlayerState.PendingChest c)
    {
        var cfg = ServerConfig.Current.Chaos;
        int i = (int)Math.Clamp(c.Bucket, 1, 4) - 1;
        return ((int)cfg.ChestDraws[Math.Min(i, cfg.ChestDraws.Length - 1)], cfg.ChestSkullsPerTier[Math.Min(i, cfg.ChestSkullsPerTier.Length - 1)] * c.Stars);
    }

    public static NetworkPlayerMessage ToMessage(PlayerState.PendingChest c, List<BaseAwardEntry> chest) => new NetworkKeystoneWinAwardMessage
    {
        PlayerMessageID = c.Id, KeystoneID = c.KeyId, BucketID = c.Bucket, Level = (int)c.Stars,
        Items = new List<BaseAwardItem> { new EventChestAward { EventChestGUID = c.ChestGuid, Awards = chest } },
    };

    // ---------------------------------------------------------------- leaderboard

    // Best run per account for a difficulty, highest score first.
    public static ResponseKeystoneLeaderboardInfo Leaderboard(RequestKeystoneLeaderboardInfo r)
    {
        uint bucket = (uint)r.BucketID;
        var rows = new List<KeystonePlayerInfoForNetwork>();
        foreach (Accounts.Account a in Accounts.All())
        {
            Best b = Accounts.With(a, () =>
            {
                PlayerState p = PlayerState.Current;
                // Keys still running count with their score so far.
                var live = p.ChaosKeys.Where(k => k.Bucket == bucket).OrderByDescending(k => k.Score).FirstOrDefault();
                p.ChaosBest.TryGetValue(bucket, out Best done);
                if (live != null && (done == null || live.Score > done.Score)) return new Best { KeyId = live.Id, Score = live.Score, Level = live.Level };
                return done;
            });
            if (b == null || b.Score == 0) continue;
            rows.Add(new KeystonePlayerInfoForNetwork
            {
                AccountSUID = a.Suid, BucketID = bucket, Username = a.Name, GuildTag = Guilds.TagOf(a.Suid), GuildName = Guilds.NameOf(a.Suid),
                Level = (uint)b.Level, RunningScore = b.Score,
            });
        }
        rows = rows.OrderByDescending(x => x.RunningScore).ToList();
        for (int i = 0; i < rows.Count; i++) rows[i].Rank = (uint)i + 1;
        return new ResponseKeystoneLeaderboardInfo
        {
            Status = rows.Count > 0 ? eLeaderboardOperationResult.Success : eLeaderboardOperationResult.NoPlayerEntryFoundForFilter,
            PlayerList = rows,
        };
    }
}
