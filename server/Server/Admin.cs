// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Moderation commands, shared by the server window and admins' chat commands:
//   online | kick <who> | ban <who> [reason] | unban <who> | banip <ip> | unbanip <ip> | bans
// <who> is an account number or name. A banned account is refused at login (and kicked now);
// a banned IP can't connect.
using System;
using NetworkProtocols;
using System.Collections.Generic;
using System.Linq;

namespace OMDU.Server;

public static class Admin
{
    public static readonly string[] Help =
    {
        "online                    who is connected (account, IP, lobby)",
        "kick <name or number>     disconnect a player",
        "ban <name or number> [reason]   ban an account (kicked now, refused at login)",
        "unban <name or number>",
        "banip <ip>  /  unbanip <ip>     refuse / allow connections from an IP",
        "bans                      list banned accounts and IPs",
        "skipprologue <name or number>   mark the Prologue and Survival tutorial done for a player",
        "unlockheroes <name or number>   unlock every hero for a player",
        "resetachievement <id> <name or number>   clear one achievement's progress for a player",
        "bots <yours> [theirs]   test: bot players in the next matches, on your team and the other Sabotage team (0 = off)",
        "autotest <runs>   test: the next match launch runs that many bot-only matches back to back (autotest stop)",
    };

    // Runs a moderation command; null if w[0] isn't one.
    public static List<string> Run(string[] w, string by)
    {
        string cmd = w[0].ToLowerInvariant();
        string who = w.Length > 1 ? w[1] : "";
        // Names can have spaces: the longest run of words that names an account (the rest is the reason).
        Accounts.Account named = null;
        int after = 2;
        for (int k = w.Length; k > 1 && named == null; k--)
            if (Accounts.Find(string.Join(' ', w[1..k])) is Accounts.Account f) { named = f; after = k; who = string.Join(' ', w[1..k]); }
        switch (cmd)
        {
            case "online":
            {
                var list = Accounts.OnlineSessions.OrderBy(x => x.Account?.Suid ?? 0).ToList();
                if (list.Count == 0) return new() { "Nobody is connected." };
                var lines = new List<string> { $"{list.Count} connected:" };
                foreach (Session s in list)
                    lines.Add($"  #{s.Account?.Suid} {s.Account?.Name}  {Net.V4(s.Connection.RemoteAddress)}" +
                              (s.Lobby != null ? $"  lobby {s.Lobby.Id}{(s.Lobby.InGame ? " (in a match)" : "")}" : ""));
                return lines;
            }
            case "kick":
            {
                if (named is not Accounts.Account a) return new() { NoSuch(who) };
                return new() { Accounts.Kick(a, $"kicked by {by}") ? $"{a.Name} was disconnected." : $"{a.Name} is not online." };
            }
            case "ban":
            {
                if (named is not Accounts.Account a) return new() { NoSuch(who) };
                if (ChatCommands.IsAdmin(a)) return new() { $"{a.Name} is an admin; remove them from ChatCommands.Admins first." };
                string reason = w.Length > after ? string.Join(' ', w.Skip(after)) : "";
                Accounts.SetBanned(a, true, reason);
                Log.Info($"{a.Name} banned by {by}{(reason != "" ? $": {reason}" : "")}");
                return new() { $"{a.Name} is banned." };
            }
            case "unban":
            {
                if (named is not Accounts.Account a) return new() { NoSuch(who) };
                Accounts.SetBanned(a, false);
                Log.Info($"{a.Name} unbanned by {by}");
                return new() { $"{a.Name} is no longer banned." };
            }
            case "banip":
            case "unbanip":
            {
                bool ban = cmd == "banip";
                if (ban && System.Net.IPAddress.TryParse(who, out var ip) && System.Net.IPAddress.IsLoopback(ip))
                    return new() { "That's this PC; not banning it." };
                if (!Accounts.SetIpBanned(who, ban)) return new() { $"\"{who}\" is not an IP address." };
                Log.Info($"IP {who} {(ban ? "banned" : "unbanned")} by {by}");
                return new() { ban ? $"Connections from {who} are refused." : $"{who} may connect again." };
            }
            case "skipprologue":
            {
                if (named is not Accounts.Account a) return new() { NoSuch(who) };
                bool done = Accounts.With(a, () =>
                {
                    bool before = Handlers.PrologueDone();
                    Handlers.SkipPrologue(force: true);
                    return before;
                });
                if (done) return new() { $"{a.Name} has already finished the Prologue." };
                Log.Info($"Prologue skipped for {a.Name} by {by}");
                // Online: their Prologue page and home page update now.
                if (Accounts.IsOnline(a.Suid)) Accounts.Push(a.Suid, Accounts.With(a, Handlers.CampaignProgress));
                return new() { $"{a.Name} skips the Prologue{(Accounts.IsOnline(a.Suid) ? "" : " (from their next login)")}." };
            }
            case "unlockheroes":
            {
                if (named is not Accounts.Account a) return new() { NoSuch(who) };
                int added = Accounts.With(a, () =>
                {
                    int n = 0;
                    PlayerState.Mutate(p =>
                    {
                        foreach (var h in Progression.Heroes.Values)
                            if (!p.Owned.ContainsKey(h.Guid)) { p.Owned[h.Guid] = new PlayerState.OwnedItem { Count = 1 }; n++; }
                        p.HeroesInitialized = true;
                    });
                    return n;
                });
                Log.Info($"All heroes unlocked for {a.Name} by {by} ({added} new)");
                if (added == 0) return new() { $"{a.Name} already has every hero." };
                return new() { $"{a.Name} now has all {Progression.Heroes.Count} heroes ({added} new). Restart the Dashboard to see them." };
            }
            case "autotest":
            {
                if (w.Length > 1 && w[1].Equals("stop", StringComparison.OrdinalIgnoreCase)) { Dedicated.AutoTestStop = true; Dedicated.AutoTestRuns = 0; return new() { "Autotest: stops after the current run." }; }
                if (!int.TryParse(w.Length > 1 ? w[1] : "", out int runs) || runs < 1 || runs > 50) return new() { "Use: autotest <runs 1-50> [Sabotage map, e.g. BanquetHall] (or autotest stop)" };
                if (w.Length > 2)
                {
                    // straight from here: a Sabotage match on that map, the first account's loadout for the bots
                    if (!ServerConfig.Current.DedicatedMatches || !ServerConfig.Current.DedicatedSabotage) return new() { "Autotest needs match servers: set DedicatedMatches and DedicatedSabotage in config.json." };
                    if (GameLaunch.TestBots + GameLaunch.TestBotsTheirs == 0) return new() { "Set the bots first: bots <team 1> <team 2> [difficulty]." };
                    string want = string.Join("", w[2..]).Replace(" ", "");
                    static string Bare(string n) => (n ?? "").Replace(".umap", "", StringComparison.OrdinalIgnoreCase).Replace("PvE_", "", StringComparison.OrdinalIgnoreCase).Replace(" ", "").Replace("_", "");
                    GameMap map = GameData.Maps.FirstOrDefault(x => GameData.IsSabotageMap(x.MapID) &&
                        (Bare(x.MapName).Equals(Bare(want), StringComparison.OrdinalIgnoreCase) || Bare(x.MapDisplayName).Equals(Bare(want), StringComparison.OrdinalIgnoreCase)));
                    if (map == null) return new() { $"No Sabotage map \"{want}\". Sabotage maps: " + string.Join(", ", GameData.Maps.Where(x => GameData.IsSabotageMap(x.MapID)).Select(x => Bare(x.MapName))) };
                    string err = Dedicated.AutoTestDirect(map, runs);
                    if (err != null) return new() { "Autotest: " + err };
                    return new() { $"Autotest: {runs} bot-only match(es) on {map.MapName}, starting now. Each run's result shows here; logs in server\\logs\\autotest." };
                }
                if (!ServerConfig.Current.DedicatedMatches) return new() { "Autotest needs match servers: set DedicatedMatches (and DedicatedSabotage for Sabotage) in config.json." };
                if (GameLaunch.TestBots + GameLaunch.TestBotsTheirs == 0) return new() { "Set the bots first: bots <team 1> <team 2> [difficulty]." };
                Dedicated.AutoTestRuns = runs;
                Log.Info($"Autotest: the next launch runs {runs} bot-only match(es), by {by}");
                return new() { $"The next match you start (pick the map, ready up) runs {runs} bot-only match(es) back to back instead; nobody joins. Results in the server window and server\\logs\\autotest." };
            }
            case "bots":
            {
                int theirs = 0, skill = GameLaunch.BotDifficulty;
                if (!int.TryParse(w.Length > 1 ? w[1] : "", out int n) || n < 0 || n > 4 || (w.Length > 2 && (!int.TryParse(w[2], out theirs) || theirs < 0 || theirs > 4))
                    || (w.Length > 3 && (!int.TryParse(w[3], out skill) || skill < 0 || skill > 9)))
                    return new() { "Use: bots <your team> [other Sabotage team] [difficulty 0-9], 0-4 bots each (bots 0 = off)" };
                GameLaunch.TestBots = n; GameLaunch.TestBotsTheirs = theirs; GameLaunch.BotDifficulty = skill;
                Log.Info($"Test bots set to {n} + {theirs}, difficulty {skill}, by {by}");
                return new() { n + theirs == 0 ? "No test bots in the next matches."
                    : $"The next matches get {n} test bot(s) on your team" + (theirs > 0 ? $" and {theirs} on the other Sabotage team" : "") + $", difficulty {skill}." };
            }
            case "resetachievement":
            {
                // resetachievement <id> <who>: the id first, then the account
                if (w.Length < 3 || !ulong.TryParse(w[1], out ulong id)) return new() { "Use: resetachievement <id> <name or number>" };
                Accounts.Account acc = Accounts.Find(string.Join(' ', w[2..]));
                if (acc == null) return new() { NoSuch(string.Join(' ', w[2..])) };
                bool had = Accounts.With(acc, () =>
                {
                    bool was = false;
                    PlayerState.Mutate(p => { was = p.AchievementsDone.Remove(id) | p.AchievementProgress.Remove(id); });
                    return was;
                });
                Log.Info($"Achievement {id} reset for {acc.Name} by {by}");
                return new() { had ? $"Achievement {id} cleared for {acc.Name} (restart the Dashboard to see it)." : $"{acc.Name} had no progress on achievement {id}." };
            }
            case "bans":
            {
                var (accounts, ips) = Accounts.Bans();
                var lines = new List<string>();
                lines.Add(accounts.Count == 0 ? "No banned accounts." : "Banned accounts:");
                lines.AddRange(accounts.Select(a => $"  #{a.Suid} {a.Name}{(a.BanReason != "" ? $"  ({a.BanReason})" : "")}"));
                lines.Add(ips.Count == 0 ? "No banned IPs." : "Banned IPs: " + string.Join(", ", ips));
                return lines;
            }
            default:
                return null;
        }
    }

    static string NoSuch(string who) => who == "" ? "Say who: an account number or name." : $"No account \"{who}\". Type \"online\" or \"accounts\".";
}
