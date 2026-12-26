// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// The post-game results screens. After a match the Dashboard (on the hero select page) waits for
// DataGameResults and a PlayerAwardNotification with ShowPostGameRewards, then shows:
//   - Battleground Summary: stars (rift points, par time), star and hero victory rewards
//   - Quest Progress: quests completed in this match
//   - Game Summary: XP bar, skulls, chests awarded, level up
//   - Tier unlocked, when the account level reached a new tier
// and the stats page. Its Continue button leaves the lobby itself.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class PostGame
{
    public sealed class Summary
    {
        public ulong Map, Hero;
        public bool Won, Endless;
        public uint Stars, Coin, Traps, Seconds;
        public int RiftLeft, RiftStart;
        public uint XpBase, XpWin, Skulls;
        public uint LevelBefore, LevelAfter;
        public ulong XpBefore, XpAfter;
        public List<PlayerState.PendingChest> Chests = new();
        public List<PlayerState.ActiveQuest> Quests = new();
        public MatchStats Stats = new();
        public uint ParSeconds;       // the map's real par (0: use the game's own time bonus)
        public uint EndlessWaves;     // Endless: waves defeated
        public MatchScore Score;
        public Chaos.Key FoundKey;    // a Chaos Key found after this match
        public Chaos.Outcome Chaos;
        public Sabotage.Outcome Sabotage;   // Sabotage: rating before and after
        public List<Mate> Mates = new();    // the other players in the match (match servers)
    }

    // Another player in the match, for the stats page (from the match server's report).
    public sealed class Mate
    {
        public string Name = "", GuildTag = "", GuildName = "";
        public ulong Hero, Avatar, Background, Badge, Title;
        public uint Level, Coin, Traps;
        public bool SameTeam = true;
        public MatchStats Stats = new();
    }

    // The game's own end-of-match score (RGameState.UpdatePVEScore), as the hook reports it:
    //   survival: (kill + combo) x deaths x time x rift points;  endless: (kill + combo) x deaths x waves.
    // Offline the game rates time against a fixed 5-minute par, so when the map's real par differs
    // (weekly challenges) the time bonus is worked out again the same way: ((par x 1.26) / time)^3, at least 1.
    public sealed class MatchScore
    {
        public double Kill, Combo, Deaths = 1, Time = 1, Rift = 1, Waves = 1;
        public uint Total;
        public bool FromGame;
    }

    private static double Trunc2(double v) => Math.Floor(v * 100) / 100;

    public static MatchScore ScoreOf(MatchStats st, bool won, bool endless, uint secondsFromFirstWave, uint par)
    {
        var s = new MatchScore();
        if (st == null || !st.Has("baseKillScore")) return s;
        s.FromGame = true;
        s.Kill = Math.Floor(st.Get("baseKillScore"));
        s.Combo = Math.Floor(st.Get("comboScore"));
        s.Deaths = st.Get("DeathScoreMultiplier");
        s.Time = st.Has("TimeScoreMultiplier") ? st.Get("TimeScoreMultiplier") : 1;
        s.Rift = st.Get("RiftPointScoreMultiplier");
        s.Waves = st.Get("WaveScoreMultiplier");
        double gamePar = st.Get("ParTimeForStar");
        if (!endless && par > 0 && Math.Abs(gamePar - par) > 0.5)
            s.Time = won && secondsFromFirstWave > 0 ? Trunc2(Math.Max(Math.Pow(par * 1.26 / secondsFromFirstWave, 3), 1)) : 1;
        double total = endless ? (s.Kill + s.Combo) * s.Deaths * s.Waves
                               : (s.Kill + s.Combo) * s.Deaths * s.Time * s.Rift;
        // The game's own total when its time bonus stands (exactly what it showed in the match).
        if (st.Has("TotalDynamicScore") && (endless || par == 0 || Math.Abs(gamePar - par) <= 0.5))
            total = st.Get("TotalDynamicScore");
        s.Total = (uint)Math.Max(0, Math.Min(uint.MaxValue, total));
        return s;
    }

    public static DataGameResults Results(Summary m)
    {
        GameMap map = GameData.FindMap(m.Map);
        var cfg = ServerConfig.Current;
        var player = PlayerStats(new Mate
        {
            Name = Accounts.CurrentName, GuildTag = Guilds.MyTag, GuildName = Guilds.MyName,
            Hero = m.Hero, Level = m.LevelAfter, Coin = m.Coin, Traps = m.Traps,
            Avatar = PlayerState.Current.Avatar, Background = PlayerState.Current.Background,
            Badge = PlayerState.Current.Badge, Title = PlayerState.Current.Title, Stats = m.Stats,
        }, m.Score, m.Endless);
        player.ExperiencePointsGained = m.XpBase + m.XpWin; player.SoftCurrencyWon = m.Skulls;
        var mine = new List<DataPlayerStats> { player };
        var theirs = new List<DataPlayerStats>();
        foreach (Mate x in m.Mates)
            (x.SameTeam ? mine : theirs).Add(PlayerStats(x,
                m.Sabotage != null ? null : ScoreOf(x.Stats, m.Won, m.Endless, m.Seconds, m.ParSeconds), m.Endless));
        DataTeamStats Team(bool winner, uint rift, List<DataPlayerStats> players) => new()
        {
            IsWinner = winner, RemainingRiftPoints = rift, PlayerStats = players,
            TrapMoneyEarned = players.Count > 0 ? (uint)players.Sum(p => (long)p.CoinEarned) : 0,
            TeamCoinEarned = (int)players.Sum(p => (long)p.CoinEarned),
            MinionKills = (uint)players.Sum(p => (long)p.MinionKills), PlayerKills = (uint)players.Sum(p => (long)p.PlayerKills),
            TeamTrapKills = (int)players.Sum(p => p.TrapKills), TeamBestCombo = (int)players.Select(p => p.PlayerBestCombo).DefaultIfEmpty(0u).Max(),
            TeamCombosEarned = (int)players.Sum(p => p.PlayerCombos),
            // Chaos Trials: the results page reads the key's change from the first award entry.
            IsKeystoneGame = m.Chaos != null && players == mine,
            TeamKeystoneInfo = (players == mine ? m.Chaos?.Before : null) ?? new KeystoneDetailPacket(),
            TeamKeystoneAwards = players == mine && m.Chaos?.Entry != null ? new List<BaseAwardEntry> { m.Chaos.Entry } : new List<BaseAwardEntry>(),
        };
        return new DataGameResults
        {
            Winner = m.Won,
            GameLengthInSeconds = m.Seconds,
            PVEMaxWaveReached = m.Endless ? m.EndlessWaves : m.Won ? map?.NumWaves ?? 0 : 0,
            StarsEarned = m.Stars,
            PVEScore = m.Score?.Total ?? 0,
            StartingRiftPoints = (uint)Math.Max(0, m.RiftStart),
            GameMapID = m.Map,
            GameType = m.Chaos != null ? eGameType.PVEDirectKeystone : m.Sabotage != null ? eGameType.DirectSabotage : eGameType.PVEDirectSurvival,
            DisplayStarResults = !m.Endless && m.Chaos == null && m.Sabotage == null,
            TeamStats = new List<DataTeamStats>
            {
                Team(m.Won, (uint)Math.Max(0, m.RiftLeft), mine),
                Team(!m.Won, 0, theirs),
            },
        };
    }

    // One player's line on the stats page.
    static DataPlayerStats PlayerStats(Mate x, MatchScore score, bool endless)
    {
        var player = new DataPlayerStats
        {
            Name = x.Name, GuildTag = x.GuildTag, GuildName = x.GuildName, Class = "", ComputerName = "",
            CharacterGUID = x.Hero, PlayerLevel = x.Level,
            TrapsBuilt = x.Traps, CoinEarned = x.Coin,
            SelectedAvatar = x.Avatar, SelectedBackground = x.Background,
            SelectedBadge = x.Badge, SelectedTitle = x.Title,
            PlayerBoosts = new List<PlayerBoostStatus>(),
        };
        var st = x.Stats;
        player.PlayerKills = st.U("Kills"); player.PlayerDeaths = st.U("Deaths"); player.Assists = st.U("Assists");
        player.MinionKills = st.U("MinionKills"); player.TrapKills = st.U("TrapKills");
        player.TrapsSold = st.U("TrapsSold");
        if (st.Has("TrapsBuilt")) player.TrapsBuilt = st.U("TrapsBuilt");
        if (st.Has("TotalCoin")) player.CoinEarned = st.U("TotalCoin");
        player.ComboCoinEarned = st.U("ComboCoinEarned"); player.PlayerCombos = st.U("CombosEarned"); player.PlayerBestCombo = st.U("BestCombo");
        player.PrimaryAbilityUsed = st.U("PrimaryAbilityUseCount"); player.SecondaryAbilityUsed = st.U("SecondaryAbilityUseCount");
        player.DamageDealtMobs = st.U("MobDamageDealt"); player.DamageDealtPlayers = st.U("PlayerDamageDealt");
        player.TotalDamageDealt = st.U("MobDamageDealt") + st.U("PlayerDamageDealt");
        player.ActualDamageDealtMobs = player.DamageDealtMobs; player.ActualTotalDamageDealt = player.TotalDamageDealt;
        player.PlayerTrapDamage = st.U("TrapDamageDealt"); player.PlayerHealingDone = st.U("HealingDone");
        player.PlayerDamageTaken = st.U("DamageTaken"); player.PlayerDamageTakenActual = st.U("DamageTaken"); player.CoinSpent = st.U("TrapCoinSpent"); player.DamageMitigated = st.U("DamageMitigated");
        player.PlayerBattleLevel = st.U("BattleLevel");
        if (score?.FromGame == true)
        {
            var sc = score;
            player.Score = sc.Total; player.KillScore = sc.Kill; player.ComboBonusScore = sc.Combo;
            player.HeroSurvivalBonusScoreMultiplier = sc.Deaths;
            player.TimeBonusScoreMultiplier = endless ? 0 : sc.Time;
            player.RiftPointBonusScoreMultiplier = endless ? 0 : sc.Rift;
            player.WaveBonusScoreMultiplier = endless ? sc.Waves : 0;
        }
        return player;
    }

    public static PlayerAwardNotification Awards(Summary m)
    {
        static ChestAward Chest(ulong guid) => new() { EventChestGUID = guid, Quantity = 1, HardAwardType = HardAwardTypes.EventChest };
        var items = new List<BaseAwardItem>();

        var match = new List<BaseAwardEntry>();
        if (m.XpBase > 0) match.Add(new BaseXP { Quantity = m.XpBase, HardAwardType = HardAwardTypes.XP });
        if (m.XpWin > 0) match.Add(new WinningXP { Quantity = m.XpWin, HardAwardType = HardAwardTypes.XP });
        if (m.Skulls > 0) match.Add(new SkullsCredit { Quantity = m.Skulls, HardAwardType = HardAwardTypes.Skulls });
        items.Add(new GameResultsAward { Awards = match });

        foreach (var c in m.Chests)
        {
            if (c.Kind == PlayerState.ChestKind.Stars)
                items.Add(new StarAwards
                {
                    GameStateID = Guid.Empty, GameMapID = m.Map, GameType = eGameType.PVEDirectSurvival,
                    BucketID = c.Bucket, EarnedStars = c.Stars, Awards = new List<BaseAwardEntry> { Chest(c.Bucket) },
                });
            else if (c.Kind == PlayerState.ChestKind.Chaos)
                items.Add(new EventChestAward { EventChestGUID = c.ChestGuid, Awards = new List<BaseAwardEntry> { Chest(c.ChestGuid) } });
            else if (c.Kind == PlayerState.ChestKind.HeroWin)
                items.Add(new HeroWinAward { HeroGUID = m.Hero, MapGUID = m.Map, Awards = new List<BaseAwardEntry> { Chest(200 + c.Bucket) } });
        }

        foreach (var q in m.Quests)
            items.Add(OMDU.Server.Quests.Award(q));

        // A found Chaos Key: the results show it with its map and conditions.
        if (m.FoundKey != null)
            items.Add(new KeystoneAward { KeystoneDetailID = m.FoundKey.Id, Awards = new List<BaseAwardEntry> { OMDU.Server.Chaos.GrantEntry(m.FoundKey) } });

        if (m.LevelAfter > m.LevelBefore)
            items.Add(new LevelUpAward
            {
                Level = m.LevelAfter,
                Awards = new List<BaseAwardEntry>
                {
                    new SkullsCredit { Quantity = ServerConfig.Current.Progression.SkullsPerLevelUp * (m.LevelAfter - m.LevelBefore), HardAwardType = HardAwardTypes.Skulls },
                },
            });

        // A new tier (bucket) reached with this level.
        foreach (var b in GameData.Buckets.Where(b => b.LevelRequired > 0 && m.LevelBefore < b.LevelRequired && m.LevelAfter >= b.LevelRequired))
            items.Add(new BucketUnlockAward
            {
                BucketID = (uint)b.BucketID,
                Awards = new List<BaseAwardEntry> { new BucketUnlockAwardEntry { Quantity = 1, HardAwardType = HardAwardTypes.NoHardAward } },
            });

        return new PlayerAwardNotification
        {
            Items = items,
            RewardPercentage = 100,
            StartingLevel = m.LevelBefore, EndingLevel = m.LevelAfter,
            StartingXP = Handlers.XpIntoLevel(m.XpBefore, m.LevelBefore), EndingXP = Handlers.XpIntoLevel(m.XpAfter, m.LevelAfter),
            GameStateID = Guid.Empty, ShowPostGameRewards = true,
        };
    }
}
