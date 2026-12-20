// Player decks (loadouts), saved to decks.json next to the server so they survive restarts.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OMDU.Server;

public static class Decks
{
    public sealed class Deck
    {
        public ulong Id { get; set; }
        public ulong ProtoGuid { get; set; }
        public string Name { get; set; } = "";
        public string Icon { get; set; } = "";
        public List<Card> Cards { get; set; } = new();
    }

    public sealed class Card
    {
        public ulong ItemGuid { get; set; }
        public int Slot { get; set; }
    }

    private const ulong StarterDeckProto = 100883;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // One deck list per account, picked like PlayerState's save (see PlayerState.Activate).
    private sealed class Slot { public List<Deck> Decks = new(); public string Path; public readonly object Gate = new(); }
    private static readonly Slot DefaultSlot = new();
    private static readonly System.Threading.AsyncLocal<Slot> ActiveSlot = new();
    private static readonly Dictionary<string, Slot> Slots = new(StringComparer.OrdinalIgnoreCase);
    private static Slot S => ActiveSlot.Value ?? DefaultSlot;
    private static object Gate => S.Gate;
    private static string _path { get => S.Path; set => S.Path = value; }
    private static List<Deck> _decks { get => S.Decks; set => S.Decks = value; }

    public static void Deactivate() => ActiveSlot.Value = null;

    public static void Activate(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        lock (Slots)
        {
            if (Slots.TryGetValue(path, out Slot slot)) { ActiveSlot.Value = slot; return; }
            if (string.Equals(DefaultSlot.Path, path, StringComparison.OrdinalIgnoreCase)) { Slots[path] = DefaultSlot; ActiveSlot.Value = DefaultSlot; return; }
            slot = new Slot();
            Slots[path] = slot;
            ActiveSlot.Value = slot;
            Load(path);
        }
    }

    public static void Load(string path)
    {
        _path = System.IO.Path.GetFullPath(path);
        if (File.Exists(path))
        {
            try { _decks = JsonSerializer.Deserialize<List<Deck>>(File.ReadAllText(path)) ?? new(); }
            catch (Exception e) { Log.Error($"Could not read {path}: {e.Message}. Starting with no decks."); _decks = new(); }
        }
        if (_decks.Count == 0)
        {
            // The deck screen picks the first deck when none is selected and crashes on an
            // empty list, so every account starts with one (100883 = the PvE deck template).
            _decks.Add(StarterDeck());
            Save();
        }
        Log.Info($"Decks: {_decks.Count} loaded from {path}");
    }

