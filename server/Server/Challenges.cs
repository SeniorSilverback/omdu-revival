// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Weekly challenges. The challenge list (Data/weekly_challenges.json) comes from the game's wiki:
// map, waves, par time, the three heroes and the fixed loadout, with item IDs matched to the game's
// DataMap. The Dashboard has the names and descriptions (MapNames.WC_<x>_01 / MapDescriptions.WC_<x>_01),
// and the game has the challenge waves built into the map scripts, switched on by a code such as
// "WCRestrictedSection01" (RGameReplicationInfo.DefaultOfflineWeeklyChallenge in DefaultGame.ini).
//
// One challenge is active at a time and it changes every Tuesday at 17:00 local time, like the
// original. Everyone plays with the same heroes and loadout at base tier (no trap upgrades, parts or
// level bonuses). Rewards are the normal battleground ones at the player's highest tier.
// The leaderboard holds the player's own best score.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OMDU.Server;

public static class Challenges
{
    public const uint MapIdBase = 30000;          // challenge map = MapIdBase + challenge id
    public const ulong DeckIdBase = 900_000;      // the challenge's fixed loadout as a deck id
    private const int GearSlot = 0, GuardianSlot = 2, TrapSlot = 4, TrapSlots = 7;

    public sealed class Challenge
    {
        public string name { get; set; } = "";
        public string key { get; set; } = "";          // WC_<x>_01 (Dashboard text)
        public string waveCode { get; set; } = "";     // WC<x>01 (game scripts)
        public string umap { get; set; } = "";
        public string mapName { get; set; } = "";
        public uint waves { get; set; }
        public uint parSeconds { get; set; }
        public string conditions { get; set; } = "";
        public List<ulong> heroes { get; set; } = new();
        public List<ulong> deck { get; set; } = new();

        public ulong Id;        // 1-based position in the file
        public uint MapId => MapIdBase + (uint)Id;
        public ulong DeckId => DeckIdBase + Id;
    }

    private sealed class ChallengeFile { public List<Challenge> challenges { get; set; } = new(); }

    public static List<Challenge> All { get; private set; } = new();

