// Daily login rewards: the Dashboard's "Daily Rewards" calendar ("Each day you log in you'll get
// better and better rewards!"). Every day you log in during a month counts one step further, up to
// 28 per month. Normal days give skulls that grow each week; every 7th day is a chest of your
// highest unlocked tier, like a star chest (as in the original). Rewards arrive in the inbox.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class DailyLogin
{
    public const uint DaysPerMonth = 28;

    // Skulls for a normal day in each week, and whether a day is a milestone chest.
    private static uint SkullsFor(uint day) => ServerConfig.Current.Progression.LoginSkullsPerWeek is { Length: > 0 } w
        ? w[Math.Min((int)((day - 1) / 7), w.Length - 1)] : 0;
    // The chest a day gives: a tier chest (1-4) every 7th day, the Consumable Chest of Sabotage cards
    // on the card days, none (skulls) otherwise.
    private static uint ChestTierFor(uint day) =>
        day % 7 == 0 ? Progression.HighestTier()
        : ServerConfig.Current.Progression.LoginCardChestDays.Contains(day) ? (uint)Consumables.ChestConsumables : 0;
    public static bool IsCardChest(PlayerState.PendingChest c) => c.Kind == PlayerState.ChestKind.Login && c.Bucket == Consumables.ChestConsumables;

    public static BaseAwardItem AwardFor(uint day, List<BaseAwardEntry> contents = null, uint? chestTier = null)
    {
        uint tier = chestTier ?? ChestTierFor(day);
        if (tier > 0)
            return new DailyLoginAwardChestItem
            {
                Day = day, EventChestGUID = tier,
                Awards = contents ?? new List<BaseAwardEntry> { new ChestAward { EventChestGUID = tier, Quantity = 1, HardAwardType = HardAwardTypes.EventChest } },
            };
        return new DailyLoginAward
        {
            Day = day,
            Awards = new List<BaseAwardEntry> { new SkullsCredit { Quantity = SkullsFor(day), HardAwardType = HardAwardTypes.Skulls } },
        };
    }

    // Counts today's login (once per day). Returns the new inbox message, if any.
    public static PlayerState.PendingChest CountLogin()
    {
        PlayerState.PendingChest added = null;
        string month = DateTime.Now.ToString("yyyy-MM"), today = DateTime.Now.ToString("yyyy-MM-dd");
        PlayerState.Mutate(p =>
        {
            if (p.LoginMonth != month) { p.LoginMonth = month; p.LoginDays = 0; }
            if (p.LastLoginDay == today || p.LoginDays >= DaysPerMonth) return;
            p.LastLoginDay = today;
            p.LoginDays++;
            p.LoginDaysTotal++;
            uint tier = ChestTierFor(p.LoginDays);
            added = new PlayerState.PendingChest
            {
                Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Login, LoginDay = p.LoginDays,
                Bucket = tier, Created = DateTime.UtcNow,
            };
            p.PendingChests.Add(added);
        });
        if (added != null)
            Log.Info($"Daily login: day {added.LoginDay} of this month, " +
                     (IsCardChest(added) ? "Consumable Chest" : added.Bucket > 0 ? $"milestone chest ({Progression.TierNames[added.Bucket]})" : $"{SkullsFor(added.LoginDay)} skulls") + " waiting in the inbox");
        return added;
    }

    // Post-login: the month's calendar, today's step, and a new reward message if this is the first
    // login today.
    public static IEnumerable<BotNetMessage> LoginPackets(Session s)
    {
        var added = CountLogin();
        var p = PlayerState.Current;
        yield return Reply.Push(s, new ResponseDailyLoginRewards
        {
            Month = DateTime.Now.Month,
            Entries = Enumerable.Range(1, (int)DaysPerMonth).Select(d => new PacketDailyLoginPeriodEntry { Day = (uint)d, AwardItem = AwardFor((uint)d) }).ToList(),
        });
        if (p.LoginDays > 0)
            yield return Reply.Push(s, new PushDailyLoginReward { Day = p.LoginDays, TotalDays = p.LoginDays, AwardItem = AwardFor(p.LoginDays) });
        if (added != null)
            yield return Reply.Push(s, Handlers.MessagesPush(new[] { added }));
    }

    public static NetworkPlayerMessage ToMessage(PlayerState.PendingChest c) => new NetworkDailyLoginAwardMessage
    {
        PlayerMessageID = c.Id, Day = c.LoginDay, Items = new List<BaseAwardItem> { AwardFor(c.LoginDay, null, c.Bucket) },
    };

    public static uint Skulls(PlayerState.PendingChest c) => c.Bucket > 0 ? 0 : SkullsFor(c.LoginDay);
}