    private static void Save()
    {
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_decks, Json));
        File.Move(tmp, _path, overwrite: true);
    }

    // The starter deck, filled with the starter items (config Progression.StarterDeck).
    private static Deck StarterDeck()
    {
        var deck = new Deck { Id = 1, ProtoGuid = StarterDeckProto, Name = "Starter Deck", Icon = "None" };
        foreach (var sc in ServerConfig.Current.Progression.StarterDeck)
        {
            ulong guid = Progression.Gated.Values.FirstOrDefault(d => string.Equals(d.Name, sc.Item, StringComparison.OrdinalIgnoreCase))?.Guid
                      ?? Consumables.All.Values.FirstOrDefault(c => string.Equals(c.ToolName, sc.Item, StringComparison.OrdinalIgnoreCase))?.Guid
                      ?? 0;
            if (guid == 0) { Log.Warn($"Starter deck: \"{sc.Item}\" not found in DataMap.xml"); continue; }
            deck.Cards.Add(new Card { ItemGuid = guid, Slot = sc.Slot });
        }
        return deck;
    }

    // After a full reset: just the starter deck again (the old decks are kept in a backup file).
    public static void ResetToStarter()
    {
        lock (Gate)
        {
            try { if (File.Exists(_path)) File.Copy(_path, _path + ".before-reset-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"), overwrite: true); }
            catch (Exception e) { Log.Warn($"Reset: could not back up {_path}: {e.Message}"); }
            _decks = new List<Deck> { StarterDeck() };
            Save();
        }
    }

    public static Deck Find(ulong id) { lock (Gate) return _decks.FirstOrDefault(d => d.Id == id); }
    public static ulong FirstId() { lock (Gate) return _decks.FirstOrDefault()?.Id ?? 0; }
    public static List<Deck> All() { lock (Gate) return _decks.ToList(); }

    public static void SetCards(ulong id, List<Card> cards)
    {
        lock (Gate)
        {
            Deck d = _decks.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            d.Cards = cards.ToList();
            Save();
        }
    }

    public static DeckEntry ToEntry(Deck d, List<Card> cardsOverride = null) => new()
    {
        DeckGUID = d.Id,
        DeckProtoGUID = d.ProtoGuid,
        Name = d.Name,
        DeckIcon = d.Icon,
        Locked = false,
        IsDesignerDeck = false,
        Items = (cardsOverride ?? d.Cards).Select(c => new DeckItem
        {
            InventoryProtoGUID = c.ItemGuid,
            DeckSlot = c.Slot,
            Tier = 1,
            Slots = new List<ulong>(),
        }).ToList(),
    };

    // ---------------------------------------------------------------- handlers

    // The Dashboard only refreshes its deck list from ResponsePlayerDecks, so this is also
    // pushed after every add, rename and delete.
    private static ResponsePlayerDecks DeckList(Session s)
    {
        lock (Gate)
            return new ResponsePlayerDecks
            {
                AccountSUID = s.AccountSUID,
                Decks = _decks.Select(d => ToEntry(d)).ToList(),
                EventCode = eAccountDataEventCodes.AccountDataEventCodes_None,
                Value = 0,
            };
    }

    public static IEnumerable<BotNetMessage> List(Session s, RequestPlayerDecks r)
    {
        yield return Reply.To(r, DeckList(s));
    }

    public static IEnumerable<BotNetMessage> Add(Session s, RequestPlayerAddDeck r)
    {
        Deck d;
        lock (Gate)
        {
            if (_decks.Any(x => string.Equals(x.Name, r.DeckName, StringComparison.OrdinalIgnoreCase)))
            {
                Log.Info($"Deck name already used: {r.DeckName}");
                return new[] { Reply.To(r, new ResponsePlayerAddDeck { EventCode = eAccountDataEventCodes.Failure_RequestPlayerAddDeck_DeckNameAlreadyExists }) };
            }
            d = new Deck
            {
                Id = _decks.Count == 0 ? 1 : _decks.Max(x => x.Id) + 1,
                ProtoGuid = r.DeckProtoGUID,
                Name = r.DeckName ?? "",
                Icon = r.DeckIcon ?? "",
            };
            _decks.Add(d);
            Save();
        }
        Log.Info($"Deck added: #{d.Id} \"{d.Name}\"");
        return new BotNetMessage[]
        {
            Reply.Push(s, DeckList(s)),
            Reply.To(r, new ResponsePlayerAddDeck { EventCode = eAccountDataEventCodes.Success_DeckAdded, Value = d.Id }),
        };
    }

    public static IEnumerable<BotNetMessage> Update(RequestPlayerPostDeckUpdate r)
    {
        lock (Gate)
        {
            Deck d = _decks.FirstOrDefault(x => x.Id == r.DeckGUID);
            if (d == null)
                return new[] { Reply.To(r, new ResponsePlayerPostDeckUpdate { EventCode = eDeckOperationResult.Failure_NoSuchDeck, Value = r.DeckGUID }) };
            d.Cards = (r.Items ?? new()).Select(i => new Card { ItemGuid = i.InventoryProtoGUID, Slot = (int)i.Slot }).ToList();
            if (!string.IsNullOrEmpty(r.Name)) d.Name = r.Name;
            Save();
            Log.Info($"Deck #{d.Id} \"{d.Name}\" saved with {d.Cards.Count} cards");
        }
        return new[] { Reply.To(r, new ResponsePlayerPostDeckUpdate { EventCode = eDeckOperationResult.Success_DeckDetailPosted, Value = r.DeckGUID }) };
    }

    public static IEnumerable<BotNetMessage> Detail(RequestPlayerDeckDetail r)
    {
        lock (Gate)
        {
            Deck d = _decks.FirstOrDefault(x => x.Id == r.DeckGUID);
            if (d == null)
                return new[] { Reply.To(r, new ResponsePlayerDeckDetail { DeckGUID = r.DeckGUID, EventCode = eAccountDataEventCodes.Failure_RequestPlayerDeckDetail_NoSuchDeck }) };
            return new[] { Reply.To(r, new ResponsePlayerDeckDetail
            {
                DeckGUID = d.Id,
                Items = d.Cards.Select(c => new ResponsePlayerDeckDetailEntry { InventoryItemGUID = c.ItemGuid, Slot = (uint)c.Slot }).ToList(),
                EventCode = eAccountDataEventCodes.AccountDataEventCodes_None,
            }) };
        }
    }

    public static IEnumerable<BotNetMessage> ChangeMeta(Session s, RequestPlayerChangeDeckMeta r)
    {
        lock (Gate)
        {
            Deck d = _decks.FirstOrDefault(x => x.Id == r.DeckGUID);
            if (d == null)
                return new[] { Reply.To(r, new ResponsePlayerChangeDeckMeta { EventCode = eAccountDataEventCodes.Failure_RequestPlayerChangeDeckMeta_NoSuchDeck, Value = r.DeckGUID }) };
            if (!string.IsNullOrEmpty(r.DeckName)) d.Name = r.DeckName;
            if (!string.IsNullOrEmpty(r.DeckIcon)) d.Icon = r.DeckIcon;
            Save();
            Log.Info($"Deck #{d.Id} renamed to \"{d.Name}\"");
        }
        return new BotNetMessage[]
        {
            Reply.Push(s, DeckList(s)),
            Reply.To(r, new ResponsePlayerChangeDeckMeta { EventCode = eAccountDataEventCodes.Success_DeckMetaChanged, Value = r.DeckGUID }),
        };
    }

    public static IEnumerable<BotNetMessage> Delete(Session s, RequestPlayerDeleteDeck r)
    {
        lock (Gate)
        {
            if (_decks.Count == 1 && _decks[0].Id == r.DeckGUID)
                return new[] { Reply.To(r, new ResponsePlayerDeleteDeck { EventCode = eAccountDataEventCodes.Failure_RequestPlayerDeleteDeck_CannotDeleteLastDeckOfType, Value = r.DeckGUID }) };
            int removed = _decks.RemoveAll(x => x.Id == r.DeckGUID);
            if (removed == 0)
                return new[] { Reply.To(r, new ResponsePlayerDeleteDeck { EventCode = eAccountDataEventCodes.Failure_RequestPlayerDeleteDeck_NoSuchDeck, Value = r.DeckGUID }) };
            Save();
            Log.Info($"Deck #{r.DeckGUID} deleted");
        }
        return new BotNetMessage[]
        {
            Reply.Push(s, DeckList(s)),
            Reply.To(r, new ResponsePlayerDeleteDeck { EventCode = eAccountDataEventCodes.Success_DeckDeleted, Value = r.DeckGUID }),
        };
    }
}