    public static void Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Data", "weekly_challenges.json");
        if (!File.Exists(path)) { Log.Warn($"No weekly challenges ({path} missing)"); return; }
        All = JsonSerializer.Deserialize<ChallengeFile>(File.ReadAllText(path))?.challenges ?? new();
        for (int i = 0; i < All.Count; i++) All[i].Id = (ulong)i + 1;
        Log.Info($"Weekly challenges: {All.Count} loaded");
    }

    public static Challenge ByMap(ulong mapId) => All.FirstOrDefault(c => c.MapId == mapId);
    public static Challenge ByDeck(ulong deckId) => All.FirstOrDefault(c => c.DeckId == deckId);
    public static bool IsChallengeMap(ulong mapId) => ByMap(mapId) != null;

    // The map entries for the Dashboard's map list.
    public static IEnumerable<GameMap> Maps(Func<string, string> splashFor) => All.Select(c => new GameMap
    {
        MapID = c.MapId,
        MapName = c.umap,
        MapDisplayName = "MapNames." + c.key,
        MapDescription = "MapDescriptions." + c.key,
        SplashImage = splashFor(c.umap.Replace(".umap", "")),
        HeroGUID = 0, DeckGUID = 0, SuggestedLevel = 1, ArrangedGame = false,
        GameType = eMapGameType.MapGameType_Challenge,
        Bots = new List<GameMapBot>(), LootText = "", MinionText = "",
        Leaderboard = true,
        NumWaves = c.waves,
        NormalParTime = c.parSeconds, EliteParTime = c.parSeconds,
        EndlessWaveRatingThresholds = new List<int>(),
        PresentationStyle = eMapPresentationStyle.Default,
        Mobs = new List<ulong>(),
        SubBucketSuggestedLevelRange = "",
    });

    // ------------------------------------------------------------ the weekly rotation

    // A Tuesday 17:00 to count weeks from. The order of the list repeats after every challenge has had a week.
    private static readonly DateTime Epoch = new(2026, 1, 6, 17, 0, 0, DateTimeKind.Local);

    public static DateTime WeekStart(DateTime now)
    {
        int weeks = (int)Math.Floor((now - Epoch).TotalDays / 7);
        return Epoch.AddDays(weeks * 7.0);
    }

    public static Challenge ActiveAt(DateTime now)
    {
        if (All.Count == 0) return null;
        string pin = ServerConfig.Current.WeeklyChallenge?.Trim() ?? "";
        if (pin.Length > 0)
        {
            Challenge p = All.FirstOrDefault(c => string.Equals(c.name, pin, StringComparison.OrdinalIgnoreCase)
                                                || string.Equals(c.key, pin, StringComparison.OrdinalIgnoreCase));
            if (p != null) return p;
            Log.Warn($"WeeklyChallenge \"{pin}\" in config.json is not a known challenge; using the weekly rotation");
        }
        int weeks = (int)Math.Floor((now - Epoch).TotalDays / 7);
        return All[((weeks % All.Count) + All.Count) % All.Count];
    }

    public static Challenge Active => ActiveAt(DateTime.Now);
    public static Challenge Previous => ActiveAt(DateTime.Now.AddDays(-7));
    private static string WeekKey(DateTime now) => WeekStart(now).ToString("yyyy-MM-dd");

    // ------------------------------------------------------------ the loadout

    public static List<Decks.Card> Cards(Challenge c)
    {
        var cards = new List<Decks.Card>();
        int gear = 0, guardians = 0, traps = 0;
        var freeGear = new Queue<int>();
        foreach (ulong item in c.deck)
        {
            GameData.ItemKind kind = GameData.Items.TryGetValue(item, out var info) ? info.Kind : GameData.ItemKind.Trap;
            if (kind == GameData.ItemKind.Gear && gear < 2) cards.Add(new Decks.Card { ItemGuid = item, Slot = GearSlot + gear++ });
            else if (kind == GameData.ItemKind.Guardian && guardians < 2) cards.Add(new Decks.Card { ItemGuid = item, Slot = GuardianSlot + guardians++ });
            else if (traps < TrapSlots) cards.Add(new Decks.Card { ItemGuid = item, Slot = TrapSlot + traps++ });
            else
            {
                // An eighth trap (Grand Finale) goes in a free gear slot: the hotbar holds 9.
                int slot = Enumerable.Range(GearSlot, 2).FirstOrDefault(s => cards.All(x => x.Slot != s), -1);
                if (slot >= 0) cards.Add(new Decks.Card { ItemGuid = item, Slot = slot });
                else Log.Warn($"Challenge {c.name}: no room for item {item}");
            }
        }
        return cards;
    }

    public static Decks.Deck DeckOf(Challenge c) => new()
    {
        Id = c.DeckId, ProtoGuid = 100883, Name = c.name, Icon = "None", Cards = Cards(c),
    };

    public static DeckEntry DeckEntryOf(Challenge c)
    {
        DeckEntry e = Decks.ToEntry(DeckOf(c));
        e.Locked = true;
        e.IsDesignerDeck = true;
        return e;
    }

    public static PacketChallenge ToPacket(Challenge c, DateTime start) => new()
    {
        ChallengeID = c.Id,
        GameMapID = c.MapId,
        AllowedHeroes = c.heroes.ToList(),
        Deck = new PacketDeckContents { DeckGUID = c.DeckId, DeckProtoGUID = 100883, DeckItems = c.deck.ToList() },
        ChallengeStartDate = start.ToUniversalTime(),
    };

    // ------------------------------------------------------------ progress and personal best

    private static uint BestStars(Challenge c) =>
        PlayerState.Current.MapResults.Where(r => r.Map == c.MapId).Select(r => r.Stars).DefaultIfEmpty(0u).Max();

    public static PushPlayerChallengeProgress ProgressPush(Challenge c)
    {
        var p = PlayerState.Current;
        bool played = p.MapResults.Any(r => r.Map == c.MapId);
        bool won = p.MapResults.Any(r => r.Map == c.MapId && r.Won);
        return new PushPlayerChallengeProgress
        {
            ChallengeID = c.Id,
            Status = won ? eChallengeStatus.Completed : played ? eChallengeStatus.Attempted : eChallengeStatus.None,
            StarsEarned = (int)BestStars(c),
            ViewedChallenge = p.ChallengeViewedWeek == WeekKey(DateTime.Now),
        };
    }

    public static IEnumerable<BotNetMessage> LoginPackets(Session s)
    {
        Challenge c = Active;
        if (c == null) yield break;
        Log.Info($"Weekly challenge this week: {c.name} ({c.mapName}, code {c.waveCode})");
        yield return Reply.Push(s, new PushActiveChallenge { Challenge = ToPacket(c, WeekStart(DateTime.Now)) });
        foreach (Challenge done in All.Where(x => PlayerState.Current.MapResults.Any(r => r.Map == x.MapId)))
            if (done != c) yield return Reply.Push(s, ProgressPush(done));
        yield return Reply.Push(s, ProgressPush(c));
    }

    public static void Viewed() => PlayerState.Mutate(p => p.ChallengeViewedWeek = WeekKey(DateTime.Now));

    // Keeps the best score for the challenge. Returns true for a new best.
    public static bool RecordScore(ulong mapId, uint score, uint stars, ulong hero)
    {
        bool best = false;
        PlayerState.Mutate(p =>
        {
            p.ChallengeBest.TryGetValue(mapId, out var old);
            if (old == null || score > old.Score)
            {
                p.ChallengeBest[mapId] = new PlayerState.ChallengeRecord
                {
                    Score = score, Stars = Math.Max(stars, old?.Stars ?? 0), Hero = hero, When = DateTime.Now.ToString("yyyy-MM-dd"),
                };
                best = true;
            }
            else if (stars > old.Stars) old.Stars = stars;
        });
        return best;
    }

    // The map leaderboards (Survival and Endless): the player's best score on the map.
    public static void RecordMapScore(ulong mapId, uint score, uint stars, uint waves, ulong hero)
    {
        PlayerState.Mutate(p =>
        {
            p.MapBest.TryGetValue(mapId, out var old);
            if (old == null || score > old.Score)
                p.MapBest[mapId] = new PlayerState.ChallengeRecord
                {
                    Score = score, Stars = Math.Max(stars, old?.Stars ?? 0), Hero = hero, Waves = Math.Max(waves, old?.Waves ?? 0),
                    When = DateTime.Now.ToString("yyyy-MM-dd"),
                };
            else { old.Stars = Math.Max(old.Stars, stars); old.Waves = Math.Max(old.Waves, waves); }
        });
    }

    public static ResponseLeaderboardInfo MapLeaderboard(RequestLeaderboardInfo r)
    {
        bool has = PlayerState.Current.MapBest.TryGetValue(r.MapID, out var b);
        var map = GameData.FindMap(r.MapID);
        var list = new List<LeaderboardPlayerInfoForNetwork>();
        if (has)
            list.Add(new LeaderboardPlayerInfoForNetwork
            {
                AccountSUID = Accounts.CurrentSuid, Username = Accounts.CurrentName, GuildTag = "", GuildName = "",
                IsRobotEmployee = false, PlayedOn = b.When ?? "", FounderLevel = "",
                Wave = b.Waves > 0 ? b.Waves : map?.NumWaves ?? 0, Score = b.Score, Rank = 1, StarsEarned = b.Stars,
            });
        return new ResponseLeaderboardInfo
        {
            Status = has ? eLeaderboardOperationResult.Success : eLeaderboardOperationResult.NoPlayerEntryFoundForFilter,
            PlayerList = list,
        };
    }

    private static LeaderboardPlayerInfoForNetwork Entry(Challenge c)
    {
        if (c == null || !PlayerState.Current.ChallengeBest.TryGetValue(c.MapId, out var r)) return null;
        return new LeaderboardPlayerInfoForNetwork
        {
            AccountSUID = Accounts.CurrentSuid, Username = Accounts.CurrentName, GuildTag = "", GuildName = "",
            IsRobotEmployee = false, PlayedOn = r.When ?? "", FounderLevel = "",
            Wave = c.waves, Score = r.Score, Rank = 1, StarsEarned = r.Stars,
        };
    }

    public static ResponseChallengeLeaderboardInfo Leaderboard(RequestChallengeLeaderboardInfo r)
    {
        var e = Entry(ByMap(r.MapID));
        return new ResponseChallengeLeaderboardInfo
        {
            Status = e != null ? eLeaderboardOperationResult.Success : eLeaderboardOperationResult.NoPlayerEntryFoundForFilter,
            PlayerList = e != null ? new List<LeaderboardPlayerInfoForNetwork> { e } : new List<LeaderboardPlayerInfoForNetwork>(),
        };
    }

    public static ResponseCurrentChallengeLeaderboardInfo CurrentLeaderboard()
    {
        Challenge c = Active;
        var e = Entry(c);
        return new ResponseCurrentChallengeLeaderboardInfo
        {
            Status = c == null ? eLeaderboardOperationResult.ActiveChallengeNotFound
                   : e == null ? eLeaderboardOperationResult.NoPlayerEntryFoundForFilter : eLeaderboardOperationResult.Success,
            Player = e ?? new LeaderboardPlayerInfoForNetwork { Username = "", GuildTag = "", GuildName = "", PlayedOn = "", FounderLevel = "" },
            CurrentChallengeDefinition = c != null ? ToPacket(c, WeekStart(DateTime.Now)) : new PacketChallenge(),
        };
    }

    public static ResponsePreviousChallengeLeaderboardInfo PreviousLeaderboard()
    {
        Challenge c = All.Count > 1 ? Previous : null;
        var e = Entry(c);
        return new ResponsePreviousChallengeLeaderboardInfo
        {
            Status = c == null ? eLeaderboardOperationResult.PreviousChallengeNotFound
                   : e == null ? eLeaderboardOperationResult.NoPlayerEntryFoundForFilter : eLeaderboardOperationResult.Success,
            Player = e ?? new LeaderboardPlayerInfoForNetwork { Username = "", GuildTag = "", GuildName = "", PlayedOn = "", FounderLevel = "" },
            PreviousChallengeDefinition = c != null ? ToPacket(c, WeekStart(DateTime.Now.AddDays(-7))) : new PacketChallenge(),
        };
    }
}
