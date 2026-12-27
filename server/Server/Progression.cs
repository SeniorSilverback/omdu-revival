// Account progression: which traps, parts, gear, guardians and traits you own, trap cards and
// upgrades, currencies, and the chests you earn (hero victory, 3-star and 5-star).
//
// Sources:
//  - Trap upgrade costs (cards + skulls per tier) come from the Dashboard's own CraftRecipes.xml.
//  - Which tier's chests can drop an item comes from SourceMask in DataMap.xml
//    (ContentSource flags: 8 = Apprentice, 16 = War Mage, 32 = Master, 64 = Rift Lord).
//  - Chest sizes follow the OMDU wiki: Survival 3/5-star chests give 2/3/4/5 items per tier;
//    hero victory chests give 50/100/150/200 skulls and 2/2/3/4 items.
//  - Card amounts per draw, drop weights and gibs for duplicates were on the official servers and
//    are lost; the values in config.json (Progression section) are our own guesses.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Progression
{
    public enum Rarity { Common, Uncommon, Rare, Epic, None }

    public sealed class Droppable
    {
        public ulong Guid;
        public string Name = "";
        public eInventoryProtoType Type;
        public bool IsTrap;
        public Rarity Rarity = Rarity.None;
        public uint SourceMask;
    }

    // Part GUID -> how many copies are useful (the traps with a slot it fits).
    private static readonly Dictionary<ulong, uint> PartCaps = new();
    public static uint PartCap(ulong part) =>
        PartCaps.TryGetValue(part, out uint n) ? Math.Max(n, ServerConfig.Current.Progression.PartCopies) : ServerConfig.Current.Progression.PartCopies;

    // Item GUID -> what it is, for every item that progression controls.
    public static Dictionary<ulong, Droppable> Gated { get; private set; } = new();
    // (trap gear GUID, upgrade tier 2-7) -> (skulls, cards)
    private static readonly Dictionary<(ulong, uint), (uint Skulls, uint Cards)> Recipes = new();

    private static readonly Random Rng = new();

    // ---------------------------------------------------------------- data

    public static void Load()
    {
        string res = Path.Combine(ServerConfig.Current.DashboardDataPath, "Resources");
        string dataMap = Path.Combine(res, "DataMap.xml"), recipes = Path.Combine(res, "CraftRecipes.xml");
        if (!File.Exists(dataMap)) { Log.Error("Progression: DataMap.xml not found, progression disabled"); return; }

        if (File.Exists(recipes))
            foreach (XElement r in XDocument.Load(recipes).Root.Elements("RDBCraftRecipe"))
            {
                if ((string)r.Element("IsUpgrade") != "true") continue;
                ulong obj = (ulong)r.Element("LinkedObjectGUID");
                uint tier = (uint)r.Element("UpgradeTier");
                uint skulls = 0, cards = 0;
                foreach (XElement e in r.Elements("RRecipeEntry"))
                {
                    if ((string)e.Element("EntryType") == "CurrencySoft") skulls = (uint)e.Element("Quantity");
                    else if ((string)e.Element("EntryType") == "Material") cards = (uint)e.Element("Quantity");
                }
                Recipes[(obj, tier)] = (skulls, cards);
            }
        else Log.Warn($"Progression: {recipes} not found, traps can't be upgraded");

        XElement root = XDocument.Load(dataMap).Root;
        var gated = new Dictionary<ulong, Droppable>();
        void Add(string section, string element, eInventoryProtoType type)
        {
            foreach (XElement e in root.Element(section)?.Elements(element) ?? Enumerable.Empty<XElement>())
            {
                ulong guid = (ulong)e.Element("GUID");
                uint mask = (uint?)e.Element("SourceMask") ?? 0;
                if ((mask & 0x78) == 0) continue;   // not in any tier's chests: leave it always owned
                bool isTrap = GameData.TrapGear.Contains(guid);
                gated[guid] = new Droppable
                {
                    Guid = guid, Name = (string)e.Element("ToolName") ?? guid.ToString(), Type = type,
                    IsTrap = isTrap, SourceMask = mask,
                    Rarity = isTrap ? RarityOf(guid) : Rarity.None,
                };
            }
        }
        // Heroes: locked unless free or bought (Store, skulls).
        Heroes.Clear();
        foreach (XElement e in root.Element("PlayerCharacters")?.Elements("RDBHero") ?? Enumerable.Empty<XElement>())
        {
            ulong guid = (ulong)e.Element("GUID");
            string name = (string)e.Element("ToolName") ?? guid.ToString();
            var hero = new HeroInfo { Guid = guid, CardGuid = (ulong?)e.Element("CardGUID") ?? 0, Name = name };
            Heroes[guid] = hero;
            gated[guid] = new Droppable { Guid = guid, Name = name, Type = eInventoryProtoType.PlayerCharacter, SourceMask = 0 };
        }
        // Skins and heroic dyes: locked. Skins are sold for skulls and come from the vanity chests in
        // the Store; tier chests don't hold them.
        Vanity.Clear();
        foreach (XElement e in root.Element("Skins")?.Elements("RDBSkin") ?? Enumerable.Empty<XElement>())
        {
            ulong guid = (ulong)e.Element("GUID");
            uint mask = (uint?)e.Element("SourceMask") ?? 0;
            var d = new Droppable { Guid = guid, Name = (string)e.Element("ToolName") ?? guid.ToString(), Type = eInventoryProtoType.Skin, SourceMask = mask };
            gated[guid] = d;
            Vanity.Add(new VanityItem { Item = d, Hero = (ulong?)e.Element("LinkedGUID") ?? 0, DyeIndex = 0,
                                        CardGuid = (ulong?)e.Element("CardGUID") ?? 0, PlayerSkin = (string)e.Element("SkinType") == "eSkinType_PlayerSkin" });
        }
        foreach (XElement e in root.Element("HeroicDyes")?.Elements("RDBHeroicDye") ?? Enumerable.Empty<XElement>())
        {
            ulong guid = (ulong)e.Element("GUID");
            var d = new Droppable { Guid = guid, Name = (string)e.Element("ToolName") ?? guid.ToString(), Type = eInventoryProtoType.HeroicDye, SourceMask = 0 };
            gated[guid] = d;
            Vanity.Add(new VanityItem { Item = d, Hero = (ulong?)e.Element("LinkedGUID") ?? 0, DyeIndex = (int?)e.Element("DyeIndex") ?? 0 });
        }
        Add("Gear", "RDBItem", eInventoryProtoType.Gear);           // traps (as gear cards) and real gear
        Add("Guardians", "RDBGuardian", eInventoryProtoType.Guardian);
        Add("Traits", "RDBTrait", eInventoryProtoType.Trait);
        Add("Parts", "RDBPart", eInventoryProtoType.Part);
        // How many copies of a part are worth keeping: one per trap with a slot of its type (wiki: Gibs
        // come from "Trap Parts exceeding the amount of slots they can be used in").
        var slotTraps = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (XElement t in root.Descendants("RDBTrap"))
            foreach (string slot in (t.Element("Parts")?.Elements("TriggerSlot") ?? Enumerable.Empty<XElement>()).Select(x => (string)x).Where(x => x != "TS_None").Distinct())
                slotTraps[slot] = slotTraps.GetValueOrDefault(slot) + 1;
        PartCaps.Clear();
        foreach (XElement e in root.Descendants("RDBPart"))
        {
            string type = (string)e.Element("PartType") ?? "";
            if (slotTraps.TryGetValue(type, out int n) && n > 0) PartCaps[(ulong)e.Element("GUID")] = (uint)n;
        }
        // Titles that are achievement rewards: locked until the achievement is done.
        foreach (ulong t in Achievements.RewardTitles)
            gated[t] = new Droppable { Guid = t, Name = $"Title {t}", Type = eInventoryProtoType.Vanity, SourceMask = 0 };
        // Avatars, backgrounds, badges and titles that aren't free (ProfileVanity.cs).
        ProfileVanity.Load(root, gated);
        Gated = gated;
        Log.Info($"Progression: {gated.Count} items earned from chests ({gated.Values.Count(d => d.IsTrap)} traps), " +
                 $"{Recipes.Count} trap upgrade recipes");
    }

    // Tier-2 card cost tells the rarity: 100 common, 50 uncommon, 15 rare, 1 epic.
    private static Rarity RarityOf(ulong trap) =>
        Recipes.TryGetValue((trap, 2), out var r) ? r.Cards switch
        {
            >= 100 => Rarity.Common, >= 50 => Rarity.Uncommon, >= 15 => Rarity.Rare, _ => Rarity.Epic,
        } : Rarity.Common;

    public static (uint Skulls, uint Cards)? UpgradeCost(ulong trap, uint toTier) =>
        Recipes.TryGetValue((trap, toTier), out var r) ? r : null;

    // Cards still useful for a trap at a given strength (0 = tier 1): everything up to tier 7.
    private static ulong CardsStillUseful(ulong trap, uint strength, ulong haveCards)
    {
        ulong need = 0;
        for (uint t = strength + 2; t <= 7; t++)
            if (Recipes.TryGetValue((trap, t), out var r)) need += r.Cards;
        return need > haveCards ? need - haveCards : 0;
    }

    public static bool IsGated(ulong guid) => Gated.ContainsKey(guid);

    // A trap's top strength (0 = tier 1): its highest upgrade recipe.
    public static uint MaxStrength(ulong trap)
    {
        uint best = 0;
        for (uint t = 2; t <= 7; t++) if (Recipes.ContainsKey((trap, t))) best = t - 1;
        return best;
    }

    // ---------------------------------------------------------------- heroes and the store

    public sealed class HeroInfo { public ulong Guid, CardGuid; public string Name = ""; }

    public sealed class VanityItem { public Droppable Item; public ulong Hero; public int DyeIndex; public ulong CardGuid; public bool PlayerSkin; }

    // ---- skins sold one by one for gibs (the hero card's Skins button and the Skins tab)
    private const ulong SkinOfferBase = 1_000_000;

    public static List<StoreDataOffer> SkinStoreOffers()
    {
        uint price = ServerConfig.Current.Progression.SkinPriceSkulls;
        if (price == 0) return new List<StoreDataOffer>();
        StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s };
        // Skins not owned yet come first: the hero page's Skins pop-up shows only a hero's first 3
        // (the Skins tab shows them all).
        var owned = PlayerState.Current.Owned;
        return Vanity.Where(v => v.DyeIndex == 0 && v.PlayerSkin && v.CardGuid != 0 && Heroes.ContainsKey(v.Hero))
            .OrderBy(v => owned.ContainsKey(v.Item.Guid)).Select(v => new StoreDataOffer
        {
            OfferID = SkinOfferBase + v.Item.Guid,
            Name = Text(v.Item.Name), Description = Text(""),
            SaleItems = new List<StoreDataSaleItem>
            {
                new() { Name = Text(v.Item.Name), Description = Text(""), ItemGUID = v.Item.Guid, CardGUID = v.CardGuid, Count = 1,
                        FounderLevel = "", CurrencyType = eOfferEntryCurrencyType.None },
            },
            Tags = new List<string> { "CardType_Skin" },
            OfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
            DiscountOfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
            Prices = new List<StoreDataPrice> { new() { CurrencyType = ePriceCurrencyType.Skulls, Amount = price } },
            DiscountPrices = new List<StoreDataPrice>(),
            ImageName = "", HasBeenPurchased = PlayerState.Current.Owned.ContainsKey(v.Item.Guid),
            KeystoneRerollData = new List<KeystoneRerollDataForNetwork>(),
        }).ToList();
    }

    public static VanityItem SkinForOffer(ulong offerId) =>
        offerId > SkinOfferBase ? Vanity.FirstOrDefault(v => v.DyeIndex == 0 && SkinOfferBase + v.Item.Guid == offerId) : null;
    public static List<VanityItem> Vanity { get; } = new();

    // ---- store chests (EventChests.xml GUIDs)
    public const ulong ChestTraps = 10, ChestParts = 11, ChestGrandVanity = 51, ChestStarterVanity = 52, ChestCostume = 304;
    private const ulong ChestOfferBase = 9000;

    private static bool IsStarterHero(ulong hero) =>
        Heroes.TryGetValue(hero, out var h) &&
        ServerConfig.Current.Progression.StarterHeroes.Any(n => string.Equals(n, h.Name, StringComparison.OrdinalIgnoreCase));

    // What each vanity chest can contain (one item per chest, as in the original). Following the
    // wiki: the Starter Hero Vanity chest holds the vanity-chest skins and the second heroic dye of
    // Maximilian, Gabriella and Blackpaw; the Grand Vanity chest the vanity-chest skins of the other
    // heroes and every hero's first heroic dye. The Costume chest (our addition, so nothing stays
    // unobtainable) holds everything else: event, promotional and store skins, other second dyes.
    private static List<Droppable> VanityPool(ulong chest) => Vanity.Where(v =>
    {
        bool starter = IsStarterHero(v.Hero), skin = v.DyeIndex == 0;
        bool vanitySkin = skin && (v.Item.SourceMask & 0x4000) != 0, survivalSkin = skin && (v.Item.SourceMask & 0x78) != 0;
        return chest switch
        {
            ChestStarterVanity => starter && (vanitySkin || v.DyeIndex == 2),
            ChestGrandVanity => (!starter && vanitySkin) || v.DyeIndex == 1,
            ChestCostume => (skin && !vanitySkin && !survivalSkin) || (!starter && v.DyeIndex == 2),
            _ => false,
        };
    }).Select(v => v.Item).ToList();

    // Gibs is the price; tier chests (Apprentice..Rift Lord, chests 1-4) are paid in skulls instead.
    public static bool IsTierChest(ulong chest) => chest is >= 1 and <= 4;
    public static bool PaidInSkulls(ulong chest) => IsTierChest(chest) || chest == Consumables.ChestConsumables;

    private static (ulong Chest, uint Gibs, string Name, string[] Tags)[] ChestOffers()
    {
        var c = ServerConfig.Current.Progression;
        var tiers = Enumerable.Range(1, 4).Where(i => c.TierChestSkulls.Length >= i && c.TierChestSkulls[i - 1] > 0)
            .Select(i => ((ulong)i, c.TierChestSkulls[i - 1], $"{TierNames[i]} Chest", new[] { "ArtifactOffer" }));
        // (The Dashboard shows tier chests in their own row of the Chests tab, locked until you
        // reach the tier, like the original client did.)
        return tiers.Concat(new[]
        {
            (ChestTraps, c.GibsTrapsChest, "Traps Chest", new[] { "TrapsChestOffer" }),
            (ChestParts, c.GibsPartsChest, "Parts Chest", new[] { "PartsChestOffer" }),
            (ChestGrandVanity, c.GibsGrandVanityChest, "Grand Vanity Chest", new[] { "ArtifactOffer" }),
            (ChestStarterVanity, c.GibsStarterVanityChest, "Starter Hero Vanity Chest", new[] { "ArtifactOffer" }),
            (ChestCostume, c.GibsCostumeChest, "Costume Chest", new[] { "ArtifactOffer" }),
            (Consumables.ChestConsumables, ServerConfig.Current.Sabotage.ConsumableChestSkulls, "Consumable Chest", new[] { "ArtifactOffer" }),
        }).Where(o => o.Item2 > 0).ToArray();
    }

    public static (ulong Chest, uint Gibs, string Name)? ChestForOffer(ulong offerId)
    {
        foreach (var o in ChestOffers())
            if (ChestOfferBase + o.Chest == offerId) return (o.Chest, o.Gibs, o.Name);
        return null;
    }

    public static string ChestName(PlayerState.PendingChest c) => c.Kind switch
    {
        PlayerState.ChestKind.HeroWin => $"hero victory chest ({TierNames[c.Bucket]})",
        PlayerState.ChestKind.Stars => $"{c.Stars}-star chest ({TierNames[c.Bucket]})",
        PlayerState.ChestKind.Quest => $"quest {c.QuestId} chest ({TierNames[c.Bucket]})",
        PlayerState.ChestKind.Login => DailyLogin.IsCardChest(c) ? $"daily login day {c.LoginDay} Consumable Chest" : $"daily login day {c.LoginDay} chest ({TierNames[Math.Min(c.Bucket, 4u)]})",
        PlayerState.ChestKind.Achievement => $"achievement {c.AchievementId} chest ({TierNames[(int)Math.Clamp(c.Bucket, 1, 4)]})",
        PlayerState.ChestKind.Chaos => $"Chaos Trial chest ({TierNames[(int)Math.Clamp(c.Bucket, 1, 4)]} tier {c.Stars})",
        _ when c.ChestGuid == Consumables.ChestSabotageReward => $"Sabotage Consumables Chest ({c.Stars} cards)",
        _ => ChestOffers().FirstOrDefault(o => o.Chest == c.ChestGuid).Name ?? $"chest {c.ChestGuid}",
    };

    public static PlayerState.PendingChest AddStoreChest(ulong chest, ulong offerId)
    {
        PlayerState.PendingChest pc = null;
        PlayerState.Mutate(p =>
        {
            pc = new PlayerState.PendingChest { Id = ++p.LastMessageId, Kind = PlayerState.ChestKind.Store, ChestGuid = chest, OfferId = offerId, Created = DateTime.UtcNow };
            p.PendingChests.Add(pc);
        });
        return pc;
    }

    // Opens a store chest. Traps/Parts chests: 1000 skulls and two draws (wiki); vanity chests: one
    // item you don't own yet (gibs back if you own everything it can hold).
    public static List<BaseAwardEntry> OpenStoreChest(ulong chest, uint cardDraws = 0)
    {
        var cfg = ServerConfig.Current.Progression;
        var sab = ServerConfig.Current.Sabotage;
        if (chest == Consumables.ChestConsumables) return Consumables.OpenCardChest((int)sab.ConsumableChestCards, (int)sab.ConsumableChestRareOrEpic);
        if (chest == Consumables.ChestSabotageReward) return Consumables.OpenCardChest((int)Math.Max(1, cardDraws), 0);
        if (IsTierChest(chest))
        {
            int draws = (int)chest + 1;   // same as a star chest of that tier
            Log.Info($"  {TierNames[chest]} chest: {draws} draws");
            return OpenChest((uint)chest, draws, 0);
        }
        if (chest == ChestTraps || chest == ChestParts)
        {
            var pool = Gated.Values.Where(d => (d.SourceMask & 0x78) != 0 &&
                (chest == ChestParts ? d.Type == eInventoryProtoType.Part : d.IsTrap && d.Rarity is Rarity.Rare or Rarity.Epic)).ToList();
            return OpenFromPool(pool, 2, 1000, 4);
        }
        var vanity = VanityPool(chest).Where(d => !PlayerState.Current.Owned.ContainsKey(d.Guid)).ToList();
        // The Grand Vanity Chest also holds avatars, backgrounds and titles: one of those instead of a
        // skin or dye with ProfileVanityChance (or always, once you have every skin and dye).
        if (chest == ChestGrandVanity && ProfileVanity.ChestPool() is var profile && profile.Count > 0
            && (vanity.Count == 0 || Rng.NextDouble() < ServerConfig.Current.Progression.ProfileVanityChance))
            vanity = profile;
        if (vanity.Count == 0)
        {
            uint refund = ChestOffers().FirstOrDefault(o => o.Chest == chest).Gibs;
            PlayerState.Mutate(p => p.Gibs += refund);
            Log.Info($"  you own everything this chest can hold: {refund} gibs back");
            return new List<BaseAwardEntry> { new GibsCredit { Quantity = refund, HardAwardType = HardAwardTypes.Gibs } };
        }
        Droppable pick = vanity[Rng.Next(vanity.Count)];
        PlayerState.Mutate(p => p.Owned[pick.Guid] = new PlayerState.OwnedItem { Count = 1, New = true });
        Log.Info($"  vanity: {pick.Name} NEW");
        return new List<BaseAwardEntry> { new ItemAward { AwardInventoryGUID = pick.Guid, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit } };
    }

    // Store offers for the chests, priced in gibs.
    public static List<StoreDataOffer> ChestStoreOffers()
    {
        StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s };
        return ChestOffers().Select(o => new StoreDataOffer
        {
            OfferID = ChestOfferBase + o.Chest,
            Name = Text(o.Name), Description = Text(o.Name),
            SaleItems = new List<StoreDataSaleItem>
            {
                new() { Name = Text(o.Name), Description = Text(""), EventChestGUID = o.Chest, Count = 1, FounderLevel = "", CurrencyType = eOfferEntryCurrencyType.None },
            },
            Tags = o.Tags.ToList(),
            OfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
            DiscountOfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
            Prices = new List<StoreDataPrice> { new() { CurrencyType = PaidInSkulls(o.Chest) ? ePriceCurrencyType.Skulls : ePriceCurrencyType.Gibs, Amount = o.Gibs } },
            DiscountPrices = new List<StoreDataPrice>(),
            ImageName = "", KeystoneRerollData = new List<KeystoneRerollDataForNetwork>(),
        }).ToList();
    }
    public static Dictionary<ulong, HeroInfo> Heroes { get; } = new();
    private const ulong HeroOfferBase = 5000;

    public static uint? HeroPrice(HeroInfo h) =>
        ServerConfig.Current.Progression.HeroPricesSkulls.TryGetValue(h.Name, out uint p) ? p : null;

    // First run with hero progression: give the free heroes. Heroes you already played are
    // kept too, so nothing you've been using disappears.
    public static void InitHeroes()
    {
        if (PlayerState.Current.HeroesInitialized) return;
        var starters = ServerConfig.Current.Progression.StarterHeroes;
        var played = PlayerState.Current.MapResults.Select(r => r.Hero).Concat(PlayerState.Current.Heroes.Keys).ToHashSet();
        var given = new List<string>();
        PlayerState.Mutate(p =>
        {
            foreach (HeroInfo h in Heroes.Values)
                if (starters.Any(n => string.Equals(n, h.Name, StringComparison.OrdinalIgnoreCase)) || played.Contains(h.Guid))
                {
                    if (!p.Owned.ContainsKey(h.Guid)) p.Owned[h.Guid] = new PlayerState.OwnedItem { Count = 1 };
                    given.Add(h.Name);
                }
            p.HeroesInitialized = true;
        });
        Log.Info($"Heroes: unlocked {string.Join(", ", given)}; the others are in the Store");
    }

    // One Store offer per hero that has a price ("Heroes" tab, and the Buy button on the hero card).
    public static List<StoreDataOffer> StoreOffers()
    {
        StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s };
        var offers = new List<StoreDataOffer>();
        foreach (HeroInfo h in Heroes.Values.OrderBy(h => h.Name))
        {
            uint? price = HeroPrice(h);
            if (price == null) continue;
            offers.Add(new StoreDataOffer
            {
                OfferID = HeroOfferBase + h.Guid % 100000,
                Name = Text(h.Name), Description = Text($"Unlock {h.Name}"),
                SaleItems = new List<StoreDataSaleItem>
                {
                    new() { Name = Text(h.Name), Description = Text(""), ItemGUID = h.Guid, CardGUID = h.CardGuid, Count = 1,
                            FounderLevel = "", CurrencyType = eOfferEntryCurrencyType.None },
                },
                Tags = new List<string> { "Heroes", "CardType_Character" },
                OfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                DiscountOfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                Prices = new List<StoreDataPrice> { new() { CurrencyType = ePriceCurrencyType.Skulls, Amount = price.Value } },
                DiscountPrices = new List<StoreDataPrice>(),
                ImageName = "", HasBeenPurchased = PlayerState.Current.Owned.ContainsKey(h.Guid),
                KeystoneRerollData = new List<KeystoneRerollDataForNetwork>(),
            });
        }
        return offers;
    }

    public static HeroInfo HeroForOffer(ulong offerId) =>
        Heroes.Values.FirstOrDefault(h => HeroOfferBase + h.Guid % 100000 == offerId);

    // ---------------------------------------------------------------- ownership

    public static bool Owns(ulong guid) => !IsGated(guid) || PlayerState.Current.Owned.ContainsKey(guid);

    // Inventory entry as the Dashboard should see it now.
    public static InventoryEntry Apply(InventoryEntry e)
    {
        if (!IsGated(e.InventoryProtoGUID)) return e;
        PlayerState.Current.Owned.TryGetValue(e.InventoryProtoGUID, out PlayerState.OwnedItem o);
        return new InventoryEntry
        {
            InventoryProtoGUID = e.InventoryProtoGUID, InventoryProtoType = e.InventoryProtoType,
            Count = o?.Count ?? 0, DoesOwn = o != null, AlwaysOwned = false, IsBanned = false,
            NewItem = o?.New ?? false, IsUpgradable = e.IsUpgradable,
            Strength = o?.Strength ?? 0, Slots = e.Slots,
        };
    }

    public static uint TrapStrength(ulong trap) =>
        PlayerState.Current.Owned.TryGetValue(trap, out var o) ? o.Strength : 0;

    // The starter set for a fresh account, by name (ToolName in DataMap.xml).
    public static void GrantStarterSet()
    {
        var names = ServerConfig.Current.Progression.StarterItems;
        int n = 0;
        foreach (string name in names)
        {
            Droppable d = Gated.Values.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (d == null) { Log.Warn($"Starter item \"{name}\" not found in DataMap.xml"); continue; }
            PlayerState.Current.Owned[d.Guid] = new PlayerState.OwnedItem { Count = d.IsTrap ? 0UL : 1UL };
            n++;
        }
        Log.Info($"Progression: starter set of {n} items granted");
    }

    // ---------------------------------------------------------------- chests

    public static readonly string[] TierNames = { "", "Apprentice", "War Mage", "Master", "Rift Lord" };

    // Rolls the contents of a chest from tier `bucket` (1-4) and adds them to the account.
    // Returns the award entries to show in the chest.
    public static List<BaseAwardEntry> OpenChest(uint bucket, int draws, uint skulls)
    {
        uint bit = 8u << (int)(bucket - 1);
        // Skins are sold for skulls (the Skins tab), so they don't take a draw from traps and parts.
        var pool = Gated.Values.Where(d => (d.SourceMask & bit) != 0 && d.Type != eInventoryProtoType.Skin).ToList();
        var awards = OpenFromPool(pool, draws, skulls, bucket);
        // Small chance of a bonus heroic dye you don't own yet, higher in higher tiers (an extra item;
        // skins aren't in it since they're sold for skulls).
        var chances = ServerConfig.Current.Progression.VanityDropChance;
        double chance = chances.Length == 0 ? 0 : chances[Math.Min((int)bucket, chances.Length) - 1];
        if (Rng.NextDouble() < chance)
        {
            var vanity = new[] { ChestStarterVanity, ChestGrandVanity, ChestCostume }.SelectMany(VanityPool)
                .Where(d => d.Type != eInventoryProtoType.Skin && !PlayerState.Current.Owned.ContainsKey(d.Guid)).DistinctBy(d => d.Guid).ToList();
            if (vanity.Count > 0)
            {
                Droppable v = vanity[Rng.Next(vanity.Count)];
                PlayerState.Mutate(p => p.Owned[v.Guid] = new PlayerState.OwnedItem { Count = 1, New = true });
                Log.Info($"  bonus vanity drop: {v.Name} NEW");
                awards.Insert(awards.Count(a => a is SkullsCredit), new ItemAward { AwardInventoryGUID = v.Guid, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit });
            }
        }
        return awards;
    }

    private static List<BaseAwardEntry> OpenFromPool(List<Droppable> pool, int draws, uint skulls, uint bucket)
    {
        var cfg = ServerConfig.Current.Progression;
        var awards = new List<BaseAwardEntry>();
        if (skulls > 0)
        {
            PlayerState.Mutate(p => p.Skulls += skulls);
            awards.Add(new SkullsCredit { Quantity = skulls, HardAwardType = HardAwardTypes.Skulls });
        }
        uint gibs = 0;
        for (int i = 0; i < draws && pool.Count > 0; i++)
        {
            // Traits, trinkets, guardians and other one-of items you own don't come again, nor parts you
            // have as many of as can be used; traps always can (spare cards turn into gibs, as the original).
            var owned = PlayerState.Current.Owned;
            var open = pool.Where(x => x.IsTrap
                || (x.Type == eInventoryProtoType.Part ? !owned.TryGetValue(x.Guid, out var po) || po.Count < PartCap(x.Guid) : !owned.ContainsKey(x.Guid))).ToList();
            Droppable d = Pick(open.Count > 0 ? open : pool, cfg);
            uint qty = d.IsTrap ? CardsPerDraw(d.Rarity, bucket, cfg) : 1;
            uint surplus = 0, surplusQty = 0;
            uint strength = 0;
            bool isNew = false;
            PlayerState.Mutate(p =>
            {
                isNew = !p.Owned.TryGetValue(d.Guid, out var o);
                if (isNew) p.Owned[d.Guid] = o = new PlayerState.OwnedItem { Count = 0 };
                o.New = true;
                if (d.IsTrap)
                {
                    ulong useful = CardsStillUseful(d.Guid, o.Strength, o.Count);
                    ulong keep = Math.Min(useful, qty);
                    o.Count += keep;
                    surplusQty = (uint)(qty - keep);
                    int ri = RarityIndex(d.Rarity);
                    surplus = surplusQty * (cfg.GibsPerSurplusCardByRarity.Length > ri ? cfg.GibsPerSurplusCardByRarity[ri] : 1);
                }
                else if (!isNew)
                {
                    // Parts can be used once per trap that has the slot; up to PartCopies are kept.
                    if (d.Type == eInventoryProtoType.Part && o.Count < PartCap(d.Guid)) o.Count++;
                    else { surplus = cfg.GibsPerDuplicate; surplusQty = 1; }
                }
                else o.Count = 1;
                strength = o.Strength;
            });
            // As the original: what is kept shows as the item, what is converted shows as a gibs
            // entry naming the item it replaced.
            uint kept = (uint)qty - surplusQty;
            if (kept > 0)
                awards.Add(new ItemAward
                {
                    AwardInventoryGUID = d.Guid, Quantity = kept, TrapStrength = strength,
                    HardAwardType = HardAwardTypes.ItemCredit,
                });
            if (surplus > 0)
                awards.Add(new GibsCredit { Quantity = surplus, HardAwardType = HardAwardTypes.Gibs, DebitItemGUID = d.Guid, DebitItemQuantity = surplusQty });
            gibs += surplus;
            Log.Info($"  chest draw: {d.Name}{(d.IsTrap ? $" x{qty} cards ({d.Rarity})" : "")}{(isNew ? " NEW" : "")}" +
                     (surplus > 0 ? $", {surplus} gibs for the surplus" : ""));
        }
        if (gibs > 0) PlayerState.Mutate(p => p.Gibs += gibs);
        return awards;
    }

    private static Droppable Pick(List<Droppable> pool, ServerConfig.ProgressionSettings cfg)
    {
        double Weight(Droppable d) => d.IsTrap ? d.Rarity switch
        {
            Rarity.Common => cfg.WeightCommon, Rarity.Uncommon => cfg.WeightUncommon,
            Rarity.Rare => cfg.WeightRare, _ => cfg.WeightEpic,
        } : cfg.WeightOther;
        double total = pool.Sum(Weight), roll = Rng.NextDouble() * total;
        foreach (Droppable d in pool) { roll -= Weight(d); if (roll <= 0) return d; }
        return pool[^1];
    }

    private static int RarityIndex(Rarity r) => r switch { Rarity.Common => 0, Rarity.Uncommon => 1, Rarity.Rare => 2, _ => 3 };

    // The highest chest tier your account level has unlocked (daily login and quest chests).
    public static uint HighestTier() =>
        (uint)GameData.Buckets.Where(b => PlayerState.Current.Level >= b.LevelRequired).Select(b => b.BucketID).DefaultIfEmpty(1UL).Max();

    private static uint CardsPerDraw(Rarity r, uint bucket, ServerConfig.ProgressionSettings cfg)
    {
        int i = RarityIndex(r);
        uint min = cfg.CardsMin.Length > i ? cfg.CardsMin[i] : 1, max = cfg.CardsMax.Length > i ? Math.Max(cfg.CardsMax[i], min) : min;
        // Each tier rolls in its own (overlapping) part of the range: Apprentice the bottom 40%,
        // Rift Lord the top 40%.
        double span = max - min, b = Math.Clamp(bucket, 1u, 4u);
        double lo = min + span * (b - 1) / 5, hi = min + span * (b + 1) / 5;
        return (uint)Math.Max(1, Math.Round(lo + Rng.NextDouble() * (hi - lo)));
    }

    // ---------------------------------------------------------------- results

    // Chests earned by a finished Survival match. Returns the new pending chest messages.
    public static List<PlayerState.PendingChest> ChestsForResult(ulong hero, ulong map, uint bucket, bool won, uint stars, bool firstHeroWin)
    {
        var list = new List<PlayerState.PendingChest>();
        if (!won || bucket == 0) return list;
        PlayerState.Mutate(p =>
        {
            if (firstHeroWin)
                list.Add(NewChest(p, PlayerState.ChestKind.HeroWin, bucket, hero, map, 0));
            foreach (uint s in new uint[] { 3, 5 })
                if (stars >= s && p.StarChestsEarned.Add($"{map}:{s}"))
                    list.Add(NewChest(p, PlayerState.ChestKind.Stars, bucket, hero, map, s));
            p.PendingChests.AddRange(list);
        });
        return list;
    }

    private static PlayerState.PendingChest NewChest(PlayerState p, PlayerState.ChestKind kind, uint bucket, ulong hero, ulong map, uint stars) =>
        new() { Id = ++p.LastMessageId, Kind = kind, Bucket = bucket, Hero = hero, Map = map, Stars = stars, Created = DateTime.UtcNow };

    // Hero victory chest: skulls and draws per tier (wiki). Star chests: 2/3/4/5 items.
    public static (int Draws, uint Skulls) ChestSize(PlayerState.ChestKind kind, uint bucket) => kind switch
    {
        PlayerState.ChestKind.HeroWin => (bucket switch { 1 => 2, 2 => 2, 3 => 3, _ => 4 }, 50u * bucket),
        _ => ((int)bucket + 1, 0u),
    };

    // ---------------------------------------------------------------- Dashboard messages

    // The unopened chest as an inbox message.
    public static NetworkPlayerMessage ToMessage(PlayerState.PendingChest c)
    {
        if (c.Kind == PlayerState.ChestKind.Quest) return Quests.ToMessage(c);
        if (c.Kind == PlayerState.ChestKind.Login) return DailyLogin.ToMessage(c);
        if (c.Kind == PlayerState.ChestKind.Achievement) return Achievements.ToMessage(c);
        if (c.Kind == PlayerState.ChestKind.Chaos)
            return Chaos.ToMessage(c, new List<BaseAwardEntry> { new ChestAward { EventChestGUID = c.ChestGuid, Quantity = 1, HardAwardType = HardAwardTypes.EventChest } });
        var chestEntry = new List<BaseAwardEntry> { new ChestAward { EventChestGUID = ChestGuidOf(c), Quantity = 1, HardAwardType = HardAwardTypes.EventChest } };
        // Sabotage chests: this Dashboard has no Sabotage reward message (its "Sabotage" texts are
        // never used), and as a store message the chest says "Purchased in the store". A star
        // message without a map or tier shows the chest with no caption.
        if (c.Kind == PlayerState.ChestKind.Store && c.ChestGuid == Consumables.ChestSabotageReward)
            return new NetworkStarAwardMessage
            {
                PlayerMessageID = c.Id, GameMapID = 0, GameType = eGameType.DirectSabotage, BucketID = 0, StarsAwarded = 0,
                Items = new List<BaseAwardItem> { new EventChestAward { EventChestGUID = c.ChestGuid, Awards = chestEntry } },
            };
        if (c.Kind == PlayerState.ChestKind.Store)
            return new NetworkStoreAwardMessage
            {
                PlayerMessageID = c.Id, OfferID = c.OfferId,
                Items = new List<BaseAwardItem> { new EventChestAward { EventChestGUID = c.ChestGuid, Awards = chestEntry } },
            };
        if (c.Kind == PlayerState.ChestKind.HeroWin)
            return new NetworkHeroWinAwardMessage
            {
                PlayerMessageID = c.Id, HeroGUID = c.Hero, MapGUID = c.Map,
                Items = new List<BaseAwardItem> { HeroWinItem(c, chestEntry) },
            };
        return new NetworkStarAwardMessage
        {
            PlayerMessageID = c.Id, GameMapID = c.Map, GameType = eGameType.PVEDirectSurvival, BucketID = c.Bucket, StarsAwarded = c.Stars,
            Items = new List<BaseAwardItem> { StarItem(c, chestEntry) },
        };
    }

    // The opened chest with its contents, for PlayerAwardNotification.
    public static BaseAwardItem ToOpened(PlayerState.PendingChest c, List<BaseAwardEntry> contents) => c.Kind switch
    {
        PlayerState.ChestKind.HeroWin => HeroWinItem(c, contents),
        PlayerState.ChestKind.Store or PlayerState.ChestKind.Chaos => new EventChestAward { EventChestGUID = c.ChestGuid, Awards = contents },
        PlayerState.ChestKind.Login => DailyLogin.AwardFor(c.LoginDay, contents, c.Bucket),
        PlayerState.ChestKind.Quest => Quests.ChestAward(c.QuestId, c.QuestSlot, c.Bucket, contents),
        PlayerState.ChestKind.Achievement => Achievements.Opened(c, contents),
        _ => StarItem(c, contents),
    };

    // Hero victory chests are the "hero win" chests 201-204; star chests the tier chests 1-4.
    public static ulong ChestGuidOf(PlayerState.PendingChest c) => c.Kind switch
    {
        PlayerState.ChestKind.HeroWin => 200 + c.Bucket,
        PlayerState.ChestKind.Store or PlayerState.ChestKind.Chaos => c.ChestGuid,
        _ => c.Bucket,
    };

    private static BaseAwardItem HeroWinItem(PlayerState.PendingChest c, List<BaseAwardEntry> awards) =>
        new HeroWinAwardChestItem { EventChestGUID = 200 + c.Bucket, HeroGUID = c.Hero, MapGUID = c.Map, Awards = awards };

    private static BaseAwardItem StarItem(PlayerState.PendingChest c, List<BaseAwardEntry> awards) =>
        new StarAwardChestItem
        {
            GameMapID = c.Map, GameType = eGameType.PVEDirectSurvival, BucketID = c.Bucket,
            EarnedStars = c.Stars, EventChestGUID = c.Bucket, Awards = awards,
        };
}
