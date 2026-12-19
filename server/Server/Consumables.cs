// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Consumables as in the original (wiki, Consumables):
//  * Survival potions and scrolls are bought in packs with skulls and used up in matches.
//    Two can be equipped; each has a per-match limit (UsageLimit in DataMap.xml).
//  * Infinite (gold, ∞) versions never run out but keep the per-match limit. The ∞ Guardian
//    Potion was sold in the Store (1500 gold; here skulls). The ∞ Unchained and ∞ Rift scrolls and
//    the ∞ Sabotage cards were Sabotage achievement rewards, so they wait for Sabotage.
//  * Sabotage cards (spells, minions, bosses): the basic ones every player had are infinite
//    (HeadToHeadInfinite in DataMap.xml); the rest came from Consumable Chests, also Sabotage.
//
// After a match the launcher reports how often each of the two consumable slots was used
// (ConsumableUses0/1, read from the hero's useable state), and that many are taken off.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Consumables
{
    public sealed class Info
    {
        public ulong Guid, CardGuid;
        public string Type = "";          // Potions, Scrolls, Spells, Minions, Bosses
        public bool Infinite;             // gold ∞ version, or a basic Sabotage card
        public bool Sabotage => Type is "Spells" or "Minions" or "Bosses";
    }

    // Store packs (wiki prices, skulls): count per pack and price.
    public static readonly (ulong Guid, string Name, uint Count, uint Price)[] Packs =
    {
        (100962, "Health Potion", 50, 450),
        (101731, "Mana Potion", 25, 300),
        (100960, "Luck Potion", 25, 300),
        (100959, "Rage Potion", 25, 300),
        (100963, "Speed Potion", 25, 300),
        (101726, "Caffeination Potion", 15, 300),
        (101775, "Experience Potion", 5, 450),
        (100961, "Guardian Potion", 5, 450),
        (101774, "Discount Scroll", 5, 300),
        (100964, "Empty Rift Scroll", 5, 450),
        (100965, "Invulnerability Scroll", 5, 300),
        (100966, "Repair Scroll", 5, 300),
        (100967, "Resurrection Scroll", 5, 300),
        (101734, "Slow Scroll", 5, 300),
        (100968, "Unchained Scroll", 5, 450),
    };
    public const ulong InfiniteGuardianPotion = 102222;
    public const ulong HealthPotion = 100962, ManaPotion = 101731;
    private const ulong OfferBase = 3_000_000;

    public static Dictionary<ulong, Info> All { get; private set; } = new();

    public static void Load()
    {
        string path = Path.Combine(ServerConfig.Current.DashboardDataPath, "Resources", "DataMap.xml");
        if (!File.Exists(path)) return;
        XElement sec = XDocument.Load(path).Root?.Element("Consumables");
        if (sec == null) return;
        All = sec.Elements("RDBConsumable").Select(e => new Info
        {
            Guid = (ulong)e.Element("GUID"),
            CardGuid = ulong.TryParse((string)e.Element("CardGUID"), out ulong c) ? c : 0,
            Type = ((string)e.Element("ConsumableType") ?? "").Trim(),
            Infinite = string.Equals(((string)e.Element("HeadToHeadInfinite") ?? "").Trim(), "true", StringComparison.OrdinalIgnoreCase),
        }).ToDictionary(i => i.Guid);
        Log.Info($"Consumables: {All.Count} ({All.Values.Count(i => !i.Sabotage)} potions and scrolls, " +
                 $"{All.Values.Count(i => i.Sabotage && i.Infinite)} basic Sabotage cards)");
    }

    // ---------------------------------------------------------------- stock

    // First start with this version: a fresh account gets the starter stock (one pack each of
    // Health and Mana Potions); an existing save starts at zero (the old "99 of everything" ends).
    public static void Init(bool freshAccount)
    {
        if (PlayerState.Current.ConsumablesVersion >= 1) return;
        PlayerState.Mutate(p =>
        {
            p.Consumables = new Dictionary<ulong, uint>();
            if (freshAccount)
                foreach (var (guid, count) in ServerConfig.Current.Progression.StarterConsumables)
                    p.Consumables[guid] = count;
            p.ConsumablesVersion = 1;
        });
        Log.Info(freshAccount ? "Consumables: starter stock given (" + string.Join(", ", PlayerState.Current.Consumables.Select(kv => $"{Name(kv.Key)} x{kv.Value}")) + ")"
                              : "Consumables: stock starts at zero (buy packs in the Store)");
    }

    public static string Name(ulong guid) => Packs.FirstOrDefault(p => p.Guid == guid).Name ?? guid.ToString();
    public static uint Count(ulong guid) => PlayerState.Current.Consumables.TryGetValue(guid, out uint n) ? n : 0;

    // How many uses this match may have: the per-match limit, or fewer if the stock is low.
    public static int UsesForMatch(ulong guid, int limit)
    {
        if (!All.ContainsKey(guid)) return limit;
        if (IsOwnedInfinite(guid)) return limit;
        return (int)Math.Min((uint)limit, Count(guid));
    }

    // Whether the current account may take this consumable into a match.
    public static bool Owns(ulong guid) => IsOwnedInfinite(guid) || Count(guid) > 0;

    private static bool IsOwnedInfinite(ulong guid) =>
        All.TryGetValue(guid, out var i) && i.Infinite && (FreeSabotage(i) || PlayerState.Current.Owned.ContainsKey(guid));

    // Infinite Sabotage cards everyone has, apart from the ones that are achievement rewards.
    private static bool FreeSabotage(Info i) => i.Sabotage && !Achievements.RewardItems.Contains(i.Guid);

    // Inventory entry as the Dashboard should see it.
    public static InventoryEntry Apply(InventoryEntry e)
    {
        if (e.InventoryProtoType != eInventoryProtoType.Consumable || !All.TryGetValue(e.InventoryProtoGUID, out Info info)) return e;
        bool own; ulong count;
        if (info.Infinite) { own = FreeSabotage(info) || PlayerState.Current.Owned.ContainsKey(info.Guid); count = own ? 1UL : 0UL; }
        else if (info.Sabotage) { own = false; count = 0; }      // from Consumable Chests: comes with Sabotage
        else { count = Count(info.Guid); own = count > 0; }
        return new InventoryEntry
        {
            InventoryProtoGUID = e.InventoryProtoGUID, InventoryProtoType = e.InventoryProtoType,
            Count = count, DoesOwn = own, AlwaysOwned = false, IsBanned = false, NewItem = false,
            IsUpgradable = false, Strength = 0, Slots = e.Slots,
        };
    }

    // After a match: take off what was used in each slot.
    public static void Consume(ulong[] slots, MatchStats stats)
    {
        if (slots == null) return;
        var used = new List<string>();
        PlayerState.Mutate(p =>
        {
            for (int i = 0; i < slots.Length && i < 2; i++)
            {
                ulong guid = slots[i];
                if (guid == 0 || !stats.Has($"ConsumableUses{i}")) continue;
                uint n = stats.U($"ConsumableUses{i}");
                if (n == 0) continue;
                if (IsOwnedInfinite(guid)) { used.Add($"{Name(guid)} x{n} (infinite)"); continue; }
                uint have = p.Consumables.GetValueOrDefault(guid);
                p.Consumables[guid] = have > n ? have - n : 0;
                used.Add($"{Name(guid)} x{n} ({p.Consumables[guid]} left)");
            }
        });
        if (used.Count > 0) Log.Info("Consumables used: " + string.Join(", ", used));
    }

    // ---------------------------------------------------------------- store

    public static List<StoreDataOffer> StoreOffers()
    {
        StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s };
        var offers = new List<StoreDataOffer>();
        void Add(ulong guid, string name, uint count, uint price, bool owned)
        {
            if (price == 0 || !All.TryGetValue(guid, out Info info)) return;
            offers.Add(new StoreDataOffer
            {
                OfferID = OfferBase + guid,
                Name = Text(count > 1 ? $"{name} x{count}" : name), Description = Text(""),
                SaleItems = new List<StoreDataSaleItem>
                {
                    new() { Name = Text(name), Description = Text(""), ItemGUID = guid, CardGUID = info.CardGuid, Count = count,
                            FounderLevel = "", CurrencyType = eOfferEntryCurrencyType.None },
                },
                Tags = new List<string> { "CardType_Consumable" },
                OfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                DiscountOfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                Prices = new List<StoreDataPrice> { new() { CurrencyType = ePriceCurrencyType.Skulls, Amount = price } },
                DiscountPrices = new List<StoreDataPrice>(),
                ImageName = "", HasBeenPurchased = owned,
                KeystoneRerollData = new List<KeystoneRerollDataForNetwork>(),
            });
        }
        foreach (var p in Packs) Add(p.Guid, p.Name, p.Count, p.Price, false);
        Add(InfiniteGuardianPotion, "Infinite Guardian Potion", 1, ServerConfig.Current.Progression.InfiniteGuardianPotionSkulls,
            PlayerState.Current.Owned.ContainsKey(InfiniteGuardianPotion));
        return offers;
    }

    public static bool IsOffer(ulong offerId) => offerId > OfferBase && offerId < OfferBase + 1_000_000 && All.ContainsKey(offerId - OfferBase);

    // Buys an offer. Returns the status and, on success, the item, how many and the price.
    public static (eVirtualCurrencyTransactionStatus Status, ulong Guid, uint Count, uint Price) Buy(ulong offerId, ePriceCurrencyType currency)
    {
        ulong guid = offerId - OfferBase;
        bool infinite = guid == InfiniteGuardianPotion;
        var pack = Packs.FirstOrDefault(p => p.Guid == guid);
        uint price = infinite ? ServerConfig.Current.Progression.InfiniteGuardianPotionSkulls : pack.Price;
        uint count = infinite ? 1 : pack.Count;
        var status = price == 0 || (!infinite && pack.Guid == 0) ? eVirtualCurrencyTransactionStatus.OfferInvalid
            : currency != ePriceCurrencyType.Skulls ? eVirtualCurrencyTransactionStatus.OfferPriceMismatch
            : infinite && PlayerState.Current.Owned.ContainsKey(guid) ? eVirtualCurrencyTransactionStatus.OfferQuantityExceeded
            : PlayerState.Current.Skulls < price ? eVirtualCurrencyTransactionStatus.NotEnoughSkulls
            : eVirtualCurrencyTransactionStatus.Success;
        if (status == eVirtualCurrencyTransactionStatus.Success)
            PlayerState.Mutate(p =>
            {
                p.Skulls -= price;
                if (infinite) p.Owned[guid] = new PlayerState.OwnedItem { Count = 1, New = true };
                else p.Consumables[guid] = p.Consumables.GetValueOrDefault(guid) + count;
            });
        Log.Info(status == eVirtualCurrencyTransactionStatus.Success
            ? $"Bought {(infinite ? "Infinite Guardian Potion" : $"{pack.Name} x{count}")} for {price} skulls ({PlayerState.Current.Skulls} left)"
            : $"Purchase of consumable offer {offerId} refused: {status}");
        return (status, guid, count, price);
    }
}
