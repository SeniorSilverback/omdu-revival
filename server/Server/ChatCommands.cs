// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Commands typed into any chat box (global, guild, party, whisper or the lobby's) starting with "/".
// They are not passed on to anyone; the answer goes only to the player who typed them. Only the
// accounts in config.json's ChatCommands.Admins may use them.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class ChatCommands
{
    private static readonly string[] Help =
    {
        "/giveall - everything: heroes, items, skins, max traps, consumables and currency",
        "/giveall heroes | items | skins | vanity | traps | consumables | currency - one part of it",
        "/givevanity <item> [player] - give an avatar, background, badge or title (e.g. Streamer, founder_level_1)",
        "/gold <n>, /skulls <n>, /gibs <n> - add that much",
        "/level <n> - set your account level (1-100)",
        "/sabotage reset - clear your Sabotage rating",
        "/reset all - start your account over, Prologue included (asks to confirm)",
        "/reset keepprologue - start over but keep the Prologue and tutorials done (asks to confirm)",
        "/reset achievements - clear all achievements and their counters (asks to confirm)",
        "/online - who is connected; /kick <who>; /ban <who> [reason]; /unban <who>",
        "/skipprologue <who> - mark the Prologue and Survival tutorial done for a player",
        "/unlockheroes <who> - unlock every hero for a player",
        "/bots <yours> [theirs] [difficulty 0-9] - test: bot players on your team and the other Sabotage team (0 = off)",
        "/banip <ip>; /unbanip <ip>; /bans - list bans   (<who> = account name or number)",
        "/version - the server's OMDU Revival version (anyone can use this one)",
        "/name <new name> - rename your own account (anyone can use this one)",
        "/party <player> - invite a player to your party (anyone can use this one)",
    };

    // Resets waiting for "/reset ... confirm": account -> (which reset, asked when).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, (string Mode, DateTime At)> PendingReset = new();

    // Runs a command line for the current account (the session's). Returns the answer lines.
    public static List<string> Run(Session s, string line)
    {
        // For everyone: which release the server runs (the game's own is in its window title).
        if (line.Trim().Equals("/version", StringComparison.OrdinalIgnoreCase))
            return new() { $"This server runs OMDU Revival {BuildInfo.Version}. Your game's version is in its window title." };
        // For everyone: a party invite by name (the friends list's menu can close before an option is
        // picked, so its "Invite to Party" never gets sent).
        {
            string[] pw = line.TrimStart('/').Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (pw.Length >= 1 && pw[0].Equals("party", StringComparison.OrdinalIgnoreCase))
            {
                if (pw.Length < 2) return new() { "Usage: /party <player name> - invite them to your party." };
                var msgs = Party.Handle(s, new ServerInviteToParty { PlayerName = pw[1].Trim() }).ToList();
                foreach (var m in msgs) _ = s.Connection.Send(Reply.Push(s, m));
                var ack = msgs.OfType<ServerAckInviteToParty>().FirstOrDefault();
                return new() { ack == null ? "Party invite: no answer." : ack.Status == ePartyOperationStatus.Success ? $"Party invite sent to {pw[1].Trim()}." : $"Party invite to {pw[1].Trim()} not sent: {ack.Status}." };
            }
        }
        // For everyone: rename your own account.
        {
            string[] nw = line.TrimStart('/').Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (nw.Length >= 1 && (nw[0].Equals("name", StringComparison.OrdinalIgnoreCase) || nw[0].Equals("rename", StringComparison.OrdinalIgnoreCase)))
            {
                if (nw.Length < 2) return new() { "Usage: /name <new name> - 3 to 16 letters, digits, spaces, _ or -." };
                string old = s.Account?.Name ?? "";
                if (Accounts.Rename(s.Account, nw[1]) is string why) return new() { why };
                s.Name = s.Account.Name;
                return new() { $"Renamed from {old} to {s.Account.Name}. Restart the Dashboard to see it everywhere." };
            }
        }
        var cfg = ServerConfig.Current.ChatCommands;
        if (!cfg.Enabled) return new() { "Chat commands are turned off on this server." };
        if (!IsAdmin(s.Account)) return new() { "Chat commands are for this server's admins only." };
        string[] w = line.TrimStart('/').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 0) return Help.ToList();
        string arg = w.Length > 1 ? w[1].ToLowerInvariant() : "";
        Log.Info($"Chat command from {s.Account.Name}: {line}");
        if (Admin.Run(w, s.Account.Name) is List<string> answer) return answer;
        switch (w[0].ToLowerInvariant())
        {
            case "help": case "?": return Help.ToList();
            case "giveall": return GiveAll(arg);
            case "givevanity": return GiveVanity(s, w);
            case "gold": return AddCurrency("gold", w);
            case "skulls": return AddCurrency("skulls", w);
            case "gibs": return AddCurrency("gibs", w);
            case "level":
                if (w.Length < 2 || !uint.TryParse(w[1], out uint lv) || lv < 1 || lv > 100) return new() { "Usage: /level <1-100>" };
                PlayerState.Mutate(p => { p.XP = Handlers.XpForLevel(lv); p.Level = lv; });
                return new() { $"Account level set to {lv}." };
            case "reset": return Reset(s, arg, w.Length > 2 ? w[2].ToLowerInvariant() : "");
            case "sabotage" when arg == "reset":
                PlayerState.Mutate(p => { p.SabotageMmr = -1; p.SabotageGames = 0; p.SabotageWins = 0; });
                return new() { "Sabotage rating cleared (unranked)." };
            default:
                return new() { $"Unknown command \"/{w[0]}\". Type /help for the list." };
        }
    }

    private static List<string> Reset(Session s, string mode, string confirm)
    {
        if (mode is not ("all" or "keepprologue" or "achievements")) return new() { "Usage: /reset all, /reset keepprologue or /reset achievements" };
        ulong me = s.Account.Suid;
        if (confirm != "confirm")
        {
            PendingReset[me] = (mode, DateTime.UtcNow);
            if (mode == "achievements")
                return new()
                {
                    "This clears all your achievements and the counters only they use (lifetime kills and damage, best match records, chests opened, login days, Sabotage cards played), and any unclaimed achievement rewards.",
                    "Rewards you already claimed stay. Achievements for things you still have (map stars, trap tiers, level, Sabotage wins and rank) complete again and give their rewards again.",
                    "To go ahead, type: /reset achievements confirm   (within 60 seconds)",
                };
            return new()
            {
                mode == "all"
                    ? "This wipes EVERYTHING on your account: level, heroes, items, cards, currency, chests, quests, achievements, Chaos keys, Sabotage rating, decks, and the Prologue."
                    : "This wipes everything on your account except the Prologue and tutorials: level, heroes, items, cards, currency, chests, quests, achievements, Chaos keys, Sabotage rating and decks.",
                "Friends, guild and your name stay. A backup of your save is kept next to it.",
                $"To go ahead, type: /reset {mode} confirm   (within 60 seconds)",
            };
        }
        if (!PendingReset.TryRemove(me, out var p) || p.Mode != mode || DateTime.UtcNow - p.At > TimeSpan.FromSeconds(60))
            return new() { $"Type /reset {mode} first, then /reset {mode} confirm within 60 seconds." };
        if (mode == "achievements")
        {
            int pending = 0;
            PlayerState.Mutate(p =>
            {
                p.AchievementsDone.Clear(); p.AchievementProgress.Clear(); p.LifetimeStats.Clear();
                p.ChestsOpened = 0; p.LoginDaysTotal = 0; p.SabotageCardUses.Clear();
                pending = p.PendingChests.RemoveAll(c => c.Kind == PlayerState.ChestKind.Achievement);
            });
            Log.Info($"Account {s.Account.Name}: achievements reset ({pending} unclaimed rewards removed)");
            return new() { "Achievements reset. Restart the Dashboard to see them cleared." };
        }
        string backup = PlayerState.ResetAll(keepPrologue: mode == "keepprologue");
        Decks.ResetToStarter();
        Accounts.FirstLoad(s.Account);   // starter heroes, items and potions, as for a new account
        Log.Info($"Account {s.Account.Name} reset ({mode}){(backup != "" ? $", old save kept as {System.IO.Path.GetFileName(backup)}" : "")}");
        return new()
        {
            mode == "all" ? "Your account has been reset. The Prologue will play again." : "Your account has been reset; the Prologue stays done.",
            "Please restart the Dashboard now, so it shows the fresh account.",
        };
    }

    public static bool IsAdmin(Accounts.Account a) =>
        a != null && ServerConfig.Current.ChatCommands.Admins.Any(x =>
            x == a.Suid.ToString() || string.Equals(x, a.Name, StringComparison.OrdinalIgnoreCase));

    private static List<string> AddCurrency(string kind, string[] w)
    {
        if (w.Length < 2 || !ulong.TryParse(w[1], out ulong n) || n == 0 || n > 100_000_000) return new() { $"Usage: /{kind} <amount>" };
        PlayerState.Mutate(p =>
        {
            if (kind == "gold") p.Gold += n; else if (kind == "skulls") p.Skulls += n; else p.Gibs += n;
        });
        var c = PlayerState.Current;
        return new() { $"+{n:N0} {kind}. Now: {c.Gold:N0} gold, {c.Skulls:N0} skulls, {c.Gibs:N0} gibs." };
    }

    private static List<string> GiveAll(string part)
    {
        bool all = part == "";
        string[] parts = { "heroes", "items", "skins", "vanity", "traps", "consumables", "currency" };
        if (!all && !parts.Contains(part)) return new() { $"Unknown part \"{part}\". Parts: {string.Join(", ", parts)}." };
        var said = new List<string>();
        var cfg = ServerConfig.Current.Progression;
        PlayerState.Mutate(p =>
        {
            int heroes = 0, items = 0, skins = 0, traps = 0, cons = 0, profile = 0;
            if (all || part == "heroes")
                foreach (var h in Progression.Heroes.Values)
                    if (!p.Owned.ContainsKey(h.Guid)) { p.Owned[h.Guid] = new PlayerState.OwnedItem { Count = 1, New = true }; heroes++; }
            var skinGuids = Progression.Vanity.Select(v => v.Item.Guid).ToHashSet();
            foreach (var d in Progression.Gated.Values)
            {
                bool isSkin = skinGuids.Contains(d.Guid);
                // Avatars, backgrounds, badges and titles ("vanity"); test items never.
                if (ProfileVanity.All.TryGetValue(d.Guid, out var pv) && pv.Kind != ProfileVanity.Kind.Achievement)
                {
                    if (pv.Kind == ProfileVanity.Kind.Hidden || !(all || part == "vanity")) continue;
                    if (!p.Owned.ContainsKey(d.Guid)) { p.Owned[d.Guid] = new PlayerState.OwnedItem { Count = 1, New = true }; profile++; }
                    continue;
                }
                if (d.IsTrap)
                {
                    if (!(all || part == "items" || part == "traps")) continue;
                    if (!p.Owned.TryGetValue(d.Guid, out var o)) { p.Owned[d.Guid] = o = new PlayerState.OwnedItem { New = true }; items++; }
                    if (all || part == "traps")
                    {
                        uint max = Progression.MaxStrength(d.Guid);
                        if (o.Strength < max) { o.Strength = max; traps++; }
                    }
                }
                else if (isSkin ? (all || part == "skins") : (all || part == "items"))
                {
                    ulong count = d.Type == eInventoryProtoType.Part ? Progression.PartCap(d.Guid) : 1UL;
                    if (!p.Owned.TryGetValue(d.Guid, out var o)) { p.Owned[d.Guid] = new PlayerState.OwnedItem { Count = count, New = true }; if (isSkin) skins++; else items++; }
                    else if (o.Count < count) o.Count = count;
                }
            }
            if (all || part == "items")
            {
                foreach (ulong t in Achievements.RewardTitles.Concat(Achievements.RewardItems)
                         .Concat(Consumables.All.Keys.Where(Consumables.SoldInfinite)))
                    if (!p.Owned.ContainsKey(t)) { p.Owned[t] = new PlayerState.OwnedItem { Count = 1, New = true }; items++; }
            }
            if (all || part == "consumables")
                foreach (var c in Consumables.All.Values.Where(c => !c.Infinite))
                    if (p.Consumables.GetValueOrDefault(c.Guid) < 99) { p.Consumables[c.Guid] = 99; cons++; }
            if (all || part == "currency") { p.Gold += 1_000_000; p.Skulls += 1_000_000; p.Gibs += 100_000; }
            if (heroes > 0) said.Add($"{heroes} heroes");
            if (items > 0) said.Add($"{items} items");
            if (skins > 0) said.Add($"{skins} skins and dyes");
            if (profile > 0) said.Add($"{profile} avatars, backgrounds, badges and titles");
            if (traps > 0) said.Add($"{traps} traps to max tier");
            if (cons > 0) said.Add($"{cons} consumables to 99");
            if (all || part == "currency") said.Add("1,000,000 gold and skulls, 100,000 gibs");
        });
        return new() { said.Count == 0 ? "You already have all of that." : "Given: " + string.Join(", ", said) + "." };
    }

    // An admin gives one avatar, background, badge or title (by name or number) to a player (or
    // themselves): for the community, staff and founder items nobody can earn.
    private static List<string> GiveVanity(Session s, string[] w)
    {
        if (w.Length < 2) return new() { "Usage: /givevanity <item name or number> [player name or number]" };
        ProfileVanity.Item item = ProfileVanity.Find(w[1]);
        if (item == null) return new() { $"No avatar, background, badge or title called \"{w[1]}\"." };
        if (item.Kind == ProfileVanity.Kind.Free) return new() { $"{item.Name} is free for everyone already." };
        Accounts.Account to = w.Length > 2 ? Accounts.Find(string.Join(' ', w[2..])) : s.Account;
        if (to == null) return new() { $"No account \"{string.Join(' ', w[2..])}\"." };
        bool had = Accounts.With(to, () =>
        {
            if (PlayerState.Current.Owned.ContainsKey(item.Guid)) return true;
            PlayerState.Mutate(p => p.Owned[item.Guid] = new PlayerState.OwnedItem { Count = 1, New = true });
            return false;
        });
        if (had) return new() { $"{to.Name} already has {item.Name}." };
        Log.Info($"{s.Account.Name} gave {item.Type} {item.Name} to {to.Name}");
        if (Accounts.IsOnline(to.Suid))
            Accounts.Push(to.Suid, Accounts.With(to, () => new PushPlayerInventoryUpdate
            {
                Items = GameData.CurrentInventory().Where(e => e.InventoryProtoGUID == item.Guid).ToList(),
            }));
        return new() { $"Gave {item.Type.ToLowerInvariant()} {item.Name} to {to.Name}." };
    }
}
