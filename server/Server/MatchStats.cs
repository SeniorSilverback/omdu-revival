// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// The in-match counters our hook prints at the end of a match (GETALL on the player's
// RPlayerReplicationInfo and the game's WaveCount), as sent by the launcher: "Kills:12,MinionKills:300".
// Names are the game's own property names, e.g. MinionKills, TrapKills, MobDamageDealt, BestCombo,
// PrimaryAbilityUseCount, HealingDone, WaveCount.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OMDU.Server;

public sealed class MatchStats
{
    public Dictionary<string, double> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Count => Values.Count;

    // A copy of baseStats with every value of top replacing it.
    public static MatchStats Overlay(MatchStats baseStats, MatchStats top)
    {
        var m = new MatchStats();
        if (baseStats != null) foreach (var (k, v) in baseStats.Values) m.Values[k] = v;
        if (top != null) foreach (var (k, v) in top.Values) m.Values[k] = v;
        return m;
    }

    public static MatchStats Parse(string s)
    {
        var m = new MatchStats();
        foreach (string part in (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int c = part.IndexOf(':');
            if (c > 0 && double.TryParse(part[(c + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                m.Values[part[..c]] = v;
        }
        return m;
    }

    public bool Has(string k) => Values.ContainsKey(k);
    public double Get(string k) => Values.TryGetValue(k, out double v) ? v : 0;
    public uint U(string k) => (uint)Math.Max(0, Math.Round(Get(k)));

    public override string ToString() => string.Join(", ", Values.Select(kv => $"{kv.Key} {kv.Value:0.##}"));
}
