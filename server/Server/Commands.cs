// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OMDU.Server;

// Commands typed into the server window. Kept small: things that can't be done from the Dashboard.
public static class Commands
{
    public static void Start()
    {
        if (Console.IsInputRedirected) return;
        ConsoleLine.Install();
        Log.Info("Type \"help\" in this window for server commands.");
        Task.Run(() =>
        {
            while (true)
            {
                string line = ConsoleLine.ReadLine();
                if (line == null) return;
                try { Run(line.Trim()); }
                catch (Exception e) { Log.Error($"Command failed: {e.Message}"); }
            }
        });
    }

    private static void Run(string line)
    {
        if (line.Length == 0) return;
        string[] w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (Admin.Run(w, "the server window") is List<string> answer) { foreach (string a in answer) Log.Info(a); return; }
        if (w[0].Equals("sabotage", StringComparison.OrdinalIgnoreCase)) w = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        switch (w[0].ToLowerInvariant())
        {
            case "help":
                Log.Info("Commands:");
                foreach (string h in Admin.Help) Log.Info("  " + h);
                Log.Info("  accounts                         list the accounts on this server");
                Log.Info("  sabotage reset <account name>    clear that account's Sabotage rating (unranked again)");
                Log.Info("  sabotage reset all               the same for every account");
                return;
            case "accounts":
                foreach (var a in Accounts.All())
                    Log.Info($"  {a.Name}  (Sabotage rating {Sabotage.RankName(Accounts.With(a, () => PlayerState.Current.SabotageMmr))})");
                return;
            case "sabotage" when w.Length == 3 && w[1].Equals("reset", StringComparison.OrdinalIgnoreCase):
                var who = w[2].Equals("all", StringComparison.OrdinalIgnoreCase) ? Accounts.All()
                        : Accounts.ByName(w[2]) is Accounts.Account one ? new List<Accounts.Account> { one } : new List<Accounts.Account>();
                if (who.Count == 0) { Log.Warn($"No account named \"{w[2]}\". Type \"accounts\" to list them."); return; }
                foreach (var a in who)
                {
                    Accounts.With(a, () =>
                    {
                        PlayerState.Mutate(p => { p.SabotageMmr = -1; p.SabotageGames = 0; p.SabotageWins = 0; });
                        return 0;
                    });
                    if (Accounts.IsOnline(a.Suid)) Accounts.Push(a.Suid, Accounts.With(a, Sabotage.MmrPush));
                    Log.Info($"Sabotage rating of {a.Name} reset (unranked). Achievements already earned are kept.");
                }
                return;
            default:
                Log.Warn($"Unknown command \"{line}\". Type \"help\".");
                return;
        }
    }
}
