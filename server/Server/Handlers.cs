// Request dispatch. Handlers written for this server go in the switch; anything not listed
// falls back to the handlers ported from the old emulator, and their replies pass through
// FixUp() to correct data that kept the old emulator stuck. Unanswered requests are logged.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Handlers
{
    // The five missions of campaign 1 (the Prologue: Grand Foyer, Archmage Library, Dungeon,
    // Canals, Riftmaker's Temple = NPE_1..5). The Prologue page has exactly five mission slots;
    // sending a sixth made it crash (ArgumentOutOfRangeException in InitializePrologue).
    private static readonly ulong[] PrologueMissionIds = { 1, 2, 3, 4, 5 };
    // The Prologue's two optional missions (GameSelectPage_OptionalMissions_Name_00/01): the Basic
    // Tutorial (NewbieTutorial map) and the Advanced Tutorial (the Survival tutorial map).
    private static readonly (ulong Mission, uint Map)[] PrologueOptional = { (6, 6), (7, GameData.SurvivalTutorialMapId) };

    // The trap the Prologue has you craft (Floor Spikes). Non-zero = the workshop step is done,
    // otherwise the Prologue page shows the "you unlocked a trap" workshop tutorial.
    private const ulong PrologueCraftedItem = 100040;

    // What a Dashboard may send before it has logged in.
    public static bool AllowedBeforeLogin(BotNetMessage m) => m is SteamLoginRequest or RequestValidateAccountForSteam
        or ClientPingRequest or RequestClientHandshake or RequestServerProtoData;

    public static IEnumerable<BotNetMessage> Handle(Session s, BotNetMessage msg)
    {
        s.Remember(msg);
        return msg switch
        {
            SteamLoginRequest r => Accounts.Login(s, r).Select(FixUp).ToList(),
            RequestValidateAccountForSteam r => Accounts.CreateWithNickname(s, r).ToList(),
            RequestSceneContent r => SceneContent(r),
            RequestPostLoginPackets r => PostLoginPackets(s, r),
            RequestAddTutorialProgress r => AddTutorialProgress(s, r),
            RequestMapList r => MapList(r),

            RequestPlayerDecks r => Decks.List(s, r),
            RequestPlayerAddDeck r => AddDeck(s, r),
            RequestPlayerPostDeckUpdate r => Decks.Update(r),
            RequestPlayerDeckDetail r => Decks.Detail(r),
            RequestPlayerChangeDeckMeta r => Decks.ChangeMeta(s, r),
            RequestPlayerDeleteDeck r => Decks.Delete(s, r),

            RequestDirectLobbyCreate r => Party.WithParty(s, Lobby.Create(s, r).ToList()),
            RequestCreateLobbyKeystone r => Lobby.CreateKeystone(s, r),
            RequestLobbyDeckList r => Lobby.DeckList(s, r),
            RequestLobbySelectDeck r => Lobby.SelectDeck(s, r),
            RequestLobbySelectCharacter r => Lobby.SelectCharacter(s, r),
            RequestLobbySelectPlayerSkin r => Lobby.SelectSkin(s, r),
            RequestLobbyUpdateDeck r => Lobby.UpdateDeck(s, r),
            RequestLobbySelectReady r => Lobby.SelectReady(s, r),
            RequestLobbySelectTeam r => Lobby.SelectTeam(s, r),
            RequestLobbyMap r => Lobby.SelectMap(s, r),
            RequestLobbyLockTeams r => Lobby.LockTeams(s, r),
            RequestLobbyLeave r => Lobby.Leave(s, r),

            RequestUpdateNameplate r => PlayerState.UpdateNameplate(r),
            RequestInsertPartIntoSlot r => InsertPart(s, r),
            RequestRemovePartFromSlot r => PlayerState.RemovePart(s, r),
            RequestRemoveNewInventoryFlag r => RemoveNewFlag(r),
            RequestPlayerMessages r => PlayerMessages(r),
            RequestClaimMessageItems r => ClaimChest(s, r),
            RequestUpgradeTrap r => UpgradeTrap(s, r),
            RequestReplaceQuest r => Quests.Replace(s, r),
            RequestStarAwardsEarned r => One(r, StarsEarned()),
            RequestStoreData r => One(r, new ResponseStoreData { Offers = Progression.StoreOffers().Concat(Progression.ChestStoreOffers()).Concat(Progression.SkinStoreOffers()).Concat(Consumables.StoreOffers()).Concat(Chaos.StoreOffers()).ToList() }),
            RequestVirtualCurrencyTransaction r => BuyWithSkulls(s, r),

            RequestStartCampaignMission r => StartCampaignMission(r),
            RequestOfflineTutorialStarted r => One(r, new ResponseOfflineTutorialStatus { ResponseCode = eAccountDataEventCodes.Success_OfflineTutorialProcessed }),
            RequestOfflineTutorialCompleted r => OfflineTutorialCompleted(s, r),
            RequestCurrentChallengeLeaderboardInfo r => One(r, Challenges.CurrentLeaderboard(r.PlayerCount)),
            RequestPreviousChallengeLeaderboardInfo r => One(r, Challenges.PreviousLeaderboard(r.PlayerCount)),
            RequestChallengeLeaderboardInfo r => One(r, Challenges.Leaderboard(r)),
            RequestLeaderboardInfo r => One(r, Challenges.MapLeaderboard(r)),
            RequestKeystoneLeaderboardInfo r => One(r, Chaos.Leaderboard(r)),
            RequestSabotagePlayerInfo r => One(r, Sabotage.Leaderboard(r)),
            RequestSabotageGuildInfo r => One(r, Sabotage.GuildLeaderboard(r)),
            RequestKeystoneReroll r => Chaos.Reroll(s, r),
            RequestAcceptKeystoneRollResult r => One(r, Chaos.Accept(r)),
            CurrentWeeklyChallengeViewed => ChallengeViewed(s),
            _ when Guilds.Handles(msg) => Guilds.Handle(s, msg).ToList(),
            _ when Chat.Handles(msg) => Chat.Handle(s, msg).ToList(),
            _ when Party.Handles(msg) => Party.Handle(s, msg).ToList(),
            _ when Social.Handles(msg) => Social.Handle(s, msg).ToList(),
            ServerInviteToLobby r => Lobby.Invite(s, r).ToList(),
            ResponseServerInviteToLobby r => Lobby.AnswerInvite(s, r).ToList(),
            _ => LegacyHandlers.Handle(msg).Select(FixUp).ToList(),
        };
    }

    // Requests the real server did not answer (fire-and-forget analytics etc.).
    public static bool KnownNoReply(BotNetMessage msg) =>
        msg is RequestReportTutorialProgressAnalytics || msg is RequestPostLoginPackets || msg is PlayerPresenceChanged
        || msg is RequestSendChat || msg is RequestSendLobbyChat || msg is RequestLeaveChatRoom;

    private static IEnumerable<BotNetMessage> One(BotNetMessage request, BotNetMessage response)
    {
        yield return Reply.To(request, response);
    }

    // ---------------------------------------------------------------- new handlers

    // The home page waits for content for the HomePage scene (DynamicContentReady).
    // An empty template is enough to let it start; the real tiles can be added later.
    private static IEnumerable<BotNetMessage> SceneContent(RequestSceneContent r)
    {
        yield return Reply.To(r, new ResponseSceneContent
        {
            Template = new ContentTemplate
            {
                SceneID = r.SceneID,
                TemplateID = 1,
                TemplateDefinitionID = 1,
                ContentBoxes = new List<ContentBox>(),
            },
            ContentDefinitions = new List<ContentDefinition>(),
        });
    }

    // In 2019 the server answered with progress, chat, offers, quests, achievements and
    // daily login rewards. None of these gate the home page, so for now we only log it.
    private static IEnumerable<BotNetMessage> PostLoginPackets(Session s, RequestPostLoginPackets r)
    {
        Log.Info("Post-login packets requested: sending hero/map stats, quests, daily login rewards and achievements");
        var list = new List<BotNetMessage> { Reply.Push(s, PlayerState.HeroStatsPush()), Reply.Push(s, Quests.ActivePush()) };
        list.AddRange(DailyLogin.LoginPackets(s));
        list.AddRange(Achievements.LoginPackets(s));
        list.AddRange(Challenges.LoginPackets(s));
        list.AddRange(Chaos.LoginPackets(s));
        Chat.LoggedIn(s);
        return list;
    }

    private static IEnumerable<BotNetMessage> MapList(RequestMapList r)
    {
        yield return Reply.To(r, new GameMapList { GameMaps = GameData.Maps });
    }

    // XP needed for each level. The real curve is lost; this one grows smoothly to level 100.
    // Total XP to reach a level (how the server keeps XP).
    public static ulong TotalXpFor(uint l) => l <= 1 ? 0UL : (ulong)(500 * (l - 1) + 25 * (l - 1) * (l - 1));

    // The Dashboard counts XP within the current level: its bar is (XP into the level) / (the next
    // level's entry), so each entry is the XP that level takes, not a running total.
    private static List<PacketLevelCurveEntry> LevelCurve() =>
        Enumerable.Range(1, 100).Select(l => new PacketLevelCurveEntry
        {
            Level = (uint)l,
            XP = (uint)(TotalXpFor((uint)l) - TotalXpFor((uint)Math.Max(1, l - 1))),
        }).ToList();

    // XP into the current level, as the Dashboard shows it.
    public static uint XpIntoLevel(ulong totalXp, uint level) => (uint)(totalXp - Math.Min(totalXp, TotalXpFor(level)));
    public static uint XpIntoLevel() => XpIntoLevel(PlayerState.Current.XP, PlayerState.Current.Level);

    // One entry per level; every trait slot is available from level 1.
    private static List<PacketLevelUnlock> LevelUnlocks() =>
        Enumerable.Range(1, 100).Select(l => new PacketLevelUnlock
        {
            PlayerLevel = (ushort)l,
            Title = "",
            AllowedGameType = eGameType.All,
            DefaultGameType = eGameType.PVEDirectSurvival,
            Description = "",
            Portrait = "",
            MaxTraitSlots = 10,
            // Must be a concrete award type: a plain BaseAwardItem is sent as null and the
            // Dashboard crashes on it (NullReferenceException, then a black screen).
            PlayerAward = new LevelUnlockAward(),
        }).ToList();

    // The Dashboard reports tutorial steps as you go; remember them in player.json.
    // The Dashboard only updates its own copy from PushTutorialProgress (it replaces the whole
    // list), so send the full list back after every step or it replays the tutorial next time.
    private static IEnumerable<BotNetMessage> AddTutorialProgress(Session s, RequestAddTutorialProgress r)
    {
        PlayerState.SetTutorial(r.SceneID, r.TabID, r.InProgress, r.IsComplete, r.NextSection);
        yield return Reply.To(r, new ResponseAddTutorialProgress { WasCommitted = true });
        yield return Reply.Push(s, new PushTutorialProgress { TutorialProgress = PlayerState.TutorialPackets() });
    }

    private static IEnumerable<BotNetMessage> StartCampaignMission(RequestStartCampaignMission r)
    {
        if (PlayerState.MissionStatus(r.CampaignID, r.MissionID) != eMissionStatus.Completed)
            PlayerState.SetMission(r.CampaignID, r.MissionID, eMissionStatus.Started);
        yield return Reply.To(r, new ResponseStartCampaignMission { Status = eCampaignOperationStatus.Success });
    }

    // Result of the last offline game (prologue / tutorial), reported by SpitfireOMDU.exe from the
    // game's log just before the Dashboard sends RequestOfflineTutorialCompleted.
    // Kept per PC (the launcher reports from the same PC as its Dashboard), so one player's
    // report can't decide another's.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> OfflineResults = new();
    public static void SetOfflineResult(System.Net.IPAddress from, string result) => OfflineResults[from?.ToString() ?? ""] = result;

    // The Dashboard sends this whenever a prologue/tutorial game closes, won or not. We only
    // count it as completed when the game's log does not show a loss.
    private static IEnumerable<BotNetMessage> OfflineTutorialCompleted(Session s, RequestOfflineTutorialCompleted r)
    {
        string result = OfflineResults.TryRemove(Net.V4(s.Connection.RemoteAddress)?.ToString() ?? "", out string r0) ? r0 : "unknown";
        bool done = result != "loss";
        Log.Info($"Offline game ended: map {r.GameMapID}, campaign {r.CampaignID}, mission {r.MissionID}, result {result}" +
                 (done ? " -> completed" : " -> not completed (lost)"));
        if (done)
        {
            PlayerState.Mutate(p => { if (!p.CompletedOfflineTutorialMaps.Contains(r.GameMapID)) p.CompletedOfflineTutorialMaps.Add(r.GameMapID); });
            if (r.CampaignID != 0 && r.MissionID != 0)
                PlayerState.SetMission(r.CampaignID, r.MissionID, eMissionStatus.Completed);
        }
        yield return Reply.To(r, new ResponseOfflineTutorialStatus { ResponseCode = eAccountDataEventCodes.Success_OfflineTutorialProcessed });
        yield return Reply.Push(s, CampaignProgress());
    }

    // Marks the Prologue and the Survival tutorial (map 444048, tutorial check Campaign/tab 1)
    // as completed in player.json. Only adds; never removes progress.
    public static void SkipPrologue(bool force = false)
    {
        if (force && PlayerState.Current.ReplayPrologue) PlayerState.Mutate(p => p.ReplayPrologue = false);
        if (PlayerState.Current.ReplayPrologue)
        {
            if (PrologueMissionIds.All(id => PlayerState.MissionStatus(1, id) == eMissionStatus.Completed))
                PlayerState.Mutate(p => p.ReplayPrologue = false);   // played through again
            else { Log.Info("SkipPrologue: this account was reset to replay the Prologue, so it isn't skipped"); return; }
        }
        int added = 0;
        foreach (ulong id in PrologueMissionIds)
            if (PlayerState.MissionStatus(1, id) != eMissionStatus.Completed)
            { PlayerState.SetMission(1, id, eMissionStatus.Completed); added++; }
        if (!PlayerState.TutorialPackets().Any(t => t.SceneID == eSceneID.Campaign && t.TabID == 1 && t.IsComplete))
            PlayerState.SetTutorial(eSceneID.Campaign, 1, false, true, 0);
        PlayerState.Mutate(p => { if (!p.CompletedOfflineTutorialMaps.Contains(444048)) p.CompletedOfflineTutorialMaps.Add(444048); });
        Log.Info(added > 0 ? $"SkipPrologue: marked {added} Prologue missions completed" : "SkipPrologue: Prologue already completed");
    }

    // Difficulty tiers open with account level (War Mage 11, Master 26, Rift Lord 46).
    private static void FillBucketProgress(PushPlayerBucketProgress progress)
    {
        uint level = PlayerState.Current.Level;
        var best = PlayerState.Current.MapResults.GroupBy(r => r.Map).ToDictionary(g => g.Key, g => g.Max(r => r.Stars));
        progress.Buckets = GameData.Buckets.Select(b => new PlayerBucketProgress
        {
            BucketID = b.BucketID,
            StarsObtained = (uint)b.GameMaps.Sum(m => best.TryGetValue(m, out uint st) ? st : 0),
            IsUnlocked = level >= b.LevelRequired,
        }).ToList();
        progress.CurrentBucketID = GameData.Buckets.Where(b => level >= b.LevelRequired).Select(b => b.BucketID).DefaultIfEmpty(1UL).Max();
    }

    public static PushPlayerBucketProgress BucketProgress()
    {
        var p = new PushPlayerBucketProgress();
        FillBucketProgress(p);
        return p;
    }

    // ---------------------------------------------------------------- progression

    // The Dashboard says the player has seen this week's challenge (no reply expected).
    private static IEnumerable<BotNetMessage> ChallengeViewed(Session s)
    {
        Challenges.Viewed();
        if (Challenges.Active is Challenges.Challenge c) yield return Reply.Push(s, Challenges.ProgressPush(c));
    }

    private static IEnumerable<BotNetMessage> RemoveNewFlag(RequestRemoveNewInventoryFlag r)
    {
        PlayerState.Mutate(p =>
        {
            foreach (ulong g in r.NonNewInventoryList ?? new List<ulong>())
                if (p.Owned.TryGetValue(g, out var o)) o.New = false;
        });
        yield return Reply.To(r, new ResponseRemoveNewInventoryFlag());
    }

    // Unopened chests show up in the Dashboard's inventory (the chest button).
    private static IEnumerable<BotNetMessage> PlayerMessages(RequestPlayerMessages r)
    {
        yield return Reply.To(r, new ResponsePlayerMessages
        {
            Messages = PlayerState.Current.PendingChests.Select(Progression.ToMessage).ToList(),
        });
    }

    public static PushPlayerMessages MessagesPush(IEnumerable<PlayerState.PendingChest> chests) =>
        new() { Messages = chests.Select(Progression.ToMessage).ToList() };

    // Opening a chest: roll the contents, add them, and send the chest-opening screen its contents.
    private static IEnumerable<BotNetMessage> ClaimChest(Session s, RequestClaimMessageItems r)
    {
        PlayerState.PendingChest chest = PlayerState.Current.PendingChests.FirstOrDefault(c => c.Id == r.PlayerMessageID);
        if (chest == null)
        {
            yield return Reply.To(r, new ResponseClaimMessageItems { PlayerMessageID = r.PlayerMessageID, Status = eClaimMessageItemsStatus.MessageDoesNotExist });
            yield break;
        }
        if (chest.Kind == PlayerState.ChestKind.Achievement && !Achievements.HasChest(chest))
        {
            Achievements.Claim(chest);
            yield return Reply.To(r, new ResponseClaimMessageItems { PlayerMessageID = r.PlayerMessageID, Status = eClaimMessageItemsStatus.Success });
            yield return Reply.Push(s, new PushPlayerInventoryUpdate { Items = GameData.CurrentInventory() });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
            yield break;
        }
        if ((chest.Kind == PlayerState.ChestKind.Quest || chest.Kind == PlayerState.ChestKind.Login) && chest.Bucket == 0)
        {
            uint skulls = chest.Kind == PlayerState.ChestKind.Quest ? Quests.RewardFor(chest.QuestSlot) : DailyLogin.Skulls(chest);
            PlayerState.Mutate(p => { p.Skulls += skulls; p.PendingChests.RemoveAll(c => c.Id == chest.Id); });
            Log.Info($"{(chest.Kind == PlayerState.ChestKind.Quest ? $"Quest {chest.QuestId}" : $"Daily login day {chest.LoginDay}")} reward claimed: +{skulls} skulls (now {PlayerState.Current.Skulls})");
            yield return Reply.To(r, new ResponseClaimMessageItems { PlayerMessageID = r.PlayerMessageID, Status = eClaimMessageItemsStatus.Success });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
            yield break;
        }
        List<BaseAwardEntry> contents;
        if (chest.Kind == PlayerState.ChestKind.Store)
        {
            Log.Info($"Opening {Progression.ChestName(chest)}");
            contents = Progression.OpenStoreChest(chest.ChestGuid, chest.Stars);
        }
        else if (DailyLogin.IsCardChest(chest))
        {
            Log.Info($"Opening {Progression.ChestName(chest)}");
            var pcfg = ServerConfig.Current;
            contents = Consumables.OpenCardChest((int)pcfg.Progression.LoginCardChestCards, (int)pcfg.Sabotage.ConsumableChestRareOrEpic);
        }
        else
        {
            var (draws, skulls) = chest.Kind == PlayerState.ChestKind.Chaos ? Chaos.ChestSize(chest) : Progression.ChestSize(chest.Kind, chest.Bucket);
            Log.Info($"Opening {Progression.ChestName(chest)}: {draws} draws{(skulls > 0 ? $" + {skulls} skulls" : "")}");
            contents = Progression.OpenChest(chest.Bucket, draws, skulls);
        }
        PlayerState.Mutate(p => { p.PendingChests.RemoveAll(c => c.Id == chest.Id); p.ChestsOpened++; });

        yield return Reply.To(r, new ResponseClaimMessageItems { PlayerMessageID = r.PlayerMessageID, Status = eClaimMessageItemsStatus.Success });
        yield return Reply.Push(s, new PushPlayerInventoryUpdate { Items = GameData.CurrentInventory() });
        foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
            yield return Reply.Push(s, m);
        yield return Reply.Push(s, new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem> { Progression.ToOpened(chest, contents) },
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = XpIntoLevel(), EndingXP = XpIntoLevel(),
            RewardPercentage = 100, GameStateID = Guid.Empty, ShowPostGameRewards = false,
        });
        foreach (BotNetMessage m in Achievements.Pushes(s)) yield return m;
    }

    // Store purchase with skulls (heroes).
    private static IEnumerable<BotNetMessage> BuyWithSkulls(Session s, RequestVirtualCurrencyTransaction r)
    {
        if (Chaos.IsKeyOffer(r.OfferID))
        {
            foreach (BotNetMessage m in Chaos.Buy(s, r)) yield return m;
            yield break;
        }
        if (Consumables.IsOffer(r.OfferID))
        {
            foreach (BotNetMessage m in BuyConsumable(s, r)) yield return m;
            yield break;
        }
        var chestOffer = Progression.ChestForOffer(r.OfferID);
        if (chestOffer.HasValue)
        {
            foreach (BotNetMessage m in BuyChest(s, r, chestOffer.Value.Chest, chestOffer.Value.Gibs, chestOffer.Value.Name)) yield return m;
            yield break;
        }
        var skin = Progression.SkinForOffer(r.OfferID);
        if (skin != null)
        {
            foreach (BotNetMessage m in BuySkin(s, r, skin)) yield return m;
            yield break;
        }
        Progression.HeroInfo hero = Progression.HeroForOffer(r.OfferID);
        uint price = hero == null ? 0 : Progression.HeroPrice(hero) ?? 0;
        eVirtualCurrencyTransactionStatus status =
            hero == null || price == 0 ? eVirtualCurrencyTransactionStatus.OfferInvalid
            : r.CurrencyType != ePriceCurrencyType.Skulls ? eVirtualCurrencyTransactionStatus.OfferPriceMismatch
            : PlayerState.Current.Owned.ContainsKey(hero.Guid) ? eVirtualCurrencyTransactionStatus.OfferQuantityExceeded
            : PlayerState.Current.Skulls < price ? eVirtualCurrencyTransactionStatus.NotEnoughSkulls
            : eVirtualCurrencyTransactionStatus.Success;
        if (status == eVirtualCurrencyTransactionStatus.Success)
            PlayerState.Mutate(p =>
            {
                p.Skulls -= price;
                p.Owned[hero.Guid] = new PlayerState.OwnedItem { Count = 1, New = true };
            });
        Log.Info(status == eVirtualCurrencyTransactionStatus.Success
            ? $"Bought {hero.Name} for {price} skulls ({PlayerState.Current.Skulls} left)"
            : $"Purchase of offer {r.OfferID} ({hero?.Name ?? "unknown"}) refused: {status}");

        var notification = new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem>(),
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = XpIntoLevel(), EndingXP = XpIntoLevel(),
            RewardPercentage = 100, GameStateID = Guid.Empty, OfferID = r.OfferID,
            SpentCurrency = ePriceCurrencyType.Skulls, SpentCost = status == eVirtualCurrencyTransactionStatus.Success ? price : 0,
        };
        if (status == eVirtualCurrencyTransactionStatus.Success)
            notification.Items.Add(new StoreVirtualCurrencyPurchase
            {
                OfferID = r.OfferID,
                Awards = new List<BaseAwardEntry>
                {
                    new SkullsDebit { Quantity = price, HardAwardType = HardAwardTypes.DebitSkulls },
                    new StoreOfferPurchaseItem { AwardInventoryGUID = hero.Guid, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit },
                },
            });

        if (status == eVirtualCurrencyTransactionStatus.Success)
        {
            yield return Reply.Push(s, new PushPlayerInventoryUpdate
            {
                Items = GameData.CurrentInventory().Where(i => i.InventoryProtoGUID == hero.Guid).ToList(),
            });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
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

    private static IEnumerable<BotNetMessage> BuyConsumable(Session s, RequestVirtualCurrencyTransaction r)
    {
        var (status, guid, count, price) = Consumables.Buy(r.OfferID, r.CurrencyType);
        bool ok = status == eVirtualCurrencyTransactionStatus.Success;
        var notification = new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem>(),
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = XpIntoLevel(), EndingXP = XpIntoLevel(),
            RewardPercentage = 100, GameStateID = Guid.Empty, OfferID = r.OfferID,
            SpentCurrency = ePriceCurrencyType.Skulls, SpentCost = ok ? price : 0,
        };
        if (ok)
        {
            notification.Items.Add(new StoreVirtualCurrencyPurchase
            {
                OfferID = r.OfferID,
                Awards = new List<BaseAwardEntry>
                {
                    new SkullsDebit { Quantity = price, HardAwardType = HardAwardTypes.DebitSkulls },
                    new StoreOfferPurchaseItem { AwardInventoryGUID = guid, Quantity = count, HardAwardType = HardAwardTypes.ItemCredit },
                },
            });
            yield return Reply.Push(s, new PushPlayerInventoryUpdate { Items = GameData.CurrentInventory().Where(i => i.InventoryProtoGUID == guid).ToList() });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
        }
        yield return Reply.To(r, new ResponseVirtualCurrencyTransaction
        {
            Transactions = new List<VirtualCurrencyTransactionResponseEntry> { new() { OfferID = r.OfferID, Status = status, Notification = notification } },
        });
    }

    // Store chest with gibs: it goes into the inventory (chest button) to be opened there.
    // A single skin for gibs: it is yours straight away.
    private static IEnumerable<BotNetMessage> BuySkin(Session s, RequestVirtualCurrencyTransaction r, Progression.VanityItem skin)
    {
        uint price = ServerConfig.Current.Progression.SkinPriceSkulls;
        eVirtualCurrencyTransactionStatus status =
            price == 0 ? eVirtualCurrencyTransactionStatus.OfferInvalid
            : r.CurrencyType != ePriceCurrencyType.Skulls ? eVirtualCurrencyTransactionStatus.OfferPriceMismatch
            : PlayerState.Current.Owned.ContainsKey(skin.Item.Guid) ? eVirtualCurrencyTransactionStatus.OfferQuantityExceeded
            : PlayerState.Current.Skulls < price ? eVirtualCurrencyTransactionStatus.NotEnoughSkulls
            : eVirtualCurrencyTransactionStatus.Success;
        bool ok = status == eVirtualCurrencyTransactionStatus.Success;
        if (ok)
            PlayerState.Mutate(p => { p.Skulls -= price; p.Owned[skin.Item.Guid] = new PlayerState.OwnedItem { Count = 1, New = true }; });
        Log.Info(ok ? $"Bought skin {skin.Item.Name} for {price} skulls ({PlayerState.Current.Skulls} left)" : $"Purchase of skin {skin.Item.Name} refused: {status}");
        var notification = new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem>(),
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = XpIntoLevel(), EndingXP = XpIntoLevel(),
            RewardPercentage = 100, GameStateID = Guid.Empty, OfferID = r.OfferID,
            SpentCurrency = ePriceCurrencyType.Skulls, SpentCost = ok ? price : 0,
        };
        if (ok)
        {
            notification.Items.Add(new StoreVirtualCurrencyPurchase
            {
                OfferID = r.OfferID,
                Awards = new List<BaseAwardEntry>
                {
                    new SkullsDebit { Quantity = price, HardAwardType = HardAwardTypes.DebitSkulls },
                    new StoreOfferPurchaseItem { AwardInventoryGUID = skin.Item.Guid, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit },
                },
            });
            yield return Reply.Push(s, new PushPlayerInventoryUpdate { Items = GameData.CurrentInventory().Where(i => i.InventoryProtoGUID == skin.Item.Guid).ToList() });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
        }
        yield return Reply.To(r, new ResponseVirtualCurrencyTransaction
        {
            Transactions = new List<VirtualCurrencyTransactionResponseEntry> { new() { OfferID = r.OfferID, Status = status, Notification = notification } },
        });
    }

    private static IEnumerable<BotNetMessage> BuyChest(Session s, RequestVirtualCurrencyTransaction r, ulong chest, uint gibs, string name)
    {
        bool skulls = Progression.PaidInSkulls(chest);
        ePriceCurrencyType currency = skulls ? ePriceCurrencyType.Skulls : ePriceCurrencyType.Gibs;
        eVirtualCurrencyTransactionStatus status =
            r.CurrencyType != currency ? eVirtualCurrencyTransactionStatus.OfferPriceMismatch
            : skulls && PlayerState.Current.Skulls < gibs ? eVirtualCurrencyTransactionStatus.NotEnoughSkulls
            : !skulls && PlayerState.Current.Gibs < gibs ? eVirtualCurrencyTransactionStatus.NotEnoughGibs
            : eVirtualCurrencyTransactionStatus.Success;
        PlayerState.PendingChest pc = null;
        if (status == eVirtualCurrencyTransactionStatus.Success)
        {
            PlayerState.Mutate(p => { if (skulls) p.Skulls -= gibs; else p.Gibs -= gibs; });
            pc = Progression.AddStoreChest(chest, r.OfferID);
        }
        Log.Info(status == eVirtualCurrencyTransactionStatus.Success
            ? $"Bought a {name} for {gibs} {(skulls ? "skulls" : "gibs")} ({(skulls ? PlayerState.Current.Skulls : PlayerState.Current.Gibs)} left)"
            : $"Purchase of {name} refused: {status}");
        var notification = new PlayerAwardNotification
        {
            Items = new List<BaseAwardItem>(),
            StartingLevel = PlayerState.Current.Level, EndingLevel = PlayerState.Current.Level,
            StartingXP = XpIntoLevel(), EndingXP = XpIntoLevel(),
            RewardPercentage = 100, GameStateID = Guid.Empty, OfferID = r.OfferID,
            SpentCurrency = currency, SpentCost = status == eVirtualCurrencyTransactionStatus.Success ? gibs : 0,
        };
        if (pc != null)
        {
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
            yield return Reply.Push(s, MessagesPush(new[] { pc }));
        }
        yield return Reply.To(r, new ResponseVirtualCurrencyTransaction
        {
            Transactions = new List<VirtualCurrencyTransactionResponseEntry> { new() { OfferID = r.OfferID, Status = status, Notification = notification } },
        });
    }

    // Workshop "Upgrade": cards + skulls from the game's own recipes.
    private static IEnumerable<BotNetMessage> UpgradeTrap(Session s, RequestUpgradeTrap r)
    {
        ulong trap = r.TrapProtoGUID;
        PlayerState.Current.Owned.TryGetValue(trap, out var owned);
        eCraftingOperationStatus status;
        uint newTier = (owned?.Strength ?? 0) + 1;
        var cost = owned == null ? null : Progression.UpgradeCost(trap, owned.Strength + 2);
        if (owned == null || cost == null) status = eCraftingOperationStatus.InvalidRecipe;
        else if (owned.Count < cost.Value.Cards) status = eCraftingOperationStatus.NotEnoughComponents;
        else if (PlayerState.Current.Skulls < cost.Value.Skulls) status = eCraftingOperationStatus.NotEnoughSoftCurrency;
        else
        {
            PlayerState.Mutate(p =>
            {
                p.Skulls -= cost.Value.Skulls;
                owned.Count -= cost.Value.Cards;
                owned.Strength++;
            });
            newTier = owned.Strength + 1;
            status = eCraftingOperationStatus.Success;
        }
        string name = Progression.Gated.TryGetValue(trap, out var d) ? d.Name : trap.ToString();
        Log.Info(status == eCraftingOperationStatus.Success
            ? $"Upgraded {name} to tier {newTier} (-{cost.Value.Cards} cards, -{cost.Value.Skulls} skulls)"
            : $"Upgrade of {name} refused: {status}");
        yield return Reply.To(r, new ResponseUpgradeTrap
        {
            TrapGUID = trap, TrapTier = newTier, WasTrapUpgraded = status == eCraftingOperationStatus.Success, Status = status,
        });
        if (status == eCraftingOperationStatus.Success)
        {
            yield return Reply.Push(s, new PushPlayerInventoryUpdate
            {
                Items = GameData.CurrentInventory().Where(i => i.InventoryProtoGUID == trap).ToList(),
            });
            foreach (BotNetMessage m in Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                yield return Reply.Push(s, m);
            foreach (BotNetMessage m in Quests.AddAndPush(s, new Quests.Progress { Upgrades = 1, TrapsToTier3 = newTier >= 3 ? 1u : 0u }))
                yield return m;
            foreach (BotNetMessage m in Achievements.Pushes(s)) yield return m;
        }
    }

    // Best stars per map, for the map list and the map details.
    public static ResponseStarAwardsEarnedList StarsEarned() => new()
    {
        EarnedStars = PlayerState.Current.MapResults.GroupBy(r => r.Map)
            .Select(g => new StarAwardEarnedEntry { GameMapID = g.Key, StarAwardsEarned = (int)g.Max(r => r.Stars) })
            .Where(e => e.StarAwardsEarned > 0).ToList(),
    };

    public static PushStarAwardEarnedEntry StarsPush(ulong map) => new()
    {
        EarnedStar = new StarAwardEarnedEntry
        {
            GameMapID = map,
            StarAwardsEarned = (int)PlayerState.Current.MapResults.Where(r => r.Map == map).Select(r => r.Stars).DefaultIfEmpty(0u).Max(),
        },
    };

    // Parts and loadouts count towards quests.
    private static IEnumerable<BotNetMessage> InsertPart(Session s, RequestInsertPartIntoSlot r)
    {
        var replies = PlayerState.InsertPart(s, r).ToList();
        bool ok = replies.OfType<ResponseInsertPartIntoSlot>().Any(x => x.WasPartInserted) && r.PartProtoGUID != 0;
        if (ok) replies.AddRange(Quests.AddAndPush(s, new Quests.Progress { PartsSocketed = 1 }));
        if (ok) replies.AddRange(Achievements.Pushes(s));
        return replies;
    }

    private static IEnumerable<BotNetMessage> AddDeck(Session s, RequestPlayerAddDeck r)
    {
        var replies = Decks.Add(s, r).ToList();
        if (replies.OfType<ResponsePlayerAddDeck>().Any(x => x.EventCode == eAccountDataEventCodes.Success_DeckAdded))
            replies.AddRange(Quests.AddAndPush(s, new Quests.Progress { DecksCreated = 1 }));
        return replies;
    }

    public static bool PrologueDone() =>
        PrologueMissionIds.All(id => PlayerState.MissionStatus(1, id) == eMissionStatus.Completed);

    public static PushPlayerCampaignProgress CampaignProgress()
    {
        var p = new PushPlayerCampaignProgress { CampaignID = 1 };
        FillCampaignProgress(p);
        return p;
    }

    private static void FillCampaignProgress(PushPlayerCampaignProgress progress)
    {
        progress.MissionProgress = PrologueMissionIds.Concat(PrologueOptional.Select(o => o.Mission))
            .Select(id => (id, st: PlayerState.MissionStatus(1, id)))
            .Where(x => x.st != eMissionStatus.None)
            .Select(x => new PlayerMissionProgressForNetwork
            {
                CampaignID = 1, MissionID = x.id, DeckID = 1,
                StarsEarned = x.st == eMissionStatus.Completed ? 3 : 0,
                Status = x.st,
            }).ToList();
        bool prologueDone = PrologueMissionIds.All(id => PlayerState.MissionStatus(1, id) == eMissionStatus.Completed);
        progress.IsSurvivalUnlocked = prologueDone;
        progress.IsSiegeUnlocked = prologueDone;
        // The workshop "craft a trap" step needs server crafting we don't have; treat it as done.
        progress.IsWorkshopTaskComplete = true;
        progress.CraftedItemGUID = PrologueCraftedItem;
    }

    // Level for an XP total on the level curve.
    public static ulong XpForLevel(uint level) => TotalXpFor(Math.Clamp(level, 1u, 100u));

    public static uint LevelForXp(ulong xp) =>
        (uint)Enumerable.Range(1, 100).Where(l => TotalXpFor((uint)l) <= xp).DefaultIfEmpty(1).Max();

    // Every tutorial, for every scene and tab, marked as finished. The client looks progress up
    // by (scene, tab); e.g. the Survival tutorial check is (Campaign, tab 1), and a missing
    // entry counts as "not done", which makes the home page auto-launch that tutorial.
    private static List<PacketTutorialProgress> AllTutorialsComplete() =>
        Enum.GetValues<eSceneID>()
            .SelectMany(scene => Enumerable.Range(0, 8).Select(tab => new PacketTutorialProgress
            {
                SceneID = scene,
                InProgress = false,
                IsComplete = true,
                NextSection = 0,
                TabID = (ulong)tab,
            }))
            .ToList();

    // ---------------------------------------------------------------- fix-ups

    private static BotNetMessage FixUp(BotNetMessage m)
    {
        ServerConfig cfg = ServerConfig.Current;
        switch (m)
        {
            case ResponseDashboardConfigs configs:
                configs.TrapTiers = GameData.TrapTiers();
                configs.SabotageUnlockAchievementGUID = Achievements.SabotageUnlockId;
                break;

            case ResponseBattlegroundBuckets buckets:
                buckets.Buckets = GameData.Buckets;
                break;
            case ResponseSabotageBuckets sabotage:
                sabotage.Buckets = GameData.SabotageBuckets;
                break;

            // The account's real Chaos Keys instead of the old emulator's placeholder key.
            case PushPlayerKeystone keys:
                keys.Keystones = Chaos.KeysPush().Keystones;
                break;

            case ResponseLevelCurve curve:
                curve.LevelCurve = LevelCurve();
                break;

            case ResponseLevelUnlocks unlocks:
                unlocks.Unlocks = LevelUnlocks();
                break;

            case SteamLoginResponse login:
                if (login.Status != eAuthLoginUserStatus.AuthLoginUserStatus_Success) break;
                login.Username = Accounts.CurrentName;
                login.GuildID = Guilds.MyId; login.GuildName = Guilds.MyName; login.GuildTag = Guilds.MyTag;
                break;

            case ResponseGuildCreationRequirements req:
                var fresh = Guilds.Requirements();
                req.CreationRequirements = fresh.CreationRequirements;
                req.GuildCreationRegexes = fresh.GuildCreationRegexes;
                break;

            case PushPlayerAccount acct:
                acct.Name = Accounts.CurrentName;
                acct.AccountSUID = Accounts.CurrentSuid;
                acct.PlayerLevel = PlayerState.Current.Level;
                acct.ExperiencePoints = XpIntoLevel();
                acct.SoftCurrency = (uint)PlayerState.Current.Skulls;   // the Dashboard shows SoftCurrency as Skulls
                acct.HardCurrency = (uint)PlayerState.Current.Gold;
                acct.GibsCurrency = (uint)PlayerState.Current.Gibs;
                acct.IsRobotEmployee = false;
                acct.IsDeckEditorAvailable = true;
                acct.Avatar = PlayerState.Current.Avatar;
                acct.Badge = PlayerState.Current.Badge;
                acct.Background = PlayerState.Current.Background;
                acct.Title = PlayerState.Current.Title;
                acct.GuildID = Guilds.MyId; acct.GuildName = Guilds.MyName; acct.GuildTag = Guilds.MyTag;
                acct.PlayerMMR = new List<MMREntry> { Sabotage.Entry(PlayerState.Current) };
                break;

            // The Sabotage rank table (the old emulator's was empty).
            case PushSabotageRankingDefinition ranking:
                ranking.SabotageTierRankingDefinitions = Sabotage.Ranking().SabotageTierRankingDefinitions;
                break;

            case PushPlayerInventoryUpdate inv:
                inv.Items = GameData.CurrentInventory();
                break;

            case PushPlayerBucketProgress progress:
                FillBucketProgress(progress);
                break;

            case ResponseCampaignDefinitions defs:
                foreach (PacketCampaign c in defs.Campaigns.Where(c => c.CampaignID == 1))
                {
                    if (c.SequentialMissions.Count > PrologueMissionIds.Length)
                        c.SequentialMissions.RemoveRange(PrologueMissionIds.Length, c.SequentialMissions.Count - PrologueMissionIds.Length);
                    for (int i = 0; i < c.SequentialMissions.Count; i++)
                        c.SequentialMissions[i].MissionID = PrologueMissionIds[i];
                    c.NonSequentialMissions = PrologueOptional.Select(o => new PacketCampaignMission
                    {
                        MissionID = o.Mission, PrerequisiteMissionID = PrologueMissionIds[0], GameMapID = o.Map,  // unlocks after Grand Foyer
                        GameType = eGameType.Tutorial, NameLocKey = "",
                        MissionDecks = new List<PacketDeckContents>(), CraftableItems = new List<ulong>(),
                        MissionAwards = new List<BaseAwardItem>(),
                    }).ToList();
                }
                break;

            case PushPlayerCampaignProgress progress:
                FillCampaignProgress(progress);
                break;

            case PushTutorialProgress tutorial:
                tutorial.TutorialProgress = PlayerState.TutorialPackets();
                break;
        }
        return m;
    }
}
