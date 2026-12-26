// Game content: the item list (read from the game's own DataMap.xml) and the map lineup
// (Data/battlegrounds.json, reconstructed by Project Rechained).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class GameData
{
    public static List<InventoryEntry> Inventory { get; private set; } = new();

    // How each Dashboard item is named inside the game (for the loadout in DefaultCharacterData.ini).
    public enum ItemKind { Hero, Gear, Trap, Trait, Guardian, Consumable, Part, Other }
    public sealed class ItemInfo
    {
        public ulong Guid;
        public ItemKind Kind;
        public string Name = "";           // display name, for logs
        public string Template = "";       // e.g. SpitfireGame.RItemTrapArcaneOrb, Pawn_GuardianBear.Placeable_Bear
        public string WeaponTemplate = ""; // heroes: PawnWeapon_X.Weapon_X
        public string BonusTemplate = "";  // traits: the weaver bonus trait for a matching slot
        public char TraitType;             // traits: A (green), B (blue), C (yellow)
        public int UsageLimit;             // consumables
    }
    public static Dictionary<ulong, ItemInfo> Items { get; private set; } = new();
    public static Dictionary<ulong, string> SkinClasses { get; private set; } = new();   // skin GUID -> SpitfireGame.RPlayerSkinX000
    public static Dictionary<ulong, int> DyeIndex { get; private set; } = new();         // heroic dye GUID -> HeroicDyeIdx

    // "PawnWeapon_Cygnus.Pawn_cygnus.MenuName" -> "PawnWeapon_Cygnus.Pawn_cygnus" (an object in a package)
    // "RItemTrapArcaneOrb.ItemName"            -> "SpitfireGame.RItemTrapArcaneOrb" (a script class)
    private static string TemplateFromKey(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        string[] p = key.Split('.');
        if (p.Length == 2 && p[0].StartsWith("R")) return "SpitfireGame." + p[0];
        if (p.Length >= 3) return string.Join(".", p[..^1]);   // e.g. Trait.Upgrades.Big_Brother
        return "";
    }
    public static HashSet<ulong> TrapGear { get; private set; } = new();

    // Trap strengths 1-6 (shown as Tiers 2-7). Part slots open at tiers 2, 4 and 6 (a tier listed with SlotAvailable
    // opens the next slot one tier later, see RDBDashboardConfigs.GetTierForSlotUnlock).
    public const uint MaxTrapStrength = 6;   // shown as Tier 7, the highest the game has art for
    public static List<TrapTier> TrapTiers() =>
        Enumerable.Range(1, (int)MaxTrapStrength).Select(t => new TrapTier
        {
            Strength = (uint)t,
            SlotAvailable = t == 1 || t == 3 || t == 5,
        }).ToList();

    // The full inventory with each trap's currently inserted parts.
    // Unowned heroic dyes are left out: the Dashboard's dye picker treats any dye in the inventory
    // list as unlocked (it doesn't look at DoesOwn), so the original server only sent owned ones.
    public static List<InventoryEntry> CurrentInventory() => Inventory.Select(WithCurrentSlots).Select(Progression.Apply).Select(Consumables.Apply)
        .Where(e => e.InventoryProtoType != eInventoryProtoType.HeroicDye || e.DoesOwn).ToList();

    // Difficulty tier (1-4) of a Survival map, 0 for anything else.
    // The difficulty tier of a Survival map (0 for anything else). TierOf also covers Endless maps.
    public static uint BucketOf(ulong mapId) =>
        (uint)(Buckets.FirstOrDefault(b => b.GameMaps.Contains(mapId) && FindMap(mapId)?.GameType == eMapGameType.MapGameType_Survival)?.BucketID ?? 0);
    public static uint TierOf(ulong mapId) =>
        (uint)(Buckets.FirstOrDefault(b => b.GameMaps.Contains(mapId) && FindMap(mapId)?.GameType is eMapGameType.MapGameType_Survival or eMapGameType.MapGameType_Rift)?.BucketID ?? 0);

    public static InventoryEntry WithCurrentSlots(InventoryEntry e)
    {
        if (!e.IsUpgradable) return e;
        return new InventoryEntry
        {
            InventoryProtoGUID = e.InventoryProtoGUID, InventoryProtoType = e.InventoryProtoType, Count = e.Count,
            DoesOwn = e.DoesOwn, AlwaysOwned = e.AlwaysOwned, IsBanned = e.IsBanned, NewItem = e.NewItem,
            IsUpgradable = true, Strength = e.Strength, Slots = PlayerState.SlotsFor(e.InventoryProtoGUID),
        };
    }
    public static List<GameMap> Maps { get; private set; } = new();
    public static List<PacketBattlegroundBucket> Buckets { get; private set; } = new();

    // Map IDs we hand out. Survival/Endless IDs are ours; 444048 is the Survival tutorial,
    // which the Dashboard has hardcoded. 1-6 are the Prologue missions from the campaign data.
    private const uint SurvivalIdBase = 10000;
    private const uint EndlessIdBase = 20000;
    private const uint SabotageIdBase = 40000;   // 30000s are the weekly challenges
    public const uint SurvivalTutorialMapId = 444048;

    // DataMap.xml section -> how the Dashboard expects ownership to be reported.
    // Traps are owned through Gear items (RDBItem.LinkedGUID points at the trap).
    private static readonly (string Section, string Element, eInventoryProtoType Type)[] Sections =
    {
        ("PlayerCharacters", "RDBHero", eInventoryProtoType.PlayerCharacter),
        ("Gear", "RDBItem", eInventoryProtoType.Gear),
        ("Waves", "RDBWave", eInventoryProtoType.Wave),
        ("Bosses", "RDBBoss", eInventoryProtoType.Boss),
        ("Guardians", "RDBGuardian", eInventoryProtoType.Guardian),
        ("Weavers", "RDBWeaver", eInventoryProtoType.Weaver),
        ("Skins", "RDBSkin", eInventoryProtoType.Skin),
        ("Traits", "RDBTrait", eInventoryProtoType.Trait),
        ("Consumables", "RDBConsumable", eInventoryProtoType.Consumable),
        ("Parts", "RDBPart", eInventoryProtoType.Part),
        ("HeroicDyes", "RDBHeroicDye", eInventoryProtoType.HeroicDye),
        ("UnlockItems", "RDBUnlockItem", eInventoryProtoType.UnlockItem),
        ("Vanities", "RDBVanity", eInventoryProtoType.Vanity),
    };

    // Map file -> artwork name in the Dashboard (MapImages/<name>_camp_med, <name>_camp_sm).
    private static readonly Dictionary<string, string> Splash = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PvE_2Lane"] = "twolane", ["PvE_ASN_CastleGates"] = "castlegates", ["PvE_ASN_NightMarket"] = "midnightmarket",
        ["PvE_ASN_WaterGarden"] = "watergarden", ["PvE_AcademyCanals"] = "academycanals", ["PvE_AcademyDungeon"] = "academydungeon",
        ["PvE_AcademyLibrary"] = "academylibrary", ["PvE_AcademyTemple"] = "academytemple", ["PvE_Avalanche"] = "avalanche",
        ["PvE_BanquetHall"] = "banquethall", ["PvE_Baths"] = "baths", ["PvE_Corridors"] = "corridors",
        ["PvE_CrogonKeep"] = "crogons_keep", ["PvE_Flushed"] = "flushed", ["PvE_FrostBite"] = "frostbite", ["PvE_Gap"] = "gap",
        ["PvE_Highlands"] = "highlands", ["PvE_Mausoleum"] = "rifttemple4door", ["PvE_OneWay"] = "oneway",
        ["PvE_OrcVil_Temple"] = "orc_temple", ["PvE_Orcatraz"] = "orcatraz", ["PvE_RestrictedSection"] = "restrictedsection",
        ["PvE_SUR_JungleTribe"] = "jungle", ["PvE_SUR_NorthernClans"] = "besieged", ["PvE_SUR_Pirates"] = "pirates",
        ["PvE_Sewers"] = "sewers", ["PvE_SharkIsle"] = "shark_island", ["PvE_Surrounded"] = "surrounded",
        ["PvE_TheWall"] = "thewall", ["PvE_ThroneRoom"] = "throneroom", ["PvE_Towering"] = "towering",
        ["PvE_TrainingGrounds"] = "traininggrounds",
    };

    private sealed record Battleground(string mode, int id, string name, string umap, int startingCoin, int trapCap,
        int accountLevel, int enemyLevel, int trapTier, int waves, int parSeconds);
    private sealed record BattlegroundFile(string source, List<Battleground> battlegrounds);

    public static void Load()
    {
        LoadInventory();
        LoadMaps();
    }

    private static void LoadInventory()
    {
        string path = Path.Combine(ServerConfig.Current.DashboardDataPath, "Resources", "DataMap.xml");
        if (!File.Exists(path))
        {
            Log.Error($"DataMap.xml not found at {path}. Set DashboardDataPath in config.json. Inventory will be empty.");
            return;
        }
        XElement root = XDocument.Load(path).Root;
        var trapGuids = new HashSet<ulong>((root.Element("Traps")?.Elements("RDBTrap") ?? Enumerable.Empty<XElement>())
            .Select(t => ulong.TryParse((string)t.Element("GUID"), out ulong g) ? g : 0));
        var items = new List<InventoryEntry>();
        foreach (var (section, element, type) in Sections)
        {
            XElement sec = root.Element(section);
            if (sec == null) continue;
            foreach (XElement e in sec.Elements(element))
            {
                if (!ulong.TryParse((string)e.Element("GUID"), out ulong guid)) continue;
                // Trap cards are Gear items linked to a trap; those carry a tier and part slots.
                bool isTrap = type == eInventoryProtoType.Gear &&
                              ulong.TryParse((string)e.Element("LinkedGUID"), out ulong linked) && trapGuids.Contains(linked);
                items.Add(new InventoryEntry
                {
                    InventoryProtoGUID = guid,
                    InventoryProtoType = type,
                    Count = type == eInventoryProtoType.Consumable ? ServerConfig.Current.ConsumableCount : 1,
                    DoesOwn = true,
                    AlwaysOwned = true,
                    IsBanned = false,
                    NewItem = false,
                    IsUpgradable = isTrap,
                    Strength = isTrap ? ServerConfig.Current.TrapTier - 1 : 0,
                    Slots = new List<ulong>(),
                });
            }
        }
        Inventory = items;
        LoadItemInfo(root, trapGuids);
        TrapGear = new HashSet<ulong>(items.Where(i => i.IsUpgradable).Select(i => i.InventoryProtoGUID));
        Log.Info($"Traps: {TrapGear.Count}, all at tier {ServerConfig.Current.TrapTier}");
        Log.Info("Inventory: " + string.Join(", ", items.GroupBy(i => i.InventoryProtoType).Select(g => $"{g.Count()} {g.Key}")));
    }

    private static void LoadItemInfo(XElement root, HashSet<ulong> trapGuids)
    {
        var bonus = (root.Element("WeaverUpgrades")?.Elements("RDBWeaverUpgrade") ?? Enumerable.Empty<XElement>())
            .ToDictionary(e => (ulong)e.Element("GUID"), e => TemplateFromKey((string)e.Element("Name")));
        var info = new Dictionary<ulong, ItemInfo>();
        void Add(string section, string element, Func<XElement, ItemInfo> make)
        {
            foreach (XElement e in root.Element(section)?.Elements(element) ?? Enumerable.Empty<XElement>())
            {
                ItemInfo i = make(e);
                i.Guid = (ulong)e.Element("GUID");
                i.Name = (string)e.Element("ToolName") ?? "";
                if (!string.IsNullOrEmpty(i.Template)) info[i.Guid] = i;
            }
        }
        Add("PlayerCharacters", "RDBHero", e => new ItemInfo
        {
            Kind = ItemKind.Hero,
            Template = TemplateFromKey((string)e.Element("Name")),
            WeaponTemplate = TemplateFromKey((string)e.Element("WeaponText1Name")),
        });
        Add("Gear", "RDBItem", e => new ItemInfo
        {
            Kind = ulong.TryParse((string)e.Element("LinkedGUID"), out ulong l) && trapGuids.Contains(l) ? ItemKind.Trap : ItemKind.Gear,
            Template = TemplateFromKey((string)e.Element("Name")),
        });
        Add("Traits", "RDBTrait", e => new ItemInfo
        {
            Kind = ItemKind.Trait,
            Template = TemplateFromKey((string)e.Element("Name")),
            TraitType = (((string)e.Element("TraitType")) ?? " ")[0],
            BonusTemplate = bonus.TryGetValue((ulong?)e.Element("BonusUpgradeGUID") ?? 0, out string b) ? b : "",
        });
        Add("Guardians", "RDBGuardian", e => new ItemInfo { Kind = ItemKind.Guardian, Template = TemplateFromKey((string)e.Element("Name")) });
        Add("Consumables", "RDBConsumable", e => new ItemInfo
        {
            Kind = ItemKind.Consumable,
            Template = TemplateFromKey((string)e.Element("Name")),
            UsageLimit = int.TryParse((string)e.Element("UsageLimit"), out int u) ? u : 1,
        });
        Add("Parts", "RDBPart", e => new ItemInfo { Kind = ItemKind.Part, Template = TemplateFromKey((string)e.Element("Name")) });
        Items = info;
        DyeIndex = (root.Element("HeroicDyes")?.Elements("RDBHeroicDye") ?? Enumerable.Empty<XElement>())
            .ToDictionary(e => (ulong)e.Element("GUID"), e => int.TryParse((string)e.Element("DyeIndex"), out int d) ? d : 0);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "skins.json")));
            SkinClasses = doc.RootElement.GetProperty("skins").EnumerateObject()
                .ToDictionary(p => ulong.Parse(p.Name), p => p.Value.GetString());
        }
        catch (Exception e) { Log.Warn("Skin table not loaded: " + e.Message); }
        Log.Info($"Item templates: {info.Count} ({string.Join(", ", info.Values.GroupBy(i => i.Kind).Select(g => $"{g.Count()} {g.Key}"))})");
    }

    public static GameMap FindMap(ulong id) => Maps.FirstOrDefault(m => m.MapID == id);
    public static (int EnemyLevel, int AccountLevel, int TrapTier, int StartingCoin) MapDifficulty(ulong id) =>
        Difficulty.TryGetValue(id, out var d) ? d : (1, 100, 7, 9000);
    private static readonly Dictionary<ulong, (int, int, int, int)> Difficulty = new();

    // Endless (wiki): Apprentice The Baths, Banquet Hall; War Mage Shark Island, Throne Room, Thuricvod Village;
    // Master Castle Gates, Frostbite, Highlands; Rift Lord Crogon Keep, Eventide Fortress.
    // Recommended levels per tier 1-10, 11-25, 26-45, 46-75; minions play at the player's level within that range.
    private static readonly Dictionary<string, uint> EndlessTiers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["The Baths"] = 1, ["Banquet Hall"] = 1,
        ["Shark Island"] = 2, ["Throne Room"] = 2, ["Thuricvod Village"] = 2,
        ["Castle Gates"] = 3, ["Frostbite"] = 3, ["Highlands"] = 3,
        ["Crogon Keep"] = 4, ["Eventide Fortress"] = 4,
    };
    private static readonly (int Lo, int Hi)[] TierLevels = { (1, 10), (11, 25), (26, 45), (46, 75) };
    private static readonly Dictionary<ulong, (int Lo, int Hi)> EndlessLevels = new();
    public static (int Lo, int Hi)? EndlessLevelRange(ulong map) => EndlessLevels.TryGetValue(map, out var r) ? r : null;

    public static List<PacketSabotageBucket> SabotageBuckets { get; private set; } = new();
    private static readonly string[][] SabotageGroups =
    {
        new[] { "PvE_Baths", "PvE_BanquetHall", "PvE_Sewers", "PvE_SUR_JungleTribe" },
        new[] { "PvE_Towering", "PvE_ThroneRoom", "PvE_Gap" },
        new[] { "PvE_ASN_CastleGates", "PvE_Corridors", "PvE_AcademyDungeon", "PvE_ASN_NightMarket", "PvE_TrainingGrounds" },
        new[] { "PvE_Avalanche", "PvE_OrcVil_Temple", "PvE_RestrictedSection" },
    };
    private static readonly int[] SabotageLevels = { 5, 15, 30, 50 };
    public static bool IsSabotageMap(ulong id) => id > SabotageIdBase && id <= SabotageIdBase + 100;

    // What each map's waves are made of (Data/mapinfo.json, from the game's wave classes): the
    // factions for "Special conditions" and the enemies for "Notable enemies" on the map page.
    sealed class MapInfoFile { public Dictionary<string, MapInfoEntry> maps { get; set; } = new(); }
    sealed class MapInfoEntry { public List<string> factions { get; set; } = new(); public List<string> units { get; set; } = new(); }
    private static Dictionary<string, MapInfoEntry> _mapInfo = new();
    private static Dictionary<string, (ulong Guid, int Hp)> _mobs = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, string> _mapText = new(StringComparer.OrdinalIgnoreCase);

    private static void LoadMapInfo()
    {
        try
        {
            string p = Path.Combine(AppContext.BaseDirectory, "Data", "mapinfo.json");
            if (File.Exists(p)) _mapInfo = JsonSerializer.Deserialize<MapInfoFile>(File.ReadAllText(p))?.maps ?? new();
        }
        catch (Exception e) { Log.Warn($"mapinfo.json: {e.Message}"); }
        try
        {
            string dm = Path.Combine(ServerConfig.Current.DashboardDataPath, "Resources", "DataMap.xml");
            if (File.Exists(dm))
                foreach (var e in System.Xml.Linq.XDocument.Load(dm).Descendants("RDBMob"))
                {
                    string name = ((string)e.Element("Name") ?? "").Split('.')[0];
                    if (name.Length > 0 && ulong.TryParse((string)e.Element("GUID"), out ulong g))
                        _mobs[name] = (g, int.TryParse((string)e.Element("HP"), out int hp) ? hp : 0);
                }
        }
        catch (Exception e) { Log.Warn($"Map enemies: {e.Message}"); }
        // The map descriptions from the Dashboard's own English text.
        try
        {
            string loc = Path.Combine(ServerConfig.Current.DashboardDataPath, "StreamingAssets", "Localization", "en", "Dashboard_en.txt");
            if (File.Exists(loc))
                foreach (string line in File.ReadLines(loc))
                    if (line.StartsWith("MapDescriptions.", StringComparison.Ordinal))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 16) _mapText[line[16..eq]] = line[(eq + 1)..].Replace("\\n", "\n");
                    }
        }
        catch (Exception e) { Log.Warn($"Map descriptions: {e.Message}"); }
    }

    private static string DescriptionOf(string baseName) =>
        _mapText.TryGetValue(baseName, out string t) || _mapText.TryGetValue(baseName + "_Lvl1", out t) ? t : "";

    private static void FillMapInfo(GameMap m, string baseName, bool sabotage)
    {
        if (!_mapInfo.TryGetValue(baseName, out MapInfoEntry info)) return;
        if (!sabotage)
        {
            m.FlagOrder = info.factions.Contains("Order");
            m.FlagUnchained = info.factions.Contains("Unchained");
            m.FlagNorthernClan = info.factions.Contains("NorthernClan");
            m.FlagPirate = info.factions.Contains("Pirate");
            m.FlagChinese = info.factions.Contains("Chinese");
            m.FlagFireFiends = info.factions.Contains("FireFiends");
            m.FlagBarbarian = info.factions.Contains("Barbarian");
        }
        // Notable enemies: the toughest regular enemies the waves use (bosses aren't listed).
        m.Mobs = info.units
            .Where(u => !u.Contains("Boss") && !u.Contains("SupplyCart") && !u.Contains("Moneybags"))
            .Select(u => _mobs.TryGetValue(u, out var mob) ? mob : _mobs.TryGetValue(u + "Regular", out mob) ? mob : default)
            .Where(x => x.Guid != 0).Distinct()
            .OrderByDescending(x => x.Hp).Take(3).Select(x => x.Guid).ToList();
    }

    private static void LoadMaps()
    {
        LoadMapInfo();
        string path = Path.Combine(AppContext.BaseDirectory, "Data", "battlegrounds.json");
        var file = JsonSerializer.Deserialize<BattlegroundFile>(File.ReadAllText(path));
        var maps = new List<GameMap>();
        var bucketMaps = new Dictionary<ulong, List<ulong>> { [1] = new(), [2] = new(), [3] = new(), [4] = new() };

        foreach (Battleground b in file.battlegrounds)
        {
            bool endless = b.mode == "Endless";
            uint id = (endless ? EndlessIdBase : SurvivalIdBase) + (uint)b.id;
            uint endlessTier = 0;
            if (endless)
            {
                // The wiki's Endless battlegrounds, each in its own difficulty tier; others weren't in the game.
                if (!EndlessTiers.TryGetValue(b.name, out endlessTier)) continue;
                var (lo, hi) = TierLevels[endlessTier - 1];
                EndlessLevels[id] = (lo, hi);
                Difficulty[id] = (lo, lo, b.trapTier, b.startingCoin);
            }
            else Difficulty[id] = (b.enemyLevel, b.accountLevel, b.trapTier, b.startingCoin);
            string baseName = b.umap.Replace(".umap", "");
            GameMap gm = NewMap(id, b.umap, b.name, endless ? eMapGameType.MapGameType_Rift : eMapGameType.MapGameType_Survival,
                Splash.TryGetValue(baseName, out string s) ? $"customgame_map_{s}_01" : "",
                b.enemyLevel, (uint)b.waves, endless ? 0UL : (ulong)b.parSeconds, endless);
            gm.MapDescription = DescriptionOf(endless ? baseName + "_Endless" : baseName);
            if (gm.MapDescription == "") gm.MapDescription = DescriptionOf(baseName);
            FillMapInfo(gm, baseName, false);
            if (b.id == 1 && !endless)
                Log.Info($"Map info: {_mapInfo.Count} maps, {_mobs.Count} enemy types, {_mapText.Count} descriptions; {b.name}: " +
                    $"Unchained={gm.FlagUnchained} Order={gm.FlagOrder}, {gm.Mobs.Count} notable enemies, par {gm.NormalParTime}s, description {(gm.MapDescription.Length > 0 ? "yes" : "no")}");
            maps.Add(gm);

            // Survival maps by difficulty tier (account level); Endless maps by their wiki tier.
            ulong bucket = endless ? endlessTier : b.accountLevel < 11 ? 1UL : b.accountLevel < 26 ? 2UL : b.accountLevel < 46 ? 3UL : 4UL;
            bucketMaps[bucket].Add(id);
        }

        // Sabotage (map IDs 40001 and up): the 15 maps and their 4 groups as DK's OMDUWorld (GPLv3) recovered them from an
        // archived OMDU map/mode table (the grouping is theirs: the original backend's isn't known).
        // Each group's average level is the enemy level; coin and waves are the map's Survival ones.
        SabotageBuckets = new List<PacketSabotageBucket>();
        uint sabId = SabotageIdBase;
        for (int g = 0; g < SabotageGroups.Length; g++)
        {
            var bucket = new PacketSabotageBucket { BucketID = (ulong)g + 1, AverageLevel = SabotageLevels[g], GameMaps = new List<ulong>() };
            foreach (string umap in SabotageGroups[g])
            {
                Battleground first = file.battlegrounds.Where(b => b.mode == "Survival" && b.umap == umap + ".umap").OrderBy(b => b.accountLevel).FirstOrDefault();
                if (first == null) continue;
                uint id = ++sabId;
                Difficulty[id] = (SabotageLevels[g], 1, first.trapTier, first.startingCoin);
                maps.Add(NewMap(id, first.umap, first.name, eMapGameType.MapGameType_Sabotage,
                    Splash.TryGetValue(umap, out string ss) ? $"customgame_map_{ss}_01" : "",
                    SabotageLevels[g], (uint)first.waves, 0, false));
                bucket.GameMaps.Add(id);
            }
            SabotageBuckets.Add(bucket);
        }

        // Survival tutorial (hardcoded ID in the Dashboard) and the Prologue maps (campaign mission maps 1-6).
        maps.Add(NewMap(SurvivalTutorialMapId, "TutorialSurvival.umap", "Survival Tutorial", eMapGameType.MapGameType_Tutorial, "", 1, 5, 0, false));
        string[] prologue = { "NPE_1", "NPE_2", "NPE_3", "NPE_4", "NPE_5", "NewbieTutorial" };
        for (int i = 0; i < prologue.Length; i++)
            maps.Add(NewMap((uint)i + 1, prologue[i] + ".umap", prologue[i], eMapGameType.MapGameType_Tutorial, "", 1, 5, 0, false));

        Challenges.Load();
        maps.AddRange(Challenges.Maps(b => Splash.TryGetValue(b, out string s) ? $"customgame_map_{s}_01" : ""));
        foreach (Challenges.Challenge c in Challenges.All)
        {
            // Enemy level as on the map's easiest battleground; everyone plays at base tier.
            Battleground first = file.battlegrounds.Where(b => b.mode == "Survival" && b.umap == c.umap).OrderBy(b => b.accountLevel).FirstOrDefault();
            Difficulty[c.MapId] = (first?.enemyLevel ?? 10, first?.enemyLevel ?? 10, 1, first?.startingCoin ?? 9000);
        }

        Maps = maps;
        // Account level that unlocks each tier (wiki, Game Mechanics: War Mage 8, Master 20, Rift Lord 40).
        uint[] levels = { 0, 0, ServerConfig.Current.Progression.TierUnlockLevels[0], ServerConfig.Current.Progression.TierUnlockLevels[1], ServerConfig.Current.Progression.TierUnlockLevels[2] };
        eMatchmakingType[] tiers = { eMatchmakingType.None, eMatchmakingType.Tier1, eMatchmakingType.Tier2, eMatchmakingType.Tier3, eMatchmakingType.Tier4 };
        Buckets = Enumerable.Range(1, 4).Select(i => new PacketBattlegroundBucket
        {
            BucketID = (ulong)i,
            AnimaticDefinitionID = 0,
            NameLocKey = $"Buckets.Bucket_{i}_Name",
            DescriptionLocKey = $"Buckets.Bucket_{i}_Desc",
            SpriteName = $"bucket_{i}",
            EventChestGUID = (ulong)i,   // the tier chest: shown in the tier popup and, locked until reached, in the Chests tab
            // Chest shown for hero victories (Resources\EventChests.xml has chests 1-5 for the
            // buckets). Without it the victory tooltip doesn't update and shows stale text.
            HeroEventChestGUID = 200 + (ulong)i,   // the "hero win" chests 201-204
            LevelRequired = levels[i],
            PrerequisiteBucketID = 0,
            MatchmakingType = tiers[i],
            GameMaps = bucketMaps[(ulong)i],
            SuggestedLevelRangeLocKey = "",
        }).ToList();
        Log.Info($"Maps: {maps.Count(m => m.GameType == eMapGameType.MapGameType_Survival)} Survival, " +
                 $"{maps.Count(m => m.GameType == eMapGameType.MapGameType_Rift)} Endless, {maps.Count(m => m.GameType == eMapGameType.MapGameType_Sabotage)} Sabotage, {Challenges.All.Count} weekly challenges, in {Buckets.Count} difficulty tiers");
    }

    private static GameMap NewMap(uint id, string file, string name, eMapGameType type, string splash,
                                  int level, uint waves, ulong parSeconds, bool endless) => new()
    {
        MapID = id,
        MapName = file,
        MapDisplayName = name,
        MapDescription = "",
        SplashImage = splash,
        HeroGUID = 0,
        DeckGUID = 0,
        SuggestedLevel = level,
        ArrangedGame = false,
        GameType = type,
        Bots = new List<GameMapBot>(),
        LootText = "",
        MinionText = "",
        Leaderboard = false,
        NumWaves = waves,
        // The map's own par time (the match uses it too: the hook sets it in the game).
        NormalParTime = parSeconds > 0 ? parSeconds : ServerConfig.Current.Progression.ParSeconds,
        EliteParTime = parSeconds > 0 ? parSeconds : ServerConfig.Current.Progression.ParSeconds,
        EndlessWaveRatingThresholds = endless ? GameLaunch.EndlessStarWaves.Select(w => (int)w).ToList() : new List<int>(),
        PresentationStyle = eMapPresentationStyle.Default,
        Mobs = new List<ulong>(),
        SubBucketSuggestedLevelRange = "",
    };
}
