// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Profile vanity: avatars, backgrounds (backplates), badges and titles (RDBVanity in DataMap.xml).
// The game's data has no unlock rules for them (every SourceMask is 0; the original servers decided),
// so they are sorted by name:
//   Free         the starter and "Standard" avatars and backgrounds, and the old basic avatars
//   Chest        "Premium" and event (Summer, Winter, Wu Xing, holiday) items: Grand Vanity Chest
//   Achievement  titles that are achievement rewards (Achievements.cs)
//   Admin        community, staff and founder items: only an admin gives them (/givevanity)
//   Hidden       test and placeholder items
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class ProfileVanity
{
    public enum Kind { Free, Chest, Achievement, Admin, Hidden }
    public sealed record Item(ulong Guid, string Type, string Name, Kind Kind);

    public static Dictionary<ulong, Item> All { get; private set; } = new();

    static readonly string[] CommunityTitles = { "Contributor", "Discord", "Forum", "Guide", "RedPod", "Streamer" };

    public static Kind Classify(string type, string name, ulong guid)
    {
        if (Achievements.RewardTitles.Contains(guid)) return Kind.Achievement;
        string n = name ?? "";
        switch (type)
        {
            case "Title":
                if (n.StartsWith("Vanity_Test")) return Kind.Hidden;
                if (CommunityTitles.Any(c => n == "Vanity_Title_" + c)) return Kind.Admin;
                return Kind.Chest;   // Summer, holiday, Wu Xing / Jade titles
            case "Badge":
                return n.StartsWith("badge_") ? Kind.Hidden : Kind.Admin;   // founder, Robot employee, streaming
            case "Backplate":
                if (n.StartsWith("backplate_")) return Kind.Hidden;
                if (n == "Banner_Default" || n.StartsWith("Banner_Starter_") || n.StartsWith("Banner_Standard_")) return Kind.Free;
                if (n.StartsWith("Banner_Community_")) return Kind.Admin;
                return Kind.Chest;   // Premium, Winter, Wu Xing
            case "Avatar":
                if (n.StartsWith("avatar_") && guid < 102040) return Kind.Hidden;   // "Avatar 1/2/3" placeholders
                if (n.StartsWith("avatar_") || n.StartsWith("Avatar_Standard_")) return Kind.Free;
                return Kind.Chest;   // Premium, Summer, Winter, Wu Xing
            default:
                return Kind.Hidden;
        }
    }

    // Reads the items; every one that isn't free is added to the locked ("gated") items.
    public static void Load(XElement root, Dictionary<ulong, Progression.Droppable> gated)
    {
        var all = new Dictionary<ulong, Item>();
        foreach (XElement e in root.Element("Vanities")?.Elements("RDBVanity") ?? Enumerable.Empty<XElement>())
        {
            ulong guid = (ulong)e.Element("GUID");
            string type = (string)e.Element("VanityType") ?? "";
            // Avatars and backgrounds are named by IconName, titles by DisplayName (Vanity_Title_...).
            string name = new[] { (string)e.Element("IconName"), (string)e.Element("DisplayName"), (string)e.Element("ToolName") }
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? "";
            Kind k = Classify(type, name, guid);
            all[guid] = new Item(guid, type, name, k);
            if (k != Kind.Free)
                gated[guid] = new Progression.Droppable { Guid = guid, Name = name, Type = eInventoryProtoType.Vanity, SourceMask = 0 };
        }
        All = all;
        Log.Info("Profile vanity: " + string.Join(", ", all.Values.GroupBy(i => i.Kind).Select(g => $"{g.Count()} {g.Key.ToString().ToLowerInvariant()}")));
    }

    // Grand Vanity Chest: the profile items it can hold that this account doesn't own.
    public static List<Progression.Droppable> ChestPool() =>
        All.Values.Where(i => i.Kind == Kind.Chest && !PlayerState.Current.Owned.ContainsKey(i.Guid))
            .Select(i => Progression.Gated.TryGetValue(i.Guid, out var d) ? d : null).Where(d => d != null).ToList();

    // Whether the current account may show this item (0 = none chosen).
    public static bool MayUse(ulong guid) => guid == 0 || !All.ContainsKey(guid) || Progression.Owns(guid);

    // What an account already shows stays: items it has equipped become owned (the first time an
    // account loads with locked profile vanity, so nobody's nameplate breaks).
    public static void KeepEquipped()
    {
        var p = PlayerState.Current;
        var keep = new[] { p.Avatar, p.Background, p.Badge, p.Title }
            .Where(g => g != 0 && All.TryGetValue(g, out var i) && i.Kind != Kind.Hidden && !p.Owned.ContainsKey(g) && Progression.IsGated(g)).ToList();
        if (keep.Count == 0) return;
        PlayerState.Mutate(s => { foreach (ulong g in keep) s.Owned[g] = new PlayerState.OwnedItem { Count = 1 }; });
        Log.Info($"Kept the nameplate items already in use: {string.Join(", ", keep.Select(g => All[g].Name))}");
    }

    // Finds an item by GUID or name (case-insensitive; "Vanity_Title_" / "Avatar_Premium_" etc. optional).
    public static Item Find(string what)
    {
        if (ulong.TryParse(what, out ulong g)) return All.GetValueOrDefault(g);
        string w = what.Trim();
        return All.Values.FirstOrDefault(i => string.Equals(i.Name, w, StringComparison.OrdinalIgnoreCase))
            ?? All.Values.FirstOrDefault(i => i.Name.EndsWith("_" + w, StringComparison.OrdinalIgnoreCase));
    }
}
