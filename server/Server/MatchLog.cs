// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Reads the end of a match from a game server's own log (dedicated matches): the result and the
// stats of every player. A C# copy of what SpitfireOMDU.exe reads from the host's log
// (read_stats_block / game_result in launcher/SpitfireOMDU.c): the GameEnded summary the game
// prints, and the OMDU-STATS block (GETALL of the player and game objects) our hook adds.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace OMDU.Server;

public sealed class MatchLog
{
    public string Result = "unknown";            // "win" / "loss" (team 1) / "unknown"
    public int RiftLeft = -1, RiftStart = -1;
    public uint Seconds, WaveSeconds;
    public MatchStats Game = new();               // the game's own values (score, waves, ...)
    public List<Player> Players = new();

    public sealed class Player
    {
        public string Object = "", Name = "", Suid = "";
        public MatchStats Stats = new();
        public int Uses0, Uses1;                  // consumable slots 25 and 26
        public uint Coin, Traps;                  // from the player's GameEnded summary
    }

    // Whether the end-of-match stats are in the log yet (the hook writes and flushes them when the
    // match ends).
    public static bool HasEndStats(string text)
    {
        int end = text.LastIndexOf("::GameEnded()", StringComparison.Ordinal);
        return end >= 0 && text.IndexOf("OMDU-STATS-END", end, StringComparison.Ordinal) >= 0;
    }

