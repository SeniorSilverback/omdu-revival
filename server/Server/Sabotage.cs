// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Sabotage ranks and results. The Dashboard shows a player's rank from their MMR (game type
// MatchmadeSabotage) and the rank table it gets at login: 5 tiers (Bronze .. Diamond) of 5 ranks
// each, rank 5 lowest and rank 1 highest (icons Ico_<Tier>Tier<n>). The MMR numbers are ours
// (Sabotage settings in config.json); the original servers' aren't known.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Sabotage
{
    private static readonly (eSabotageTiers Type, string Name)[] Tiers =
    {
        (eSabotageTiers.Bronze, "Bronze"), (eSabotageTiers.Silver, "Silver"), (eSabotageTiers.Gold, "Gold"),
        (eSabotageTiers.Platinum, "Platinum"), (eSabotageTiers.Diamond, "Diamond"),
    };
    public const int RankCount = 25;

    // 0 = Bronze 5 ... 24 = Diamond 1.
    public static int RankIndex(double mmr) => Math.Clamp((int)Math.Floor(mmr / ServerConfig.Current.Sabotage.MmrPerRank), 0, RankCount - 1);
    public static string RankName(double mmr)
    {
        if (mmr < 0) return "unranked";
        int i = RankIndex(mmr);
        return $"{Tiers[i / 5].Name} {5 - i % 5}";
    }

    public static PushSabotageRankingDefinition Ranking()
    {
        double per = ServerConfig.Current.Sabotage.MmrPerRank;
        var list = new List<SabotageRankingDefinitionForNetwork>();
        for (int i = 0; i < RankCount; i++)
        {
            var (type, name) = Tiers[i / 5];
            uint number = (uint)(5 - i % 5);
            double lo = i * per, hi = i == RankCount - 1 ? 1_000_000 : (i + 1) * per;
            list.Add(new SabotageRankingDefinitionForNetwork
            {
                TierType = type, TierID = (ulong)i + 1, TierName = $"{name}Tier{number}", TierNumber = number,
                PlayerMinMMR = lo, PlayerMaxMMR = hi, GuildMinMMR = lo, GuildMaxMMR = hi,
            });
        }
        return new PushSabotageRankingDefinition { SabotageTierRankingDefinitions = list };
    }

    public static MMREntry Entry(PlayerState p) => new()
    {
        GameType = eGameType.MatchmadeSabotage, MMR = Math.Max(0, p.SabotageMmr), IsRanked = p.SabotageMmr >= 0,
    };

    public static PushPlayerMMR MmrPush() => new() { PlayerMMR = new List<MMREntry> { Entry(PlayerState.Current) } };

    public static double MmrOf(Accounts.Account a) =>
        a == null ? ServerConfig.Current.Sabotage.StartMmr : Accounts.With(a, () => PlayerState.Current.SabotageMmr is double m && m >= 0 ? m : ServerConfig.Current.Sabotage.StartMmr);

    // Sabotage cards the current account played in a match (Used_<card> from the launcher), for the
    // card achievements (1114-1120).
    public static void RecordCardUses(MatchStats st)
    {
        if (st == null) return;
        var used = st.Values.Where(kv => kv.Key.StartsWith("Used_", StringComparison.OrdinalIgnoreCase) && kv.Value > 0)
                            .Select(kv => (Card: kv.Key[5..].ToLowerInvariant(), N: (uint)Math.Round(kv.Value))).ToList();
        if (used.Count == 0) return;
        PlayerState.Mutate(p => { foreach (var (card, n) in used) p.SabotageCardUses[card] = p.SabotageCardUses.GetValueOrDefault(card) + n; });
        Log.Info("  Sabotage cards played: " + string.Join(", ", used.Select(u => $"{u.Card} x{u.N}")));
        Consumables.UseSabotageCards(used.GroupBy(u => u.Card).ToDictionary(g => g.Key, g => (uint)g.Sum(u => u.N)));
    }

    // The chest of Sabotage cards a match gives (wiki: more for a win and for a longer game).
    public static PlayerState.PendingChest RewardChest(bool won, uint seconds)
    {
        var c = ServerConfig.Current.Sabotage;
        uint cards = (won ? c.MatchCardsWin : c.MatchCardsLoss)
                   + (c.MatchCardsPerExtraMinutes > 0 ? seconds / (c.MatchCardsPerExtraMinutes * 60) : 0);
        cards = Math.Min(cards, Math.Max(1, c.MatchCardsMax));
        if (cards == 0) return null;
        PlayerState.PendingChest pc = null;
        PlayerState.Mutate(p =>
        {
            pc = new PlayerState.PendingChest
            {
                Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Store, ChestGuid = Consumables.ChestSabotageReward,
                Stars = cards, Created = DateTime.UtcNow,
            };
            p.PendingChests.Add(pc);
        });
        return pc;
    }

    // One result for the current account: wins and games counted, rating moved against the other team.
    public sealed class Outcome { public double Before, After; public bool Won; public string RankBefore, RankAfter; }
    public static Outcome Settle(bool won, double opponents)
    {
        var cfg = ServerConfig.Current.Sabotage;
        var o = new Outcome { Won = won };
        PlayerState.Mutate(p =>
        {
            double me = p.SabotageMmr >= 0 ? p.SabotageMmr : cfg.StartMmr;
            o.Before = me;
            o.RankBefore = RankName(p.SabotageMmr);
            double expected = 1.0 / (1.0 + Math.Pow(10, (opponents - me) / 400.0));
            p.SabotageMmr = Math.Round(Math.Max(0, me + cfg.K * ((won ? 1 : 0) - expected)), 1);
            p.SabotageGames++;
            if (won) p.SabotageWins++;
            o.After = p.SabotageMmr;
            o.RankAfter = RankName(p.SabotageMmr);
        });
        Log.Info($"  Sabotage {(won ? "win" : "loss")}: rating {o.Before:0} -> {o.After:0} ({o.RankBefore} -> {o.RankAfter}), against {opponents:0}");
        return o;
    }

    public static uint SkullsFor(ulong map, bool won)
    {
        uint[] perWin = ServerConfig.Current.Sabotage.SkullsPerWin;
        int g = GameData.SabotageBuckets.FindIndex(b => b.GameMaps.Contains(map));
        if (g < 0 || perWin == null || perWin.Length == 0) return 0;
        uint full = perWin[Math.Min(g, perWin.Length - 1)];
        return won ? full : full / 2;
    }

    // A guild's rating: the average of its ranked members (none ranked: not ranked).
    public static double? GuildMmr(ulong guildId)
    {
        var mmrs = Guilds.MembersOf(guildId).Select(Accounts.BySuid).Where(a => a != null)
            .Select(a => Accounts.With(a, () => PlayerState.Current.SabotageMmr)).Where(m => m >= 0).ToList();
        return mmrs.Count > 0 ? mmrs.Average() : null;
    }

    public static List<MMREntry> GuildEntries(ulong guildId) =>
        GuildMmr(guildId) is double m
            ? new List<MMREntry> { new() { GameType = eGameType.MatchmadeSabotage, MMR = Math.Round(m, 1), IsRanked = true } }
            : new List<MMREntry>();

    public static ResponseSabotageGuildInfo GuildLeaderboard(RequestSabotageGuildInfo r)
    {
        var rows = Guilds.AllGuilds()
            .Select(g => (g, mmr: GuildMmr(g.Id)))
            .Where(x => x.mmr.HasValue)
            .OrderByDescending(x => x.mmr)
            .Select(x => new SabotageGuildInfoForNetwork { GuildID = x.g.Id, GuildName = x.g.Name, GuildTag = x.g.Tag, MMRValue = Math.Round(x.mmr.Value, 1) })
            .ToList();
        return new ResponseSabotageGuildInfo
        {
            Status = rows.Count > 0 ? eLeaderboardOperationResult.Success : eLeaderboardOperationResult.NoPlayerEntryFoundForFilter,
            GuildList = rows,
        };
    }

    // The Sabotage leaderboard: ranked players by rating (friends / guild filters like the others).
    public static ResponseSabotagePlayerInfo Leaderboard(RequestSabotagePlayerInfo r)
    {
        var friends = new HashSet<ulong>(Accounts.FriendsOf(Accounts.CurrentSuid));
        ulong myGuild = Guilds.MyId;
        var rows = new List<SabotagePlayerInfoForNetwork>();
        foreach (Accounts.Account a in Accounts.All())
        {
            double mmr = Accounts.With(a, () => PlayerState.Current.SabotageMmr);
            if (mmr < 0) continue;
            bool me = a.Suid == Accounts.CurrentSuid;
            bool friend = friends.Contains(a.Suid), guild = myGuild != 0 && Guilds.IdOf(a.Suid) == myGuild;
            if (!me && r.Filter switch
            {
                eLeaderboardFilter.Friends => !friend,
                eLeaderboardFilter.Guild => !guild,
                eLeaderboardFilter.FriendsAndGuild => !friend && !guild,
                _ => false,
            }) continue;
            rows.Add(new SabotagePlayerInfoForNetwork
            {
                AccountSUID = a.Suid, PlayerName = a.Name, GuildName = Guilds.NameOf(a.Suid), GuildTag = Guilds.TagOf(a.Suid),
                MMRValue = mmr,
            });
        }
        rows = rows.OrderByDescending(x => x.MMRValue).ToList();
        return new ResponseSabotagePlayerInfo
        {
            Status = rows.Count > 0 ? eLeaderboardOperationResult.Success : eLeaderboardOperationResult.NoPlayerEntryFoundForFilter,
            PlayerList = rows,
        };
    }
}
