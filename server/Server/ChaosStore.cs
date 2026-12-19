// Part of OMDU Revival. Free software: see LICENSE.txt.
// Chaos Trials: buying keys in the Store, rerolling a bought key, and keys found after matches.
//
// Store: one offer per difficulty in the Consumables tab's key section (tag CardType_Keystone). The
// Dashboard shows the reroll panel after a key purchase; it reads the reroll prices from the
// offer's KeystoneRerollData (entry N = the Nth reroll) and the new key from the KeystoneGrantEntry
// in the purchase notification. A reroll replaces the key's map and all its conditions.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static partial class Chaos
{
    private const ulong KeyOfferBase = 4_000_000;

    public static bool IsKeyOffer(ulong offerId) => offerId > KeyOfferBase && offerId <= KeyOfferBase + 4;
    private static uint BucketOfOffer(ulong offerId) => (uint)(offerId - KeyOfferBase);

    private static string Article(uint bucket) => bucket == 1 ? "an" : "a";

    public static uint KeyPrice(uint bucket)
    {
        uint[] prices = ServerConfig.Current.Chaos.KeySkulls;
        return prices is { Length: > 0 } ? prices[Math.Clamp((int)bucket - 1, 0, prices.Length - 1)] : 0;
    }

    public static uint RerollPrice(uint bucket, int index)
    {
        double[] f = ServerConfig.Current.Chaos.RerollPriceFractions;
        if (f == null || index < 0 || index >= f.Length) return 0;
        return (uint)Math.Round(KeyPrice(bucket) * f[index]);
    }

    public static IEnumerable<StoreDataOffer> StoreOffers()
    {
        static StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s };
        uint rerolls = ServerConfig.Current.Chaos.Rerolls;
        foreach (Template t in Templates.Values.OrderBy(t => t.Bucket))
        {
            uint price = KeyPrice(t.Bucket);
            if (price == 0) continue;
            string name = $"{BucketName(t.Bucket)} Chaos Key";
            yield return new StoreDataOffer
            {
                OfferID = KeyOfferBase + t.Bucket,
                Name = Text(name), Description = Text(""),
                SaleItems = new List<StoreDataSaleItem>
                {
                    new() { Name = Text(name), Description = Text(""), ItemGUID = t.Guid, CardGUID = t.CardGuid, Count = 1,
                            FounderLevel = "", CurrencyType = eOfferEntryCurrencyType.None },
                },
                Tags = new List<string> { "CardType_Keystone" },
                OfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                DiscountOfferAvailability = new StoreDataDateRange { StartDate = "", EndDate = "" },
                Prices = new List<StoreDataPrice> { new() { CurrencyType = ePriceCurrencyType.Skulls, Amount = price } },
                DiscountPrices = new List<StoreDataPrice>(),
                ImageName = "",
                KeystoneRerollData = Enumerable.Range(0, (int)rerolls).Select(i => new KeystoneRerollDataForNetwork
                {
                    RerollCount = (uint)i + 1,
                    Prices = new List<StoreDataPrice> { new() { CurrencyType = ePriceCurrencyType.Skulls, Amount = RerollPrice(t.Bucket, i) } },
                }).ToList(),
            };
        }
    }

    public static KeystoneGrantEntry GrantEntry(Key k) => new()
    {
        KeystoneDetailID = k.Id, TemplateProtoGUID = k.Proto, Level = k.Level, MapGUID = k.Map,
        LivesStarting = k.LivesStarting, LivesRemaining = k.LivesRemaining, RerollsRemaining = k.Rerolls,
        ModifierGUIDs = k.Mods.ToList(), Quantity = 1, HardAwardType = HardAwardTypes.NoHardAward,
    };

    public static IEnumerable<BotNetMessage> Buy(Session s, RequestVirtualCurrencyTransaction r)
    {
        uint bucket = BucketOfOffer(r.OfferID);
        uint price = KeyPrice(bucket);
        eVirtualCurrencyTransactionStatus status =
            !Templates.ContainsKey(bucket) || price == 0 ? eVirtualCurrencyTransactionStatus.OfferInvalid
            : r.CurrencyType != ePriceCurrencyType.Skulls ? eVirtualCurrencyTransactionStatus.OfferPriceMismatch
            : !Unlocked().Contains(bucket) ? eVirtualCurrencyTransactionStatus.OfferInvalid
            : PlayerState.Current.Skulls < price ? eVirtualCurrencyTransactionStatus.NotEnoughSkulls
            : eVirtualCurrencyTransactionStatus.Success;
        Key key = null;
        if (status == eVirtualCurrencyTransactionStatus.Success)
            PlayerState.Mutate(p =>
            {
                p.Skulls -= price;
                key = NewKey(p, bucket, bought: true);
            });
        Log.Info(status == eVirtualCurrencyTransactionStatus.Success
            ? $"Bought {Article(bucket)} {BucketName(bucket)} Chaos Key for {price} skulls ({PlayerState.Current.Skulls} left)"
            : $"Chaos Key purchase (offer {r.OfferID}) refused: {status}");

        var notification = new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem>(),
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = (uint)PlayerState.Current.XP, EndingXP = (uint)PlayerState.Current.XP,
            RewardPercentage = 100, GameStateID = Guid.Empty, OfferID = r.OfferID,
            SpentCurrency = ePriceCurrencyType.Skulls, SpentCost = key != null ? price : 0,
        };
        if (key != null)
        {
            notification.Items.Add(new StoreVirtualCurrencyPurchase
            {
                OfferID = r.OfferID,
                Awards = new List<BaseAwardEntry>
                {
                    new SkullsDebit { Quantity = price, HardAwardType = HardAwardTypes.DebitSkulls },
                    GrantEntry(key),
                },
            });
            // The reroll panel looks the key up in the account's list, so it has to arrive first.
            yield return Reply.Push(s, KeysPush());
            foreach (BotNetMessage m in Handlers.Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
        }
        yield return Reply.To(r, new ResponseVirtualCurrencyTransaction
        {
            Transactions = new List<VirtualCurrencyTransactionResponseEntry>
            {
                new() { OfferID = r.OfferID, Status = status, Notification = notification },
            },
        });
    }

    public static IEnumerable<BotNetMessage> Reroll(Session s, RequestKeystoneReroll r)
    {
        Key k = Find(r.KeystoneInstanceID);
        uint cfgRerolls = ServerConfig.Current.Chaos.Rerolls;
        int index = k == null ? -1 : (int)(cfgRerolls - k.Rerolls);
        uint price = k == null ? 0 : RerollPrice(k.Bucket, index);
        eKeystoneRerollStatus status =
            k == null ? eKeystoneRerollStatus.KeystoneNotFound
            : k.Rerolls == 0 || k.Level != 1 || k.Score != 0 || k.LivesRemaining != k.LivesStarting ? eKeystoneRerollStatus.KeystoneInvalidForRerolls
            : !IsKeyOffer(r.OfferID) || BucketOfOffer(r.OfferID) != k.Bucket ? eKeystoneRerollStatus.KeystoneOfferMismatch
            : r.CurrencyType != ePriceCurrencyType.Skulls ? eKeystoneRerollStatus.CurrencyMismatch
            : r.Price != price ? eKeystoneRerollStatus.KeystonePriceMismatch
            : PlayerState.Current.Skulls < price ? eKeystoneRerollStatus.NotEnoughSkulls
            : eKeystoneRerollStatus.Success;
        if (status == eKeystoneRerollStatus.Success)
        {
            PlayerState.Mutate(p =>
            {
                Key key = p.ChaosKeys.First(x => x.Id == k.Id);
                p.Skulls -= price;
                key.Rerolls--;
                key.Map = PickMap(key.Bucket, new List<ulong> { key.Map });
                key.Mods = Roll(key.Bucket, key.Level, new List<ulong>());
                key.Updated = DateTime.UtcNow;
                k = key;
            });
            Log.Info($"Chaos Key {BucketName(k.Bucket)} rerolled for {price} skulls: map {k.Map}, {string.Join(", ", k.Mods.Select(Name))} ({k.Rerolls} rerolls left)");
            yield return Reply.Push(s, KeysPush());
            foreach (BotNetMessage m in Handlers.Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
        }
        else Log.Info($"Chaos Key reroll refused: {status}");
        yield return Reply.To(r, new ResponseKeystoneReroll { Status = status, RerolledKeystoneID = r.KeystoneInstanceID });
    }

    // The player keeps the key as it is now; no more rerolls after this.
    public static ResponseAcceptKeystoneRollResult Accept(RequestAcceptKeystoneRollResult r)
    {
        bool ok = Find(r.KeystoneID) != null;
        if (ok)
            PlayerState.Mutate(p => { var k = p.ChaosKeys.First(x => x.Id == r.KeystoneID); k.Rerolls = 0; });
        return new ResponseAcceptKeystoneRollResult { ResultAccepted = ok, KeystoneID = r.KeystoneID };
    }

    // A key found after a won match in another mode: the match's difficulty when the account has
    // reached it, otherwise one it has.
    public static Key MaybeDrop(ulong map)
    {
        uint chance = ServerConfig.Current.Chaos.DropChancePercent;
        if (Templates.Count == 0 || chance == 0 || Rng.Next(100) >= chance) return null;
        var unlocked = Unlocked().Where(Templates.ContainsKey).ToList();
        if (unlocked.Count == 0) return null;
        uint bucket = (uint)GameData.BucketOf(map);
        if (!unlocked.Contains(bucket)) bucket = unlocked[Rng.Next(unlocked.Count)];
        Key key = null;
        PlayerState.Mutate(p => key = NewKey(p, bucket));
        Log.Info($"  found {Article(bucket)} {BucketName(bucket)} Chaos Key");
        return key;
    }
}