    // The player of a lobby member: by account number, else by name. Copies of the other team's
    // players (Sabotage) have neither.
    public Player Find(ulong suid, string name) =>
        Players.FirstOrDefault(p => p.Suid == suid.ToString(CultureInfo.InvariantCulture))
        ?? (Players.Any(p => p.Suid != "") ? null : Players.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)));

    // The stats a player's result is made of: the game's values, then the player's own.
    public MatchStats StatsOf(Player p)
    {
        if (p == null) return MatchStats.Overlay(Game, new MatchStats());
        var own = new MatchStats();
        foreach (var (k, v) in p.Stats.Values) own.Values[k] = v;
        own.Values["ConsumableUses0"] = p.Uses0;
        own.Values["ConsumableUses1"] = p.Uses1;
        return MatchStats.Overlay(Game, own);
    }

    static readonly string[] DebuffNames = { "Stun", "Slow", "DOT", "TrapDisable", "Mesmerize", "Root", "Knockback", "Armor", "Damage", "Ability", "Frozen", "Burning" };
    // The hook's other per-player counters: "OMDU-STAT <player>|<key> = n" (Pickup_<class>, PickupArch_<archetype>).
    static readonly Regex StatLine = new(@"OMDU-STAT (RPlayerReplicationInfo_\d+)\|([\w.]+) = (\d+)", RegexOptions.Compiled);
    static readonly Regex KillLine = new(@"OMDU-KILL (RPlayerReplicationInfo_\d+)\|([\w.]*)\|([\w.-]*)\|([\w.]*)\|([\w.]*)\|([\w.-]*)(?:\|(-?\d+))?(?:\|([\w.-]*))? = (\d+)", RegexOptions.Compiled);
    static readonly Regex Getall = new(@"\d+\) \S+ (\S+) = (.*?)\r?$", RegexOptions.Compiled);
    static readonly Regex Hero = new(@":PersistentLevel\.(RPawnPlayer_\d+)\.(\w+) =(.*?)\r?$", RegexOptions.Compiled);

    static double? Number(string v) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    // "[0084.20] ..." -> 84.2
    static double LineTime(string line)
    {
        if (!line.StartsWith('[')) return -1;
        int e = line.IndexOf(']');
        return e > 1 && double.TryParse(line[1..e], NumberStyles.Float, CultureInfo.InvariantCulture, out double t) ? t : -1;
    }

    public static MatchLog Parse(string text)
    {
        var r = new MatchLog();
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        int ended = Array.FindLastIndex(lines, l => l.Contains("::GameEnded()"));
        if (ended < 0) return r;

        // ---- the GameEnded summary
        int team1 = -1;
        for (int i = ended; i < lines.Length; i++)
        {
            string l = lines[i];
            if (l.Contains("OMDU-STATS-BEGIN")) break;
            int at;
            if ((at = l.IndexOf("Total game time=", StringComparison.Ordinal)) >= 0)
            {
                string[] hms = l[(at + 16)..].Trim().Split(':');
                if (hms.Length == 3 && hms.All(x => uint.TryParse(x, out _)))
                    r.Seconds = uint.Parse(hms[0]) * 3600 + uint.Parse(hms[1]) * 60 + uint.Parse(hms[2]);
            }
            else if (l.EndsWith("ScriptLog: Team 1")) team1 = 1;
            else if (l.EndsWith("ScriptLog: Team 2")) team1 = 2;
            else if ((at = l.IndexOf("# of rift points remaining:", StringComparison.Ordinal)) >= 0 && int.TryParse(l[(at + 27)..].Trim(), out int left))
            {
                // Team 2 is never attacked in Survival: its rift points are the starting amount.
                if (team1 == 1 && r.RiftLeft < 0) r.RiftLeft = left;
                else if (team1 == 2 && r.RiftStart < 0) r.RiftStart = left;
            }
        }
        if (r.RiftLeft >= 0) r.Result = r.RiftLeft > 0 ? "win" : "loss";

        // Time from the first wave (when its drops are "picked"), as the game rates it.
        int first = Array.FindIndex(lines, l => l.Contains(" picked ("));
        if (first >= 0 && first < ended)
        {
            double t0 = LineTime(lines[first]), t1 = LineTime(lines[ended]);
            if (t0 >= 0 && t1 > t0) r.WaveSeconds = (uint)(t1 - t0);
        }

        // ---- the stats block: players (RPlayerReplicationInfo_N) and the game (RGameReplicationInfo_N)
        int begin = Array.FindLastIndex(lines, l => l.Contains("OMDU-STATS-BEGIN"));
        int stop = begin >= 0 ? Array.FindIndex(lines, begin, l => l.Contains("OMDU-STATS-END")) : -1;
        if (stop < 0) stop = lines.Length;
        var byObject = new Dictionary<string, Player>();
        var tasks = new Dictionary<string, (string Name, int Index, double Value)>();
        for (int i = Math.Max(begin, 0); begin >= 0 && i < stop; i++)
        {
            Match m = Getall.Match(lines[i]);
            if (!m.Success) continue;
            string path = m.Groups[1].Value, value = m.Groups[2].Value.Trim();
            int dot = path.LastIndexOf('.');
            if (dot <= 0) continue;
            string prop = path[(dot + 1)..], obj = path[..dot];
            obj = obj[(Math.Max(obj.LastIndexOf('.'), obj.LastIndexOf(':')) + 1)..];
            if (obj.StartsWith("RPlayerReplicationInfo_", StringComparison.Ordinal))
            {
                if (!byObject.TryGetValue(obj, out Player p)) { byObject[obj] = p = new Player { Object = obj }; r.Players.Add(p); }
                if (prop == "PlayerName") p.Name = value;
                else if (prop == "AccountSUID") p.Suid = value;
                else if (Number(value) is double d) p.Stats.Values[prop] = d;
            }
            else if (obj.StartsWith("RGameReplicationInfo_", StringComparison.Ordinal) && Number(value) is double g)
                r.Game.Values[prop] = g;
            else if (obj.StartsWith("RTaskActive_", StringComparison.Ordinal))
            {
                if (!tasks.TryGetValue(obj, out var t)) t = (Name: "", Index: -1, Value: 0.0);
                if (prop == "TaskProto" && Regex.Match(value, @"feattasks\.(\w+)") is { Success: true } tm) t.Name = tm.Groups[1].Value;
                else if (prop == "PlayerIndex" && int.TryParse(value, out int ti)) t.Index = ti;
                else if (prop == "CurrentValue" && Number(value) is double tv) t.Value = tv;
                tasks[obj] = t;
            }
        }

        // ---- the game's achievement counters (FeatTasks): each RTaskActive belongs to the player
        // with its PlayerIndex; kept as Task_<template name>.
        foreach (var (name, index, value) in tasks.Values)
        {
            if (name == "" || index < 0 || value <= 0) continue;
            Player tp = r.Players.FirstOrDefault(x => x.Stats.Values.TryGetValue("PlayerIndex", out double pi) && (int)pi == index);
            if (tp == null) continue;
            string key = "Task_" + name;
            tp.Stats.Values[key] = tp.Stats.Values.GetValueOrDefault(key) + value;
        }

        // ---- kills (the hook's tally): "OMDU-KILL <player>|<enemy>|<enemyArch>|<damage>|<source>|<sourceArch> = n".
        // Kept with the player's stats as Kill_<enemy class>, KillArch_<archetype>, KillDmg_<damage type>,
        // KillBy_<source class>, KillByArch_<source archetype> and KillSt_<debuff> (achievements match on these).
        for (int i = Math.Max(begin, 0); begin >= 0 && i < stop; i++)
        {
            Match st = StatLine.Match(lines[i]);
            if (st.Success)
            {
                if (!byObject.TryGetValue(st.Groups[1].Value, out Player sp)) { byObject[st.Groups[1].Value] = sp = new Player { Object = st.Groups[1].Value }; r.Players.Add(sp); }
                string sk = st.Groups[2].Value;
                double sv = double.Parse(st.Groups[3].Value, CultureInfo.InvariantCulture);
                sp.Stats.Values[sk] = sp.Stats.Values.GetValueOrDefault(sk) + sv;
                if (sk == "UnchainedSeconds") sp.Stats.Values["UnchainedMinutes"] = sp.Stats.Values.GetValueOrDefault("UnchainedMinutes") + sv / 60;
                if (sk == "StealthSeconds") sp.Stats.Values["StealthMinutes"] = sp.Stats.Values.GetValueOrDefault("StealthMinutes") + sv / 60;
                continue;
            }
            Match k = KillLine.Match(lines[i]);
            if (!k.Success) continue;
            string obj = k.Groups[1].Value;
            if (!byObject.TryGetValue(obj, out Player p)) { byObject[obj] = p = new Player { Object = obj }; r.Players.Add(p); }
            double n = double.Parse(k.Groups[9].Value, CultureInfo.InvariantCulture);
            void Add(string prefix, string v)
            {
                if (v.Length == 0 || v == "-" || v == "None") return;
                string key = prefix + v;
                p.Stats.Values[key] = p.Stats.Values.GetValueOrDefault(key) + n;
            }
            Add("Kill_", k.Groups[2].Value); Add("KillArch_", k.Groups[3].Value); Add("KillDmg_", k.Groups[4].Value);
            Add("KillBy_", k.Groups[5].Value); Add("KillByArch_", k.Groups[6].Value);
            // Which item and fire mode dealt the killing hit (Weapon_Bionka_m1 = Bionka's right click).
            if (k.Groups[8].Success && k.Groups[8].Value is string with && with != "" && with != "-") { Add("KillWith_", with); Add("KillWith_", with + "_on_" + k.Groups[2].Value); }
            // No item: the hero's passive or something else of theirs (Smolder's From the Ashes), by who dealt it.
            else if (k.Groups[8].Success && k.Groups[8].Value == "-" && k.Groups[6].Value is string by && by != "-" && by != "") Add("KillWith_None_by_", by);
            // The enemy's debuffs when it died (the game's debuff bits): KillSt_Stun, KillSt_Frozen, ...
            if (k.Groups[7].Success && int.TryParse(k.Groups[7].Value, out int deb) && deb > 0)
                for (int b = 0; b < DebuffNames.Length; b++)
                    if ((deb & (1 << b)) != 0) Add("KillSt_", DebuffNames[b]);
        }

        // ---- consumables: each hero's use counters (slots 25 and 26, low byte), from every dump
        // (a respawn makes a new hero with fresh counters); each hero counted once, at its largest.
        var heroes = new Dictionary<string, (string Pri, int U0, int U1)>();
        for (int i = 0; i < lines.Length; i++)
        {
            Match h = Hero.Match(lines[i]);
            if (!h.Success) continue;
            string hero = h.Groups[1].Value;
            var cur = heroes.TryGetValue(hero, out var had) ? had : (Pri: "", U0: 0, U1: 0);
            if (h.Groups[2].Value == "PlayerReplicationInfo")
            {
                Match pri = Regex.Match(h.Groups[3].Value, @"RPlayerReplicationInfo_\d+");
                if (pri.Success) cur.Pri = pri.Value;
            }
            else if (h.Groups[2].Value == "UseableState")
            {
                for (int j = i + 1; j < lines.Length; j++)
                {
                    Match a = Regex.Match(lines[j], @"\t(\d+): (-?\d+)");
                    if (!a.Success) break;
                    int idx = int.Parse(a.Groups[1].Value);
                    int v = (int)(long.Parse(a.Groups[2].Value) & 0xff);
                    if (idx == 25 && v > cur.U0) cur.U0 = v;
                    if (idx == 26 && v > cur.U1) cur.U1 = v;
                }
            }
            heroes[hero] = cur;
        }
        Player host = r.Players.FirstOrDefault(p => p.Suid != "") ?? r.Players.FirstOrDefault();
        foreach (var (_, (pri, u0, u1)) in heroes)
        {
            Player p = (pri != "" && byObject.TryGetValue(pri, out Player owner)) ? owner : host;
            if (p == null) break;
            p.Uses0 += u0; p.Uses1 += u1;
        }

        // ---- Sabotage cards played: "<name> used Kobolds_Small.Kobolds_Small", then
        // "Adding head to head usage for ..." marks it as a Sabotage card. Stat Used_<card>.
        for (int i = 0; i + 1 < lines.Length; i++)
        {
            int u = lines[i].IndexOf(" used ", StringComparison.Ordinal);
            if (u < 0 || !lines[i + 1].Contains("Adding head to head usage")) continue;
            int lg = lines[i].IndexOf("Log: ", StringComparison.Ordinal);
            if (lg < 0 || lg + 5 > u) continue;
            string name = lines[i][(lg + 5)..u];
            string card = lines[i][(u + 6)..].Trim();
            card = card[(card.LastIndexOf('.') + 1)..].ToLowerInvariant();
            if (card.Length == 0 || !card.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
            Player p = r.Players.FirstOrDefault(x => x.Name == name);
            if (p != null) p.Stats.Values["Used_" + card] = p.Stats.Get("Used_" + card) + 1;
        }

        // ---- each player's own summary after the teams': "<name>:", "Trap currency earned so far: N",
        // "Traps built: N"
        for (int i = ended; i + 1 < lines.Length; i++)
        {
            if (lines[i].Contains("OMDU-STATS-BEGIN")) break;
            int sl = lines[i].IndexOf("ScriptLog: ", StringComparison.Ordinal);
            if (sl < 0 || !lines[i].TrimEnd().EndsWith(':') || !lines[i + 1].Contains("Trap currency earned so far:")) continue;
            string name = lines[i][(sl + 11)..].TrimEnd().TrimEnd(':');
            Player p = r.Players.FirstOrDefault(x => x.Name == name);
            if (p == null) continue;
            uint.TryParse(lines[i + 1][(lines[i + 1].IndexOf(':', lines[i + 1].IndexOf("so far", StringComparison.Ordinal)) + 1)..].Trim(), out p.Coin);
            if (i + 2 < lines.Length && lines[i + 2].Contains("Traps built:"))
                uint.TryParse(lines[i + 2][(lines[i + 2].LastIndexOf(':') + 1)..].Trim(), out p.Traps);
        }
        return r;
    }
}
