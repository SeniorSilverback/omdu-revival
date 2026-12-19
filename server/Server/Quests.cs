// Daily quests: three quests (Easy, Medium and Hard from QuestDefinitions.xml), as the Dashboard
// says: "Players are assigned 3 quests". Each can be dismissed once a day; finished quests are
// replaced by a new one of the same difficulty the next day. As in the original, one quest (the
// Hard one) always rewards a chest of your highest unlocked tier; the others give skulls. Quest names and
// descriptions come from the Dashboard's own text (Quests.Quest_<id>_Name/_Desc), so a quest's
// GUID is its id there. Only quests the server can actually check are handed out: the game does
// not tell us kills, damage, combos or ability use (that needs the game's own stats report).
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Quests
{
    public const ulong SlotDaily = 1, SlotEasy = 2, SlotMedium = 3, SlotHard = 4;

    public enum Kind
    {
        Play, Win, PlaceTraps, CoinInMatch, CoinTotal,
        UpgradeTraps, SocketParts, TrapToTier3, CreateDeck, ThreeStar, FiveStar, HeroVictories,
        // From the in-match counters the game reports at the end of a match (MatchStats):
        Kills, TrapKills, TrapDamage, TotalDamage, HeroDamageInMatch, ComboInMatch,
        ThirdAbility, FourthAbility, BattleLevelInMatch, SpendCoinInMatch,
        WinChallenges, EndlessWaves,
    }

    public sealed record Def(ulong Id, ulong Slot, Kind Kind, uint Target);

    // Quest id -> what it asks (matching its description in the Dashboard's text).
    public static readonly Def[] Catalog =
    {
        new(3,     SlotEasy,   Kind.Play,          1),       // Play any non-practice game
        new(10020, SlotEasy,   Kind.Win,           1),       // Win 1 match
        new(10017, SlotEasy,   Kind.PlaceTraps,    50),      // Place 50 traps
        new(10027, SlotEasy,   Kind.CoinInMatch,   25000),   // Earn 25,000 coin in 1 match
        new(10007, SlotEasy,   Kind.UpgradeTraps,  2),       // Upgrade traps 2x
        new(10008, SlotEasy,   Kind.SocketParts,   2),       // Socket 2 parts
        new(10010, SlotEasy,   Kind.CreateDeck,    1),       // Create a new loadout
        new(10012, SlotEasy,   Kind.ThreeStar,     1),       // 3-star any map
        new(10031, SlotMedium, Kind.Win,           2),       // Win 2 matches
        new(10037, SlotMedium, Kind.CoinInMatch,   30000),   // Earn 30,000 coin in 1 match
        new(10009, SlotMedium, Kind.TrapToTier3,   1),       // Upgrade 1 trap to tier 3
        new(10014, SlotMedium, Kind.FiveStar,      1),       // 5-star any map
        new(10402, SlotMedium, Kind.PlaceTraps,    60),      // Place 60 traps
        new(10041, SlotHard,   Kind.Win,           3),       // Win 3 matches
        new(10152, SlotHard,   Kind.Win,           4),       // Win 4 matches
        new(10046, SlotHard,   Kind.CoinInMatch,   35000),   // Earn 35,000 coin in 1 match
        new(10013, SlotHard,   Kind.HeroVictories, 3),       // Score 3 Hero Victories
        new(10257, SlotHard,   Kind.CoinTotal,     75000),   // Earn 75,000 coin

        // Match-stat quests. "Third/fourth ability" are the hero's first and second abilities, which
        // the game counts as Primary/SecondaryAbilityUseCount (its quest tasks have the same names).
        new(10015, SlotEasy,   Kind.HeroDamageInMatch, 40000),  // Deal 40,000 damage with a hero in 1 match
        new(10016, SlotEasy,   Kind.TotalDamage,   40000),   // Deal 40,000 damage to enemies
        new(10018, SlotEasy,   Kind.ComboInMatch,  3),       // Score a 3x combo
        new(10019, SlotEasy,   Kind.Kills,         250),     // Kill 250 enemies
        new(10021, SlotEasy,   Kind.ThirdAbility,  5),       // Use any heroes' third ability 5x
        new(10022, SlotEasy,   Kind.FourthAbility, 3),       // Use any heroes' fourth ability 3x
        new(10024, SlotEasy,   Kind.TrapKills,     100),     // Score 100 trap kills
        new(10025, SlotEasy,   Kind.TrapDamage,    10000),   // Deal 10,000 damage with traps
        new(10026, SlotEasy,   Kind.BattleLevelInMatch, 8),  // Achieve Battle Level 8 in a match
        new(10028, SlotEasy,   Kind.SpendCoinInMatch, 20000), // Spend 20,000 coin in 1 match
        new(10029, SlotMedium, Kind.ComboInMatch,  4),       // Score a 4x combo
        new(10030, SlotMedium, Kind.Kills,         350),     // Kill 350 enemies
        new(10032, SlotMedium, Kind.ThirdAbility,  10),      // Use any heroes' third ability 10x
        new(10033, SlotMedium, Kind.FourthAbility, 5),       // Use any heroes' fourth ability 5x
        new(10034, SlotMedium, Kind.TrapKills,     200),     // Score 200 trap kills
        new(10035, SlotMedium, Kind.TrapDamage,    20000),   // Deal 20,000 damage with traps
        new(10036, SlotMedium, Kind.BattleLevelInMatch, 10), // Achieve Battle Level 10 in a match
        new(10038, SlotMedium, Kind.SpendCoinInMatch, 30000), // Spend 30,000 coin in 1 match
        new(10039, SlotHard,   Kind.ComboInMatch,  5),       // Score a 5x combo
        new(10040, SlotHard,   Kind.Kills,         500),     // Kill 500 enemies
        new(10042, SlotHard,   Kind.ThirdAbility,  15),      // Use any heroes' third ability 15x
        new(10043, SlotHard,   Kind.FourthAbility, 10),      // Use any heroes' fourth ability 10x
        new(10044, SlotHard,   Kind.TrapKills,     300),     // Score 300 Trap Kills
        new(10045, SlotHard,   Kind.TrapDamage,    30000),   // Deal 30,000 damage with traps
        new(10047, SlotHard,   Kind.HeroDamageInMatch, 50000),  // Deal 50,000 damage with a hero in 1 match
        new(10005, SlotHard,   Kind.WinChallenges, 2),       // Win 2 Weekly Challenges
        new(10006, SlotMedium, Kind.EndlessWaves,  10),      // Play 10 Endless Waves
    };

    private static readonly Random Rng = new();
    private static Def DefOf(ulong id) => Catalog.FirstOrDefault(d => d.Id == id);

    public static uint RewardFor(ulong slot)
    {
        var r = ServerConfig.Current.Progression.QuestSkulls;
        int i = (int)slot - 1;
        return i >= 0 && i < r.Length ? r[i] : 0;
    }

    // The quest day starts at local midnight on the PC running the server.
    private static string Today => DateTime.Now.ToString("yyyy-MM-dd");

    // Starts a new quest day if needed: completed quests and the daily quest are replaced, unfinished
    // Easy/Medium/Hard quests keep their progress, and every slot can be replaced once again.
    public static void EnsureToday()
    {
        PlayerState.Mutate(p =>
        {
            bool newDay = p.QuestDay != Today;
            // The Dashboard shows three quests (Easy, Medium, Hard); the old Daily slot is retired.
            p.ActiveQuests.RemoveAll(q => q.Slot == SlotDaily);
            if (newDay)
            {
                p.QuestDay = Today;
                p.QuestsReplacedToday.Clear();
                p.ActiveQuests.RemoveAll(q => q.Completed);
            }
            foreach (ulong slot in new[] { SlotEasy, SlotMedium, SlotHard })
                if (!p.ActiveQuests.Any(q => q.Slot == slot))
                    p.ActiveQuests.Add(NewQuest(p, slot, exclude: 0));
            p.ActiveQuests.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            if (newDay) Log.Info("Quests for today: " + string.Join(", ", p.ActiveQuests.Select(q => $"{q.Id} ({SlotName(q.Slot)})")));
        });
    }

    private static PlayerState.ActiveQuest NewQuest(PlayerState p, ulong slot, ulong exclude)
    {
        var pool = Catalog.Where(d => d.Slot == slot && d.Id != exclude && !p.ActiveQuests.Any(q => q.Id == d.Id)).ToList();
        if (pool.Count == 0) pool = Catalog.Where(d => d.Slot == slot).ToList();
        Def d = pool[Rng.Next(pool.Count)];
        return new PlayerState.ActiveQuest { Id = d.Id, Slot = slot };
    }

    public static string SlotName(ulong slot) => slot switch { SlotDaily => "Daily", SlotEasy => "Easy", SlotMedium => "Medium", _ => "Hard" };

    // ------------------------------------------------------------ network

    public static PushActiveQuests ActivePush()
    {
        EnsureToday();
        var p = PlayerState.Current;
        return new PushActiveQuests
        {
            CanReplaceQuests = new[] { SlotEasy, SlotMedium, SlotHard }.Select(slot => new CanReplaceQuests
            {
                QuestDefinitionProtoGUID = slot, CanReplaceQuest = !p.QuestsReplacedToday.Contains(slot),
            }).ToList(),
            Quests = p.ActiveQuests.Select(ToNetwork).ToList(),
        };
    }

    public static QuestForNetwork ToNetwork(PlayerState.ActiveQuest q)
    {
        Def d = DefOf(q.Id);
        uint target = d?.Target ?? 1;
        QuestTaskForNetwork task = (d?.Kind ?? Kind.Play) switch
        {
            Kind.Play => new PlayGamesTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.Win => new WinNumberOfGamesTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.PlaceTraps => new TrapTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.CoinInMatch or Kind.CoinTotal => new EarnCoinTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.UpgradeTraps => new UpgradeTrapTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.SocketParts => new SlotPartInTrapTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.TrapToTier3 => new UpgradeTrapToTierTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.CreateDeck => new CreateDeckTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.ThreeStar or Kind.FiveStar => new GetStarsTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.Kills => new KillMinionsTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.TrapKills => new TrapKillsTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.TrapDamage => new TrapDamageTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.TotalDamage => new TotalDamageDealtTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.HeroDamageInMatch => new DamageDealtToMinionsTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.ComboInMatch => new ComboTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.ThirdAbility => new PrimaryAbilityTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.FourthAbility => new SecondaryAbilityTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.BattleLevelInMatch => new BattleLevelTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.SpendCoinInMatch => new SpendCoinTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.WinChallenges => new WinWeeklyChallengesTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            Kind.EndlessWaves => new SurviveEndlessWaveTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
            _ => new HeroFirstVictoryTaskForNetwork { Numerator = Math.Min(q.Progress, target), Denominator = target },
        };
        task.Cumulative = d?.Kind is not (Kind.CoinInMatch or Kind.ThreeStar or Kind.FiveStar or Kind.HeroDamageInMatch
                                          or Kind.ComboInMatch or Kind.BattleLevelInMatch or Kind.SpendCoinInMatch);
        task.Completed = q.Completed;
        return new QuestForNetwork
        {
            QuestGUID = q.Id, QuestDefinitionGUID = q.Slot, Icon = "",
            QuestTasksForNetwork = new List<QuestTaskForNetwork> { task },
            AwardItem = Award(q),
            Completed = q.Completed,
        };
    }

    public static bool RewardIsChest(ulong slot) => slot == SlotHard;

    // The reward shown on the quest card: skulls, or the tier chest for the Hard quest.
    public static QuestAward Award(PlayerState.ActiveQuest q)
    {
        var a = SkullAward(q);
        if (RewardIsChest(q.Slot))
        {
            uint tier = Progression.HighestTier();
            a.BucketID = tier;
            a.Awards = new List<BaseAwardEntry> { new ChestAward { EventChestGUID = tier, Quantity = 1, HardAwardType = HardAwardTypes.EventChest } };
        }
        return a;
    }

    public static BaseAwardItem ChestAward(ulong quest, ulong slot, uint tier, List<BaseAwardEntry> contents) => new QuestAwardChestItem
    {
        QuestGUID = quest, QuestDefinitionGUID = slot, BucketID = tier, EventChestGUID = tier,
        Awards = contents ?? new List<BaseAwardEntry> { new ChestAward { EventChestGUID = tier, Quantity = 1, HardAwardType = HardAwardTypes.EventChest } },
    };

    private static QuestAward SkullAward(PlayerState.ActiveQuest q) => new()
    {
        QuestGUID = q.Id, QuestDefinitionGUID = q.Slot, GameStateID = Guid.Empty, BucketID = 0,
        Awards = new List<BaseAwardEntry> { new SkullsCredit { Quantity = RewardFor(q.Slot), HardAwardType = HardAwardTypes.Skulls } },
    };

    // ------------------------------------------------------------ progress

    public sealed class Progress
    {
        public bool MatchPlayed, MatchWon, HeroVictory;
        public uint Stars, Coin, TrapsPlaced, Upgrades, PartsSocketed, TrapsToTier3, DecksCreated;
        public bool ChallengeWon;
        public uint EndlessWaves;
        public MatchStats Stats;   // the game's end-of-match counters (null when not reported)
    }

    // Adds progress to the active quests. Returns the quests this completed (their rewards wait in
    // the inbox).
    public static List<PlayerState.ActiveQuest> Add(Progress e)
    {
        EnsureToday();
        var done = new List<PlayerState.ActiveQuest>();
        PlayerState.Mutate(p =>
        {
            uint S(string k) => e.Stats?.U(k) ?? 0;
            foreach (var q in p.ActiveQuests.Where(q => !q.Completed))
            {
                Def d = DefOf(q.Id);
                if (d == null) continue;
                uint before = q.Progress;
                switch (d.Kind)
                {
                    case Kind.Play: if (e.MatchPlayed) q.Progress++; break;
                    case Kind.Win: if (e.MatchWon) q.Progress++; break;
                    case Kind.PlaceTraps: q.Progress += e.TrapsPlaced; break;
                    case Kind.CoinInMatch: q.Progress = Math.Max(q.Progress, e.Coin); break;
                    case Kind.CoinTotal: q.Progress += e.Coin; break;
                    case Kind.UpgradeTraps: q.Progress += e.Upgrades; break;
                    case Kind.SocketParts: q.Progress += e.PartsSocketed; break;
                    case Kind.TrapToTier3: q.Progress += e.TrapsToTier3; break;
                    case Kind.CreateDeck: q.Progress += e.DecksCreated; break;
                    case Kind.ThreeStar: if (e.Stars >= 3) q.Progress = 1; break;
                    case Kind.FiveStar: if (e.Stars >= 5) q.Progress = 1; break;
                    case Kind.HeroVictories: if (e.HeroVictory) q.Progress++; break;
                    case Kind.WinChallenges: if (e.ChallengeWon) q.Progress++; break;
                    case Kind.EndlessWaves: q.Progress += e.EndlessWaves; break;
                    case Kind.Kills: q.Progress += S("MinionKills"); break;
                    case Kind.TrapKills: q.Progress += S("TrapKills"); break;
                    case Kind.TrapDamage: q.Progress += S("TrapDamageDealt"); break;
                    case Kind.TotalDamage: q.Progress += S("MobDamageDealt") + S("PlayerDamageDealt") + S("TrapDamageDealt"); break;
                    case Kind.HeroDamageInMatch: q.Progress = Math.Max(q.Progress, S("MobDamageDealt") + S("PlayerDamageDealt")); break;
                    case Kind.ComboInMatch: q.Progress = Math.Max(q.Progress, S("BestCombo")); break;
                    case Kind.ThirdAbility: q.Progress += S("PrimaryAbilityUseCount"); break;
                    case Kind.FourthAbility: q.Progress += S("SecondaryAbilityUseCount"); break;
                    case Kind.BattleLevelInMatch: q.Progress = Math.Max(q.Progress, S("BattleLevel")); break;
                    case Kind.SpendCoinInMatch: q.Progress = Math.Max(q.Progress, S("TrapCoinSpent")); break;
                }
                if (q.Progress >= d.Target)
                {
                    q.Completed = true;
                    done.Add(q);
                    p.PendingChests.Add(new PlayerState.PendingChest
                    {
                        Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Quest,
                        QuestId = q.Id, QuestSlot = q.Slot, Created = DateTime.UtcNow,
                        Bucket = RewardIsChest(q.Slot) ? Progression.HighestTier() : 0,
                    });
                    Log.Info($"Quest complete: {q.Id} ({SlotName(q.Slot)}), " +
                             (RewardIsChest(q.Slot) ? $"{Progression.TierNames[Progression.HighestTier()]} chest" : $"{RewardFor(q.Slot)} skulls") + " waiting in the inbox");
                }
                else if (q.Progress != before)
                    Log.Info($"Quest {q.Id} ({SlotName(q.Slot)}): {q.Progress}/{d.Target}");
            }
        });
        return done;
    }

    // Pushes for the Dashboard after progress: the quest list, finished quests and their messages.
    public static IEnumerable<BotNetMessage> Pushes(Session s, List<PlayerState.ActiveQuest> done)
    {
        yield return Reply.Push(s, ActivePush());
        if (done.Count == 0) yield break;
        yield return Reply.Push(s, new PushCompletedQuests { Quests = done.Select(ToNetwork).ToList() });
        var ids = done.Select(q => q.Id).ToHashSet();
        var msgs = PlayerState.Current.PendingChests.Where(c => c.Kind == PlayerState.ChestKind.Quest && ids.Contains(c.QuestId)).ToList();
        if (msgs.Count > 0) yield return Reply.Push(s, Handlers.MessagesPush(msgs));
    }

    // Shortcut used by Dashboard actions (upgrades, parts, loadouts).
    public static IEnumerable<BotNetMessage> AddAndPush(Session s, Progress e)
    {
        var done = Add(e);
        return Pushes(s, done).ToList();
    }

    // Replacing a quest: a new random quest of the same difficulty, once per slot per day.
    public static IEnumerable<BotNetMessage> Replace(Session s, RequestReplaceQuest r)
    {
        EnsureToday();
        var statuses = new List<ReplaceQuestStatus>();
        PlayerState.Mutate(p =>
        {
            foreach (ulong id in r.QuestGUIDs ?? new List<ulong>())
            {
                var q = p.ActiveQuests.FirstOrDefault(x => x.Id == id);
                eQuestOperationStatus st;
                if (q == null) st = eQuestOperationStatus.QuestDoesNotExist;
                else if (q.Completed || q.Slot == SlotDaily || p.QuestsReplacedToday.Contains(q.Slot)) st = eQuestOperationStatus.CannotReplaceQuest;
                else
                {
                    p.ActiveQuests.Remove(q);
                    var n = NewQuest(p, q.Slot, exclude: q.Id);
                    p.ActiveQuests.Add(n);
                    p.ActiveQuests.Sort((a, b) => a.Slot.CompareTo(b.Slot));
                    p.QuestsReplacedToday.Add(q.Slot);
                    Log.Info($"Quest {q.Id} ({SlotName(q.Slot)}) replaced by {n.Id}");
                    st = eQuestOperationStatus.Success;
                }
                statuses.Add(new ReplaceQuestStatus { QuestGUID = id, Status = st });
            }
        });
        yield return Reply.To(r, new ResponseReplaceQuest { ReplaceQuestStatus = statuses });
        yield return Reply.Push(s, ActivePush());
    }

    // The inbox message for a finished quest.
    public static NetworkPlayerMessage ToMessage(PlayerState.PendingChest c)
    {
        var q = new PlayerState.ActiveQuest { Id = c.QuestId, Slot = c.QuestSlot };
        return new NetworkQuestAwardMessage
        {
            PlayerMessageID = c.Id, QuestGUID = c.QuestId, QuestDefinitionGUID = c.QuestSlot, BucketID = c.Bucket,
            Items = new List<BaseAwardItem> { c.Bucket > 0 ? ChestAward(c.QuestId, c.QuestSlot, c.Bucket, null) : SkullAward(q) },
        };
    }
}
