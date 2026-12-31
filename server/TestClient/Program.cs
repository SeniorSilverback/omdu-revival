using System.Linq;
// Mimics the Dashboard's RDBSocket using the public key that was patched into Assembly-CSharp.dll.
using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NetworkProtocols;

byte[] dll = File.ReadAllBytes(args[0]);
string all = Encoding.Unicode.GetString(dll);
string xml = Regex.Match(all, "<RSAKeyValue>.*?</RSAKeyValue>").Value;
using var rsa = RSA.Create(); rsa.FromXmlString(xml);

byte[] key = RandomNumberGenerator.GetBytes(32), iv = RandomNumberGenerator.GetBytes(16);
var tcp = new TcpClient(Environment.GetEnvironmentVariable("OMDU_HOST") ?? "127.0.0.1", 2302); var s = tcp.GetStream();
bool enc = false;
ulong lobbyId = 0; int joinKey = 0; ulong guildInvite = 0, guildApp = 0; System.Collections.Generic.List<KeystoneDetailPacket> keys = new(); ulong boughtKey = 0; decimal skulls = 0; var allMsgs = new System.Collections.Generic.HashSet<ulong>(); var sabChests = new System.Collections.Generic.HashSet<ulong>();
var achMsgs = new System.Collections.Generic.HashSet<ulong>(); var rooms = new System.Collections.Generic.Dictionary<eChatRoomType, ulong>(); PacketChallenge challenge = null; ulong inviteLobby = 0; ulong inviteParty = 0;

void Send(BotNetMessage m) {
    byte[] d = m.SerializeMessage();
    if (enc) { using var a = Aes.Create(); a.Key = key; d = a.EncryptCbc(d, iv, PaddingMode.PKCS7); }
    s.Write(BitConverter.GetBytes((uint)d.Length)); s.Write(d);
    if (m is RequestSecurityHandshake) enc = true;
}
void Drain(int ms) {
    tcp.ReceiveTimeout = ms;
    try { while (true) {
        byte[] h = new byte[4]; s.ReadExactly(h);
        byte[] d = new byte[BitConverter.ToUInt32(h, 0) & 0xFEFFFFFF]; s.ReadExactly(d);
        using var a = Aes.Create(); a.Key = key; d = a.DecryptCbc(d, iv, PaddingMode.PKCS7);
        var m = MessageUtil.Deserialize(d);
        Console.WriteLine("client got: " + m.GetType().Name);
        if (m is PushPlayerCampaignProgress p) Console.WriteLine("   missions completed: " + p.MissionProgress.FindAll(x => x.Status == eMissionStatus.Completed).Count + " ids " + string.Join(",", p.MissionProgress.ConvertAll(x => x.MissionID)));
        if (m is ResponseCampaignDefinitions c) Console.WriteLine("   campaign mission ids: " + string.Join(",", c.Campaigns[0].SequentialMissions.ConvertAll(x => x.MissionID)));
        if (m is GameMapList gm) Console.WriteLine($"   maps: {gm.GameMaps.Count}, e.g. {gm.GameMaps[0].MapDisplayName} ({gm.GameMaps[0].MapName}, {gm.GameMaps[0].SplashImage})");
        if (m is PushPlayerInventoryUpdate inv) Console.WriteLine($"   inventory items: {inv.Items.Count}");
        if (m is PushPlayerAccount pa) Console.WriteLine($"   account: {pa.Name} level {pa.PlayerLevel} gold {pa.SoftCurrency}");
        if (m is ResponseBattlegroundBuckets bb) Console.WriteLine("   buckets: " + string.Join(" | ", bb.Buckets.ConvertAll(b => b.BucketID + ":" + b.GameMaps.Count + " maps")));
        if (m is ResponsePlayerAddDeck ad) Console.WriteLine($"   add deck: {ad.EventCode} id {ad.Value}");
        if (m is ResponsePlayerDecks pd) Console.WriteLine($"   decks: {pd.Decks.Count} " + string.Join(",", pd.Decks.ConvertAll(d => d.Name + "[" + d.Items.Count + " cards]")));
        if (m is ResponsePlayerDeleteDeck dd) Console.WriteLine($"   delete deck: {dd.EventCode}");
        if (m is PushPlayerInventoryUpdate inv2) { var t = inv2.Items.Find(x => x.InventoryProtoGUID == 100517); if (t != null) Console.WriteLine($"   trap 100517: upgradable {t.IsUpgradable} strength {t.Strength} slots [{string.Join(",", t.Slots)}]"); }
        if (m is ResponseDashboardConfigs dc) Console.WriteLine($"   trap tiers: {dc.TrapTiers.Count}");
        if (m is ResponseInsertPartIntoSlot ip) Console.WriteLine($"   part inserted: {ip.WasPartInserted}");
        if (m is ResponseUpdateNameplate un) Console.WriteLine($"   nameplate: {un.Status}");
        if (m is PushPlayerAccount pa2) Console.WriteLine($"   avatar {pa2.Avatar} badge {pa2.Badge}");
        if (m is PushLobbyJoined lj) { lobbyId = lj.LobbyID; Console.WriteLine($"   joined lobby {lj.LobbyID}"); }
        if (m is PushActiveChallenge ac) { challenge = ac.Challenge; Console.WriteLine($"   CHALLENGE {ac.Challenge.ChallengeID}: map {ac.Challenge.GameMapID}, heroes {string.Join(",", ac.Challenge.AllowedHeroes)}, {ac.Challenge.Deck.DeckItems.Count} items, from {ac.Challenge.ChallengeStartDate:u}"); }
        if (m is PushPlayerChallengeProgress cp) Console.WriteLine($"   challenge {cp.ChallengeID} progress: {cp.Status}, {cp.StarsEarned} stars, viewed {cp.ViewedChallenge}");
        if (m is ResponseLobbyDeckList ldl) Console.WriteLine($"   lobby decks: {string.Join(" | ", ldl.Decks.Select(d => $"{d.Name} ({d.Items.Count} items, slots {string.Join(",", d.Items.Select(i => i.DeckSlot))})"))}");
        if (m is DataGameResults gr) Console.WriteLine($"   RESULTS: score {gr.PVEScore}, stars {gr.StarsEarned}, waves {gr.PVEMaxWaveReached}; player score {gr.TeamStats?.FirstOrDefault()?.PlayerStats?.FirstOrDefault()?.Score} kill {gr.TeamStats?.FirstOrDefault()?.PlayerStats?.FirstOrDefault()?.KillScore} combo {gr.TeamStats?.FirstOrDefault()?.PlayerStats?.FirstOrDefault()?.ComboBonusScore} time x{gr.TeamStats?.FirstOrDefault()?.PlayerStats?.FirstOrDefault()?.TimeBonusScoreMultiplier}");
        if (m is ResponseLeaderboardInfo ml) Console.WriteLine($"   map leaderboard: {ml.Status} {string.Join(", ", ml.PlayerList.Select(x => $"#{x.Rank} {x.Username} [{x.GuildTag}] {x.Score} {x.StarsEarned}* wave {x.Wave} {x.PlayedOn}"))}");
        if (m is ResponseChallengeLeaderboardInfo cl) Console.WriteLine($"   challenge leaderboard: {cl.Status} {string.Join(", ", cl.PlayerList.Select(x => $"#{x.Rank} {x.Username} {x.Score} {x.StarsEarned}*"))}");
        if (m is ResponseCurrentChallengeLeaderboardInfo cc) Console.WriteLine($"   current challenge board: {cc.Status} #{cc.Player?.Rank} {cc.Player?.Score} (challenge {cc.CurrentChallengeDefinition?.ChallengeID}, map {cc.CurrentChallengeDefinition?.GameMapID})");
        if (m is ResponsePreviousChallengeLeaderboardInfo pc) Console.WriteLine($"   previous challenge board: {pc.Status} (challenge {pc.PreviousChallengeDefinition?.ChallengeID})");
        if (m is DataLobbyDetail ld) Console.WriteLine($"   lobby: {ld.CurrentState} hero {ld.Members[0].SelectedCharacter} deck {ld.Members[0].SelectedDeckGUID} ({ld.Members[0].SelectedDeck.Items.Count} cards) ready {ld.Members[0].Ready}");
        if (m is ResponseLobbyDeckList dl) Console.WriteLine($"   lobby decks: {dl.Decks.Count}");
        if (m is PushGuildInviteAdded gia) { guildInvite = gia.AddedInvite.InviteID; Console.WriteLine($"   GUILD INVITE {gia.AddedInvite.InviteID} to [{gia.AddedInvite.GuildTag}] {gia.AddedInvite.GuildName}"); }
        if (m is ResponseSendGuildInvite sgi) Console.WriteLine($"   send invite: {sgi.Status}");
        if (m is ResponseGetIncomingGuildInvites gii) Console.WriteLine($"   incoming invites: {gii.Invites.Count}");
        if (m is ResponseGetGuildInvitesForGuild gig) Console.WriteLine($"   guild's invites: {string.Join(",", gig.GuildInvites.Select(x => x.PlayerName))}");
        if (m is ResponseAcceptGuildInvite agi) Console.WriteLine($"   accept invite: {agi.Status} roster {string.Join(",", agi.Roster.Select(x => $"{x.Name}({x.Rank},lvl {x.AccountLevel},{x.Presence})"))}");
        if (m is ResponseApplyToGuild atg) { Console.WriteLine($"   apply: {atg.Status} id {atg.Application?.ApplicationID}"); }
        if (m is PushGuildApplicationAdded gaa) { guildApp = gaa.AddedApplication.ApplicationID; Console.WriteLine($"   APPLICATION {gaa.AddedApplication.ApplicationID} from {gaa.AddedApplication.PlayerName}: {gaa.AddedApplication.Message}"); }
        if (m is ResponseGetApplicationsForGuild gag) Console.WriteLine($"   guild's applications: {string.Join(",", gag.IncomingApplications.Select(x => x.PlayerName))}");
        if (m is ResponseAcceptGuildApplication aga) Console.WriteLine($"   accept application: {aga.Status}");
        if (m is PushGuildApplicationAccepted gpa) Console.WriteLine($"   my application accepted: [{gpa.GuildDetail.Tag}] roster {gpa.Roster.Count}");
        if (m is PushGuildMemberEntryAdded gma) Console.WriteLine($"   member added: {gma.MemberEntry.Name} ({gma.MemberEntry.Rank})");
        if (m is PushGuildMemberEntryUpdated gmu) Console.WriteLine($"   member updated: {gmu.MemberEntry.Name} now {gmu.MemberEntry.Rank}");
        if (m is PushGuildMemberEntryRemoved gmr) Console.WriteLine($"   member removed: {gmr.RemovedPlayerAccountSUID}");
        if (m is PushGuildTransactionLogEntryAdded gle) Console.WriteLine($"   log: {gle.NewLogEntry?.GetType().Name} {gle.NewLogEntry?.TargetPlayerName}");
        if (m is ResponsePromoteGuildMember rpg) Console.WriteLine($"   promote: {rpg.Status}");
        if (m is ResponseDemoteGuildMember rdg) Console.WriteLine($"   demote: {rdg.Status}");
        if (m is ResponseRemoveGuildMember rrg) Console.WriteLine($"   kick: {rrg.Status}");
        if (m is ResponseAssignGuildLeader ral) Console.WriteLine($"   assign leader: {ral.Status}");
        if (m is JoinChatRoomPush jcr) { rooms[jcr.ChatRoomType] = jcr.ChatID; Console.WriteLine($"   JOIN ROOM {jcr.ChatRoomType} {jcr.ChatID} '{jcr.RoomName}' with {jcr.WhisperAccountSUID}"); }
        if (m is LeftChatRoomPush lcr) Console.WriteLine($"   LEFT ROOM {lcr.ChatRoomType} {lcr.ChatID} account {lcr.AccountSUID}");
        if (m is ChatRoomClosed crc) Console.WriteLine($"   ROOM CLOSED {crc.ChatID}");
        if (m is ResponseCreateChatRoom rcc) Console.WriteLine($"   create room: {rcc.Status} {rcc.RoomType} {rcc.ChatID}");
        if (m is BroadcastChatToRoom bc) Console.WriteLine($"   CHAT {bc.ChatID} [{bc.GuildTag}] {bc.SenderName} (lvl {bc.Level}): {bc.ChatString}");
        if (m is DataLobbyChat dlc) Console.WriteLine($"   LOBBY CHAT [{dlc.GuildTag}] {dlc.PlayerName}: {dlc.ChatLine}");
        if (m is PushPlayerKeystone pk) { keys = pk.Keystones; Console.WriteLine($"   CHAOS KEYS: {string.Join(" | ", pk.Keystones.Select(k => $"#{k.ID & 0xffff} proto {k.ProtoGUID} tier {k.Level} map {k.MapGUID} lives {k.LivesRemaining}/{k.LivesStarting} score {k.RunningScore} mods {k.ModifierGUIDs.Count}"))}"); }
        if (m is DataGameResults kgr && kgr.TeamStats.Count > 0 && kgr.TeamStats[0].IsKeystoneGame) { var kaw = kgr.TeamStats[0].TeamKeystoneAwards.FirstOrDefault(); Console.WriteLine($"   CHAOS RESULT: {kaw?.GetType().Name} " + (kaw is KeystoneUpgradeEntry kup ? $"tier {kup.Level} map {kup.MapGUID} +{kup.NewModifierGUIDs.Count} mods score {kup.Score}" : kaw is KeystoneDepleteEntry kdp ? $"lives {kdp.LivesRemaining}" : "")); }
        if (m is ResponseKeystoneLeaderboardInfo kl) Console.WriteLine($"   CHAOS LEADERBOARD: {kl.Status} {string.Join(", ", kl.PlayerList.Select(x => $"#{x.Rank} {x.Username} tier {x.Level} {x.RunningScore}"))}");
        if (m is PushPlayerMessages ppm2) foreach (var msgx in ppm2.Messages.OfType<NetworkKeystoneWinAwardMessage>()) Console.WriteLine($"   CHAOS CHEST MESSAGE {msgx.PlayerMessageID}: bucket {msgx.BucketID} tier {msgx.Level}");
        if (m is PushSabotageRankingDefinition srd) Console.WriteLine($"   SABOTAGE RANKS: {srd.SabotageTierRankingDefinitions.Count}, first {srd.SabotageTierRankingDefinitions[0].TierName} {srd.SabotageTierRankingDefinitions[0].PlayerMinMMR}-{srd.SabotageTierRankingDefinitions[0].PlayerMaxMMR}, last {srd.SabotageTierRankingDefinitions[^1].TierName}");
        if (m is PushPlayerMMR pmm) Console.WriteLine($"   SABOTAGE MMR: {pmm.PlayerMMR[0].MMR} ranked={pmm.PlayerMMR[0].IsRanked}");
        if (m is DataStartGame dsg) Console.WriteLine($"   START: port {dsg.Port}, key {dsg.PlayerJoinKey}");
        if (m is ResponseSabotageBuckets sbk) Console.WriteLine($"   SABOTAGE BUCKETS: {string.Join(" | ", sbk.Buckets.Select(b => $"{b.BucketID}: {string.Join(",", b.GameMaps)}"))}");
        if (m is ResponseSabotageGuildInfo sgx) Console.WriteLine($"   SABOTAGE GUILDS: {sgx.Status} {string.Join(", ", sgx.GuildList.Select(x => $"[{x.GuildTag}] {x.GuildName} {x.MMRValue}"))}");
        if (m is PushPlayerMessages allm) foreach (var mm in allm.Messages) allMsgs.Add(mm.PlayerMessageID);
        if (m is PushPlayerMessages sabm) foreach (var sbm in sabm.Messages.OfType<NetworkStarAwardMessage>().Where(x => x.GameType == eGameType.DirectSabotage)) { sabChests.Add(sbm.PlayerMessageID); Console.WriteLine($"   SABOTAGE CHEST MESSAGE {sbm.PlayerMessageID}: {string.Join(",", sbm.Items.Select(x => x.GetType().Name))}"); }
        if (m is PlayerAwardNotification pcard) foreach (var it in pcard.Items.OfType<EventChestAward>()) Console.WriteLine($"   OPENED CHEST {it.EventChestGUID}: " + string.Join(", ", it.Awards.OfType<ItemAward>().Select(w => $"{w.AwardInventoryGUID} x{w.Quantity}")));
        if (m is PushPlayerMessages spm) foreach (var am in spm.Messages.OfType<NetworkAchievementAwardMessage>()) { achMsgs.Add(am.PlayerMessageID); Console.WriteLine($"   ACHIEVEMENT MESSAGE {am.AchievementGUID}: {string.Join(",", am.Items.OfType<AchievementAward>().SelectMany(i => i.Awards).Select(w => w.GetType().Name))}"); }
        if (m is PlayerAwardNotification pan1) foreach (var aa in pan1.Items.OfType<AchievementAward>()) Console.WriteLine($"   OPENED ACHIEVEMENT {aa.AchievementGUID} CHEST: {aa.Awards.Count} items");
        if (m is PlayerAwardNotification pan2) foreach (var acx in pan2.Items.OfType<AchievementAwardChestItem>()) Console.WriteLine($"   OPENED ACHIEVEMENT {acx.AchievementGUID} CHEST (chest item, chest {acx.EventChestGUID}): {acx.Awards.Count} items");
        if (m is ResponseSabotagePlayerInfo spi) Console.WriteLine($"   SABOTAGE LEADERBOARD: {spi.Status} {string.Join(", ", spi.PlayerList.Select(x => $"{x.PlayerName} {x.MMRValue}"))}");
        if (m is DataGameResults sgr && sgr.GameType == eGameType.DirectSabotage) Console.WriteLine($"   SABOTAGE RESULT SCREEN: stars shown={sgr.DisplayStarResults}, winner={sgr.TeamStats[0].IsWinner}, score {sgr.PVEScore}");
        if (m is GuildPresenceChanged gpc) Console.WriteLine($"   guild presence: {gpc.PlayerName} {gpc.Presence}");
        if (m is ResponseCreateGuild rcg) Console.WriteLine($"   create guild: {rcg.Status}");
        if (m is ResponseDisbandGuild rdb) Console.WriteLine($"   disband: {rdb.Status}");
        if (m is ResponseGuildCreationRequirements gq) Console.WriteLine($"   guild rules: cost {gq.CreationRequirements.CostSkullsToCreateGuild}, level {gq.CreationRequirements.MinLevelToCreateGuild}, {gq.GuildCreationRegexes.Sum(x => x.Patterns.Count)} patterns");
        if (m is ResponseCheckGuildName gn) Console.WriteLine($"   guild name check: {gn.Status}");
        if (m is ResponseCheckGuildTag gt) Console.WriteLine($"   guild tag check: {gt.Status}");
        if (m is ResponseCreateGuild cg) Console.WriteLine($"   CREATE GUILD: {cg.Status} {cg.GuildDetail?.Tag} {cg.GuildDetail?.Name}, roster {string.Join(",", cg.Roster.Select(x => $"{x.Name}:{x.Rank}"))}");
        if (m is ResponseGetGuildDetail gd) Console.WriteLine($"   guild detail: {gd.Status} [{gd.GuildDetail?.Tag}] motd '{gd.GuildDetail?.MOTD}' desc '{gd.GuildDetail?.Description}' log {gd.GuildDetail?.TransactionLog.Count} accepting {gd.GuildDetail?.AcceptingApplications}");
        if (m is PushGuildDetailUpdate gu) Console.WriteLine($"   push guild detail: motd '{gu.GuildDetail.MOTD}'");
        if (m is PushGuildTransactionLogEntryAdded gl) Console.WriteLine($"   push guild log: {gl.NewLogEntry.EventType} by {gl.NewLogEntry.ActorPlayerName}");
        if (m is ResponseSetGuildMOTD sm) Console.WriteLine($"   set motd: {sm.Status}");
        if (m is ResponseLeaveGuild lg) Console.WriteLine($"   leave guild: {lg.Status}");
        if (m is ResponseDisbandGuild dg) Console.WriteLine($"   disband guild: {dg.Status}");
        if (m is PushGuildDisbanded) Console.WriteLine("   push: guild disbanded");
        if (m is ResponseGuildListInfo gli) Console.WriteLine($"   guild list: {gli.Status} {string.Join(",", gli.GuildList.Select(x => $"#{x.Rank} [{x.Tag}] {x.Name} ({x.MemberCount})"))}");
        if (m is ResponseSendGuildInvite si) Console.WriteLine($"   invite: {si.Status}");
        if (m is ResponseGetPlayerProfile gp) Console.WriteLine($"   profile: {gp.Status} {gp.MemberDetail?.Name} level {gp.MemberDetail?.AccountLevel}");
        if (m is PushPlayerInventoryUpdate ci) { var hp = ci.Items.Find(x => x.InventoryProtoGUID == 100962); var lp = ci.Items.Find(x => x.InventoryProtoGUID == 100960); var ig = ci.Items.Find(x => x.InventoryProtoGUID == 102222); var kb = ci.Items.Find(x => x.InventoryProtoGUID == 101803); if (hp != null || lp != null || ig != null) Console.WriteLine($"   CONSUMABLES: health {hp?.Count}/{hp?.DoesOwn} luck {lp?.Count}/{lp?.DoesOwn} infGuardian {ig?.DoesOwn} koboldsBasic {kb?.DoesOwn}"); }
        if (m is ResponseStoreData sd) { Console.WriteLine($"   store: {sd.Offers.Count(o => o.Tags.Contains("CardType_Consumable"))} consumable offers"); foreach (var ko in sd.Offers.Where(o => o.Tags.Contains("CardType_Keystone"))) Console.WriteLine($"   KEY OFFER {ko.OfferID} {ko.Name.LocalizedString}: {ko.Prices[0].Amount} skulls, item {ko.SaleItems[0].ItemGUID} card {ko.SaleItems[0].CardGUID}, rerolls {string.Join("/", ko.KeystoneRerollData.Select(x => $"#{x.RerollCount}={x.Prices[0].Amount}"))}"); }
        if (m is ResponseVirtualCurrencyTransaction kvt && kvt.Transactions[0].Notification.Items.OfType<StoreVirtualCurrencyPurchase>().FirstOrDefault()?.Awards.OfType<KeystoneGrantEntry>().FirstOrDefault() is KeystoneGrantEntry kg) { boughtKey = kg.KeystoneDetailID; Console.WriteLine($"   KEY GRANT {kg.KeystoneDetailID & 0xffff}: map {kg.MapGUID}, {kg.ModifierGUIDs.Count} mods, rerolls {kg.RerollsRemaining}"); }
        if (m is ResponseKeystoneReroll krr) Console.WriteLine($"   REROLL: {krr.Status}");
        if (m is ResponseAcceptKeystoneRollResult ar) Console.WriteLine($"   ACCEPT: {ar.ResultAccepted}");
        if (m is PushPlayerAccount ppa) skulls = ppa.SoftCurrency;
        if (m is PlayerAwardNotification pan0) foreach (var ka in pan0.Items.OfType<KeystoneAward>()) Console.WriteLine($"   FOUND KEY {ka.KeystoneDetailID & 0xffff}: {ka.Awards.OfType<KeystoneGrantEntry>().First().TemplateProtoGUID}");
        if (m is ResponseVirtualCurrencyTransaction vt) Console.WriteLine($"   purchase {vt.Transactions[0].OfferID}: {vt.Transactions[0].Status}");
        if (m is ResponseCreateFriendRequestByName fr) Console.WriteLine($"   friend request to {fr.PlayerName}: {fr.Status}");
        if (m is ResponseGetFriendRequests gfr) Console.WriteLine($"   friend requests: {string.Join(",", gfr.FriendRequests.Select(x => $"{x.PlayerName}({x.AccountSUID})"))}");
        if (m is ResponseAcceptFriendRequest afr) Console.WriteLine($"   accept: {afr.Status}");
        if (m is ResponseGetFriends gf) Console.WriteLine($"   FRIENDS: {string.Join(",", gf.Friends.Select(x => $"{x.PlayerName} lvl {x.Level} {x.Presence}"))}");
        if (m is RecipientRequestInviteToParty rp) { inviteParty = rp.PartyID; Console.WriteLine($"   PARTY INVITE {rp.PartyID} from {rp.Leader?.PlayerName}"); }
        if (m.GetType().Name.Contains("Party") || m is PushLobbyJoined) Console.WriteLine($"   got {m.GetType().Name}");
        if (m is RecipientRequestInviteToLobby ri) { inviteLobby = ri.LobbyID; Console.WriteLine($"   INVITE from {ri.LeaderName} to lobby {ri.LobbyID}"); }
        if (m is ServerAckInviteToLobby sa) Console.WriteLine($"   invite sent: {sa.Status}");
        if (m is ResponseServerAckInviteToLobby rsa) Console.WriteLine($"   invite answer: {rsa.Status} joined {rsa.DidJoin}");
        if (m is RecipientResponseInviteToLobby rr) Console.WriteLine($"   {rr.Username} answered: {rr.DidJoin}");
        if (m is DataLobbyDetail pld && pld.Members.Count > 1) Console.WriteLine($"   PARTY: {pld.CurrentState} {string.Join(" | ", pld.Members.Select(x => $"{x.Name} hero {x.SelectedCharacter} ready {x.Ready} key {x.GameSessionPlayerGUID}"))}");
        if (m is FriendPresenceChanged fpc) Console.WriteLine($"   presence: {fpc.PlayerName} {fpc.Presence}");
        if (m is SteamLoginResponse slr) Console.WriteLine($"   LOGIN: {slr.Status} as '{slr.Username}' account {slr.AccountSUID} guild [{slr.GuildTag}]");
        if (m is ResponseValidateAccountForSteam rva) Console.WriteLine($"   nickname: {rva.Status}");
        if (m is PushPlayerAccount pa3) Console.WriteLine($"   account guild: [{pa3.GuildTag}] {pa3.GuildName} id {pa3.GuildID}, skulls {pa3.SoftCurrency}");
        if (m is DataLobbyEvent le) Console.WriteLine($"   lobby event: {le.EventCode}");
        if (m is DataStartGame sg) { joinKey = sg.PlayerJoinKey; Console.WriteLine($"   START GAME: {new System.Net.IPAddress((long)sg.TargetIP)}:{sg.Port} key {sg.PlayerJoinKey}"); }
        if (m is ResponseLobbyRequest lr) Console.WriteLine($"   lobby request: {lr.Result}");
        if (m is ResponseSceneContent sc) Console.WriteLine("   scene: " + sc.Template.SceneID);
    } } catch (IOException) { }
}
string Rsa(byte[] b) => Convert.ToBase64String(rsa.Encrypt(b, RSAEncryptionPadding.Pkcs1));

Send(new RequestSecurityHandshake(16) { SharedKey = Rsa(key), SharedIV = Rsa(iv) }); Drain(1500);
Send(new RequestClientHandshake { ProtocolVersion = 11118 }); Drain(1500);
Send(new RequestServerProtoData()); Drain(1500);
if (args.Length > 1 && args[1] == "--friend")
{
    // A second player: unknown Steam ID -> nickname -> own account and save.
    ulong steam = 76561198000000042;
    Send(new SteamLoginRequest { SteamID = steam }); Drain(1000);
    Send(new RequestValidateAccountForSteam { SteamID = steam, Nickname = "Orc Slayer", Password = new() }); Drain(800);   // taken
    Send(new RequestValidateAccountForSteam { SteamID = steam, Nickname = "Friend One", Password = new() }); Drain(800);
    Send(new SteamLoginRequest { SteamID = steam }); Drain(1000);
    Send(new RequestFullPlayerAccountPush()); Drain(1000);
    Send(new RequestPostLoginPackets()); Drain(1500);
    Send(new RequestVirtualCurrencyTransaction { OfferID = 3_000_000 + 101731, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(800);
    Send(new RequestGetGuildDetail { GuildID = 2 }); Drain(500);
    Send(new RequestCreateGuild { GuildName = "Friends Guild", GuildTag = "FRND" }); Drain(800);
    Send(new RequestCreateFriendRequestByName { PlayerName = "Nobody" }); Drain(500);
    Send(new RequestCreateFriendRequestByName { PlayerName = "Orc Slayer" }); Drain(500);
    Send(new RequestCreateFriendRequestByName { PlayerName = "Orc Slayer" }); Drain(500);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--pinv-leader")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(800);
    Thread.Sleep(2500);
    Send(new ServerInviteToParty { PlayerName = "Friend One" }); Drain(3000);
    Send(new RequestPartyStatus()); Drain(600);
    Send(new RequestPartyChatID()); Drain(600);
    Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "P", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, MapGUID = 10001 }); Drain(2500);
    Send(new RequestLobbyLeave { LobbyID = lobbyId }); Drain(800);
    Send(new ServerLeaveParty()); Drain(1500);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--pinv-friend")
{
    Thread.Sleep(1500);
    Send(new SteamLoginRequest { SteamID = 76561198000000042 }); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    for (int i = 0; i < 20 && inviteParty == 0; i++) Drain(500);
    Send(new ResponseServerInviteToParty { PartyID = inviteParty, DidJoin = true }); Drain(6000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--party-leader")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(800);
    bool sab = args.Length > 2 && args[2] == "sabotage";
    Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "Party", IsPrivate = true, GameType = sab ? eGameType.DirectSabotage : eGameType.PVEDirectSurvival, MapGUID = sab ? 40001UL : 10001UL }); Drain(800);
    Thread.Sleep(2500);                                   // the friend logs in
    Send(new ServerInviteToLobby { AccountSUID = 2, PlayerName = "Friend One" }); Drain(4000);
    if (sab) { Send(new RequestLobbyLockTeams { LobbyID = lobbyId }); Drain(1500); }
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(600);
    Thread.Sleep(1500);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(3000);
    if (args.Length > 2 && args[2] == "slow") Drain(8000);   // (the friend's Dashboard drops and comes back meanwhile)
    // The host's game ends: everyone's stats, by account number.
    string players = "S1~Kills:3,MinionKills:300,TrapKills:120,BestCombo:6,WaveCount:6,ConsumableUses0:0,ConsumableUses1:0;S2~Kills:9,MinionKills:250,TrapKills:90,BestCombo:4,ConsumableUses0:2,ConsumableUses1:0;";
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   host game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=win&rift=25&riftmax=25&secs=300&coin=26000&traps=40&wavesecs=378&stats=Kills:3,MinionKills:300,WaveCount:7,TotalDynamicScore:100000,ParTimeForStar:300&players={players}").Result.Length);
    Drain(4000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--friend-back")
{
    // The friend's Dashboard logs in again during the match; then the friend's game ends.
    Send(new SteamLoginRequest { SteamID = 76561198000000042 }); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    int k = int.Parse(File.ReadAllText("/tmp/rj_key"));
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   friend game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={k}&result=unknown").Result.Length);
    Drain(9000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--party-friend")
{
    Thread.Sleep(1500);
    ulong steam = 76561198000000042;
    Send(new SteamLoginRequest { SteamID = steam }); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    for (int i = 0; i < 20 && inviteLobby == 0; i++) Drain(500);   // wait for the invite
    Send(new ResponseServerInviteToLobby { LobbyID = inviteLobby, DidJoin = true }); Drain(1500);
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(1500);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1000);
    for (int i = 0; i < 20 && joinKey == 0; i++) Drain(500);   // wait for the start
    if (args.Length > 2 && args[2] == "drop") { File.WriteAllText("/tmp/rj_key", joinKey.ToString()); Console.WriteLine("   FRIEND DASHBOARD DROPS"); tcp.Client.Close(); return; }
    // The friend's game ends first: its own report has no stats.
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   friend game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=unknown").Result.Length);
    Drain(9000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--cards")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    Send(new RequestStoreData()); Drain(800);
    Send(new RequestSendChat { ChatID = 1, ChatString = "/skulls 5000" }); Drain(800);
    allMsgs.Clear();
    if (Environment.GetEnvironmentVariable("CHEST_OFFER") is string co)
    {
        Send(new RequestSendChat { ChatID = 1, ChatString = "/gibs 50000" }); Drain(800);
        for (int k = 0; k < int.Parse(Environment.GetEnvironmentVariable("CHEST_COUNT") ?? "1"); k++)
        { Send(new RequestVirtualCurrencyTransaction { OfferID = ulong.Parse(co), CurrencyType = ePriceCurrencyType.Gibs, Quantity = 1 }); Drain(900); }
    }
    else { Send(new RequestVirtualCurrencyTransaction { OfferID = 9000 + 5014, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(1200); }
    Console.WriteLine($"   messages after buying: {string.Join(",", allMsgs)}");
    foreach (ulong id in allMsgs.ToList()) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(1000); }
    foreach (string id in (Environment.GetEnvironmentVariable("CLAIM") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) { Send(new RequestClaimMessageItems { PlayerMessageID = ulong.Parse(id) }); Drain(1000); }
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--lb")
{
    // Leaderboards: every account on the server, per party size, filters and FindMe.
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    ulong map = ulong.Parse(Environment.GetEnvironmentVariable("LBMAP") ?? "1001");
    foreach (var (n, f, st, who) in new (ushort, eLeaderboardFilter, eLeaderboardSearchType, string)[] {
        (1, eLeaderboardFilter.None, eLeaderboardSearchType.Top, ""), (2, eLeaderboardFilter.None, eLeaderboardSearchType.Top, ""),
        (3, eLeaderboardFilter.None, eLeaderboardSearchType.Top, ""), (1, eLeaderboardFilter.Friends, eLeaderboardSearchType.Top, ""),
        (1, eLeaderboardFilter.None, eLeaderboardSearchType.Player, "Orc Slayer"), (1, eLeaderboardFilter.None, eLeaderboardSearchType.Player, "Nobody") })
    {
        Console.WriteLine($"== map board {n} players, filter {f}, {st} {who}");
        Send(new RequestLeaderboardInfo { MapID = map, LeaderboardType = eLeaderboardType.ByScore, Filter = f, SearchType = st, PlayerCount = n, PlayerName = who }); Drain(800);
    }
    Send(new RequestCurrentChallengeLeaderboardInfo { PlayerCount = 1 }); Drain(800);
    if (challenge != null || Environment.GetEnvironmentVariable("LBCH") != null)
    {
        ulong cm = ulong.Parse(Environment.GetEnvironmentVariable("LBCH") ?? challenge.GameMapID.ToString());
        Console.WriteLine($"== challenge board map {cm}");
        Send(new RequestChallengeLeaderboardInfo { MapID = cm, Filter = eLeaderboardFilter.None, SearchType = eLeaderboardSearchType.Top, PlayerCount = 1, PlayerName = "" }); Drain(800);
    }
    foreach (string c in new[] { "/name ab", "/name Bad*Name", "/name Friend One", "/name Silverback", "/name Orc Slayer" })
    {
        Console.WriteLine($"== typed: {c}");
        Send(new RequestSendChat { ChatID = 1, ChatString = c }); Drain(1000);
    }
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chatcmd")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    foreach (string c in (Environment.GetEnvironmentVariable("CMDS") ?? "/help|/giveall|/giveall|/gold 500|/level 30|/nonsense|hello everyone").Split('|'))
    {
        Console.WriteLine($"== typed: {c}");
        Send(new RequestSendChat { ChatID = 1, ChatString = c }); Drain(1200);
    }
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--flood")
{
    // After logging in, N pings as fast as possible: the server should disconnect us.
    Send(new SteamLoginRequest()); Drain(800);
    int n = int.Parse(Environment.GetEnvironmentVariable("FLOOD") ?? "400"), sent = 0;
    try { for (; sent < n; sent++) Send(new ClientPingRequest()); Drain(1500); Send(new ClientPingRequest()); Drain(800); Console.WriteLine($"   flood: sent {sent}, still connected"); }
    catch (Exception e) { Console.WriteLine($"   flood: disconnected after {sent} ({e.GetType().Name})"); }
    return;
}
if (args.Length > 1 && args[1] == "--login")
{
    // Login checks: a request before logging in, then a login with STEAMID and the ticket in TICKET_FILE.
    Send(new RequestPlayerDecks()); Drain(800);
    ulong sid = ulong.Parse(Environment.GetEnvironmentVariable("STEAMID") ?? "0");
    string tk = Environment.GetEnvironmentVariable("TICKET_FILE") is string tf ? File.ReadAllText(tf).Trim() : "";
    Send(new SteamLoginRequest { SteamID = sid, AuthToken = tk }); Drain(1200);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--dedicated")
{
    // Dedicated match: the server starts a match server (a stand-in in tests) and sends us to it;
    // results come from that server's log. Our own report afterwards must change nothing.
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1200);
    joinKey = 0;
    bool sab = Environment.GetEnvironmentVariable("SAB") == "1";
    if (sab)
    {
        Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "DEDICATED SABOTAGE", IsPrivate = false, GameType = eGameType.DirectSabotage, MapGUID = 40001 }); Drain(800);
        Send(new RequestLobbySelectTeam { LobbyID = lobbyId, Team = 1 }); Drain(400);
        Send(new RequestLobbyLockTeams { LobbyID = lobbyId }); Drain(600);
    }
    else { Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "DEDICATED", IsPrivate = false, GameType = eGameType.PVEDirectSurvival, MapGUID = 40001 }); Drain(800); }
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(500);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true });
    for (int i = 0; i < 30 && joinKey == 0; i++) Drain(500);
    Console.WriteLine($"== dedicated: join key {joinKey}");
    Drain(int.Parse(Environment.GetEnvironmentVariable("WAIT_MS") ?? "8000"));
    string fake = Environment.GetEnvironmentVariable("REPORT") ?? "win";
    using (var http = new System.Net.Http.HttpClient()) http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result={fake}&rift=25&riftmax=25&secs=100&stats=MinionKills:99999,TotalDynamicScore:99999999").Wait();
    Drain(2500);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--sabotage")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1200);
    foreach (string res in new[] { "win", "loss" })
    {
        joinKey = 0;
        Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "DIRECT SABOTAGE", IsPrivate = false, GameType = eGameType.DirectSabotage, MapGUID = 40001 }); Drain(800);
        Send(new RequestLobbySelectTeam { LobbyID = lobbyId, Team = 2 }); Drain(400);
        Send(new RequestLobbySelectTeam { LobbyID = lobbyId, Team = 1 }); Drain(400);
        Send(new RequestLobbyLockTeams { LobbyID = lobbyId }); Drain(600);
        Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(500);
        Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
        Console.WriteLine($"== sabotage {res}, join key {joinKey}");
        using (var http = new System.Net.Http.HttpClient()) http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result={res}&rift=20&riftmax=25&secs=400&coin=26000&traps=40&wavesecs=378&stats=MinionKills:300,Used_koboldpup_med:15,Used_kobolds_small:4,WaveCount:7,baseKillScore:4520,comboScore:2310.5,DeathScoreMultiplier:8,TimeScoreMultiplier:444,RiftPointScoreMultiplier:4,WaveScoreMultiplier:0,TotalDynamicScore:6969603,ParTimeForStar:300").Wait();
        Drain(2500);
        Send(new RequestLobbyLeave { LobbyID = lobbyId }); Drain(500);
    }
    Send(new RequestSabotagePlayerInfo { SearchType = eLeaderboardSearchType.Top, Filter = eLeaderboardFilter.None }); Drain(600);
    Send(new RequestSabotageGuildInfo { SearchType = eLeaderboardSearchType.Top }); Drain(600);
    foreach (string id in (Environment.GetEnvironmentVariable("CLAIM") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)) achMsgs.Add(ulong.Parse(id));
    // Sabotage chests come as a captionless star message; open them.
    foreach (ulong id in sabChests.ToList()) { Console.WriteLine($"   opening Sabotage chest {id}"); Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(800); }
    foreach (ulong id in achMsgs.ToList()) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(800); }
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chaos-store")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1200);
    Send(new RequestStoreData()); Drain(800);
    Console.WriteLine($"   skulls before: {skulls}");
    Send(new RequestVirtualCurrencyTransaction { OfferID = 4_000_001, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(1000);
    Console.WriteLine($"   skulls after buying: {skulls}, keys now {keys.Count}");
    foreach (decimal price in new decimal[] { 750, 1125, 1125 })
    {
        Send(new RequestKeystoneReroll { KeystoneInstanceID = boughtKey, OfferID = 4_000_001, Price = price, CurrencyType = ePriceCurrencyType.Skulls }); Drain(800);
        var k = keys.FirstOrDefault(x => x.ID == boughtKey);
        Console.WriteLine($"   after reroll ({price}): skulls {skulls}, map {k?.MapGUID}, mods {k?.ModifierGUIDs.Count}, rerolls left {k?.RerollsRemaining}");
    }
    Send(new RequestAcceptKeystoneRollResult { KeystoneID = boughtKey }); Drain(600);
    // Found keys: the test server's drop chance is 100%.
    Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "Find", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, MapGUID = 10001 }); Drain(800);
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(500);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
    using (var http = new System.Net.Http.HttpClient()) http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=win&rift=20&riftmax=25&secs=400&coin=26000&traps=40&wavesecs=378&stats=MinionKills:300,WaveCount:7,baseKillScore:4520,comboScore:2310.5,DeathScoreMultiplier:8,TimeScoreMultiplier:1,RiftPointScoreMultiplier:4,WaveScoreMultiplier:1,TotalDynamicScore:218592,ParTimeForStar:300").Wait();
    Drain(2500);
    Console.WriteLine($"   keys at the end: {keys.Count}");
    tcp.Close();
    return;
}
// Chaos Trials as a party: the leader plays one of their keys with a friend in the party.
// The friend leaves first (an "unknown" report), then the host's game reports the result.
if (args.Length > 1 && args[1] == "--chaos-party-leader")
{
    string res = args.Length > 2 ? args[2] : "win";
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1200);
    if (keys.Count == 0) { Console.WriteLine("NO KEYS"); return; }
    var ckey = keys.OrderBy(k => k.ProtoGUID).First();
    Console.WriteLine($"== chaos party: key #{ckey.ID & 0xffff} tier {ckey.Level} lives {ckey.LivesRemaining}, expecting {res}");
    Thread.Sleep(2500);                                   // the friend logs in
    Send(new ServerInviteToParty { PlayerName = "Friend One" }); Drain(4000);
    Send(new RequestCreateLobbyKeystoneParty { KeystoneID = ckey.ID, LobbyName = "Chaos party" }); Drain(3000);
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(600);
    Thread.Sleep(1500);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(3000);
    Thread.Sleep(1500);                                   // the friend's report comes in first
    string players = "S1~Kills:3,MinionKills:300,TrapKills:120,BestCombo:6,WaveCount:7;S2~Kills:9,MinionKills:250,TrapKills:90,BestCombo:4;";
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   host game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result={res}&rift=20&riftmax=25&secs=400&coin=26000&traps=40&wavesecs=378&stats=MinionKills:300,WaveCount:7,baseKillScore:4520&players={players}").Result.Length);
    Drain(5000);
    var after = keys.FirstOrDefault(k => k.ID == ckey.ID);
    Console.WriteLine(after == null ? "== key used up" : $"== key now tier {after.Level} lives {after.LivesRemaining} score {after.RunningScore}");
    Send(new RequestLobbyLeave { LobbyID = lobbyId }); Drain(500);
    Send(new ServerLeaveParty()); Drain(1000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chaos-party-friend")
{
    Thread.Sleep(1500);
    Send(new SteamLoginRequest { SteamID = 76561198000000042 }); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1500);
    int keysBefore = keys.Count;
    for (int i = 0; i < 20 && inviteParty == 0; i++) Drain(500);
    Send(new ResponseServerInviteToParty { PartyID = inviteParty, DidJoin = true }); Drain(1000);
    for (int i = 0; i < 20 && lobbyId == 0; i++) Drain(500);   // brought into the leader's key lobby
    Console.WriteLine($"   FRIEND IN LOBBY {lobbyId}");
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(1000);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1000);
    for (int i = 0; i < 20 && joinKey == 0; i++) Drain(500);
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   friend game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=unknown").Result.Length);
    Drain(8000);
    Console.WriteLine($"== friend's own keys: {keysBefore} before, {keys.Count} after");
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chaos")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1200);
    if (keys.Count == 0) { Console.WriteLine("NO KEYS"); return; }
    var ckey = keys.OrderBy(k => k.ProtoGUID).First();
    for (int round = 0; round < 3; round++)
    {
        string res = round == 1 ? "loss" : "win";
        Console.WriteLine($"== chaos round {round}: key #{ckey.ID & 0xffff}, expecting {res}");
        joinKey = 0;
        Send(new RequestCreateLobbyKeystone { KeystoneID = ckey.ID, PlayerName = "Orc Slayer", LobbyName = "Chaos" }); Drain(800);
        Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(500);
        Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
        using (var http = new System.Net.Http.HttpClient()) http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result={res}&rift=20&riftmax=25&secs=400&coin=26000&traps=40&wavesecs=378&stats=MinionKills:300,WaveCount:7,baseKillScore:4520,comboScore:2310.5,DeathScoreMultiplier:8,TimeScoreMultiplier:1,RiftPointScoreMultiplier:4,WaveScoreMultiplier:1,TotalDynamicScore:218592,ParTimeForStar:300").Wait();
        Drain(2500);
        ckey = keys.FirstOrDefault(k => k.ID == ckey.ID) ?? ckey;
        Send(new RequestLobbyLeave { LobbyID = lobbyId }); Drain(500);
    }
    Send(new RequestKeystoneLeaderboardInfo { BucketID = 1 }); Drain(600);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chat-a")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(1000);
    Thread.Sleep(2000);                                   // b logs in
    Send(new RequestSendGuildInvite { TargetPlayerName = "Friend One" }); Drain(1500);
    Console.WriteLine("== a: global and guild");
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Global], ChatString = "hello everyone \u2764 <b>" }); Drain(400);
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Guild], ChatString = "hello guild" }); Drain(400);
    Send(new RequestSendChat { ChatID = 999, ChatString = "not my room" }); Drain(400);
    Console.WriteLine("== a: whisper");
    Send(new RequestCreateWhisperChatRoom { AccountSUID = 99 }); Drain(300);
    Send(new RequestCreateWhisperChatRoom { AccountSUID = 2 }); Drain(400);
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Whisper], ChatString = "psst" }); Drain(3500);
    Console.WriteLine("== a: party");
    Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "Party", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, MapGUID = 10001 }); Drain(600);
    Send(new ServerInviteToLobby { AccountSUID = 2, PlayerName = "Friend One" }); Drain(500);
    for (int i = 0; i < 30 && !rooms.ContainsKey(eChatRoomType.Party); i++) Drain(300);
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Party], ChatString = "party time" }); Drain(400);
    Send(new RequestSendLobbyChat { LobbyID = lobbyId, ChatLine = "ready up", TeamOnly = false }); Drain(2500);
    Send(new RequestRemoveGuildMember { TargetAccountSUID = 2 }); Drain(800);
    Send(new RequestLobbyLeave { LobbyID = lobbyId }); Drain(1500);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--chat-b")
{
    Thread.Sleep(1200);
    ulong steam = 76561198000000042;
    Send(new SteamLoginRequest { SteamID = steam }); Drain(800);
    Send(new RequestPostLoginPackets()); Drain(800);
    for (int i = 0; i < 20 && guildInvite == 0; i++) Drain(300);
    Send(new RequestAcceptGuildInvite { InviteID = guildInvite }); Drain(2500);
    Console.WriteLine("== b: whisper back");
    for (int i = 0; i < 10 && !rooms.ContainsKey(eChatRoomType.Whisper); i++) Drain(300);
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Whisper], ChatString = "hi back" }); Drain(400);
    for (int i = 0; i < 20 && inviteLobby == 0; i++) Drain(300);
    Console.WriteLine("== b: party");
    Send(new ResponseServerInviteToLobby { LobbyID = inviteLobby, DidJoin = true }); Drain(1200);
    Send(new RequestSendChat { ChatID = rooms[eChatRoomType.Party], ChatString = "on my way" }); Drain(6000);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--guild-leader")
{
    Send(new SteamLoginRequest()); Drain(800);
    Send(new RequestCreateGuild { GuildName = "Test Guild", GuildTag = "TST" }); Drain(800);
    Send(new RequestToggleGuildAcceptingApplications { IsAcceptingApplications = true }); Drain(500);
    Thread.Sleep(2500);                                   // the friend logs in
    Console.WriteLine("== leader: invite");
    Send(new RequestSendGuildInvite { TargetPlayerName = "Nobody" }); Drain(400);
    Send(new RequestSendGuildInvite { TargetPlayerName = "Friend One" }); Drain(400);
    Send(new RequestSendGuildInvite { TargetPlayerName = "Friend One" }); Drain(400);   // duplicate
    Send(new RequestGetGuildInvitesForGuild()); Drain(3000);
    Console.WriteLine("== leader: ranks");
    Send(new RequestPromoteGuildMember { TargetAccountSUID = 2 }); Drain(500);
    Send(new RequestPromoteGuildMember { TargetAccountSUID = 2 }); Drain(500);       // already officer
    Send(new RequestDemoteGuildMember { TargetAccountSUID = 2 }); Drain(500);
    Send(new RequestRemoveGuildMember { TargetAccountSUID = 2 }); Drain(3000);
    Console.WriteLine("== leader: application");
    for (int i = 0; i < 10 && guildApp == 0; i++) Drain(500);
    Send(new RequestGetApplicationsForGuild()); Drain(400);
    Send(new RequestAcceptGuildApplication { ApplicationID = guildApp }); Drain(800);
    Send(new RequestAssignGuildLeader { TargetAccountSUID = 2 }); Drain(4000);
    Send(new RequestGetGuildDetail { GuildID = 2 }); Drain(800);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--guild-member")
{
    Thread.Sleep(1200);
    ulong steam = 76561198000000042;
    Send(new SteamLoginRequest { SteamID = steam }); Drain(800);
    Send(new RequestDisbandGuild()); Drain(500);
    for (int i = 0; i < 20 && guildInvite == 0; i++) Drain(300);
    Console.WriteLine("== member: accept");
    Send(new RequestGetIncomingGuildInvites()); Drain(300);
    Send(new RequestAcceptGuildInvite { InviteID = guildInvite }); Drain(4500);   // promote, demote, kick
    Console.WriteLine("== member: apply");
    Send(new RequestApplyToGuild { GuildName = "Orc Grinders", Message = "let me back in" }); Drain(400);
    Send(new RequestApplyToGuild { GuildName = "Orc Grinders", Message = "again" }); Drain(2500);
    Console.WriteLine("== member: hand leadership back");
    Send(new RequestAssignGuildLeader { TargetAccountSUID = 1 }); Drain(1000);
    Send(new RequestLeaveGuild()); Drain(800);
    tcp.Close();
    return;
}
if (args.Length > 1 && args[1] == "--owner-accept")
{
    Send(new SteamLoginRequest()); Drain(1000);
    Send(new RequestGetFriendRequests()); Drain(600);
    Send(new RequestAcceptFriendRequest { AccountSUID = 2 }); Drain(600);
    Send(new RequestGetFriends()); Drain(800);
    tcp.Close();
    return;
}
Send(new SteamLoginRequest()); Drain(1500);
Send(new RequestFullPlayerAccountPush()); Drain(1500);
foreach (var m in new BotNetMessage[] { new RequestPlayerMessages(), new RequestPlayerDecks(), new RequestPlayerStats(), new RequestStarAwardsEarned(), new RequestStoreData(), new RequestGetFriends(), new RequestGetFriendRequests(), new RequestChatFilterOptionChange(), new RequestDiscordAuthentication(), new RequestMapList(), new RequestSceneContent { SceneID = eSceneID.HomePage } }) { Send(m); Drain(600); }
Send(new RequestPostLoginPackets()); Drain(1000);
Console.WriteLine("== quest replace test");
Send(new RequestReplaceQuest { QuestGUIDs = new System.Collections.Generic.List<ulong> { 10041 } }); Drain(800);
Send(new RequestReplaceQuest { QuestGUIDs = new System.Collections.Generic.List<ulong> { 3 } }); Drain(800);
Send(new RequestPlayerAddDeck { DeckName = "Test deck", DeckProtoGUID = 0, DeckIcon = "" }); Drain(600);
Send(new RequestPlayerAddDeck { DeckName = "Test deck", DeckProtoGUID = 0, DeckIcon = "" }); Drain(600);
Send(new RequestPlayerPostDeckUpdate { DeckGUID = 1, Name = "Test deck", Items = new System.Collections.Generic.List<RequestPlayerPostDeckUpdateDetail> { new() { InventoryProtoGUID = 100020, Slot = 0 }, new() { InventoryProtoGUID = 100040, Slot = 1 }, new() { InventoryProtoGUID = 100962, Slot = 11 }, new() { InventoryProtoGUID = 100960, Slot = 12 } } }); Drain(600);
Send(new RequestPlayerDecks()); Drain(600);
Send(new RequestPlayerDeckDetail { DeckGUID = 1 }); Drain(600);
Send(new RequestPlayerChangeDeckMeta { DeckGUID = 1, DeckName = "Renamed", DeckIcon = "" }); Drain(600);
Send(new RequestCurrentChallengeLeaderboardInfo()); Drain(600);
Send(new RequestPreviousChallengeLeaderboardInfo()); Drain(600);
Send(new RequestStartCampaignMission { CampaignID = 1, MissionID = 1 }); Drain(600);
Send(new RequestOfflineTutorialCompleted { GameMapID = 1 }); Drain(600);
Send(new RequestPlayerDeleteDeck { DeckGUID = 1 }); Drain(600);
Send(new RequestInsertPartIntoSlot { TrapProtoGUID = 100517, PartProtoGUID = 101027, SlotNumber = 1 }); Drain(600);
Send(new RequestUpdateNameplate { SelectedAvatar = 102048, SelectedBackground = 102381, SelectedBadge = 102032, SelectedTitle = 102653 }); Drain(600);
Send(new RequestRemoveNewInventoryFlag { AccountSUID = 1 }); Drain(600);
// ---- lobby test
Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "CampaignSolo", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, MapGUID = 10001 }); Drain(800);
Send(new RequestLobbyDeckList { LobbyID = lobbyId }); Drain(600);
Send(new RequestPlayerPostDeckUpdate { DeckGUID = 2, Name = "Potion deck", Items = new System.Collections.Generic.List<RequestPlayerPostDeckUpdateDetail> { new() { InventoryProtoGUID = 100962, Slot = 11 }, new() { InventoryProtoGUID = 100960, Slot = 12 } } }); Drain(400);
Send(new RequestLobbySelectDeck { LobbyID = lobbyId, SelectedDeck = 2 }); Drain(600);
Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(600);
Send(new RequestLobbySelectPlayerSkin { LobbyID = lobbyId, SelectedSkin = 100881, HeroicDyeUnlockID = 101394 }); Drain(600);
Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   game-ended call: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=win&rift=25&riftmax=25&secs=300&coin=26000&traps=40&wavesecs=378&stats=Kills:0,MinionKills:312,TrapKills:250,MobDamageDealt:123456.78,BestCombo:9,CombosEarned:14,WaveCount:7,baseKillScore:4520,comboScore:2310.5,DeathScoreMultiplier:8,TimeScoreMultiplier:1,RiftPointScoreMultiplier:4,WaveScoreMultiplier:1,TotalDynamicScore:218592,ParTimeForStar:300,ConsumableUses0:3,ConsumableUses1:0").Result);
Drain(1500);
Send(new RequestLeaderboardInfo { MapID = 10001, PlayerName = "", LeaderboardType = eLeaderboardType.ByScore, SearchType = eLeaderboardSearchType.Top, PlayerCount = 1 }); Drain(500);
// ---- endless test: reached wave 17 (16 defeated) -> 3 stars, star chest, wave achievement
Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "EndlessSolo", GameType = eGameType.PVERift, MapGUID = 20001 }); Drain(800);
Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100120, IsCharacterSelected = true }); Drain(600);
Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   endless game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=loss&rift=0&riftmax=25&secs=1500&coin=60000&traps=80&stats=MinionKills:900,WaveCount:17,baseKillScore:30000,comboScore:5000,DeathScoreMultiplier:5.25,TimeScoreMultiplier:1,RiftPointScoreMultiplier:1,WaveScoreMultiplier:2.4,TotalDynamicScore:441000,ParTimeForStar:300").Result);
Drain(1500);
// ---- weekly challenge test: lobby with the challenge loadout, a win, leaderboards
if (challenge != null)
{
    Send(new CurrentWeeklyChallengeViewed()); Drain(500);
    Send(new RequestDirectLobbyCreate { PlayerName = "Orc Slayer", LobbyName = "WeeklyChallengeGame", GameType = eGameType.Challenge, MapGUID = challenge.GameMapID }); Drain(800);
    Send(new RequestLobbyDeckList { LobbyID = lobbyId }); Drain(600);
    Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = challenge.AllowedHeroes[0], IsCharacterSelected = true }); Drain(600);
    Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true }); Drain(1500);
    using (var http = new System.Net.Http.HttpClient()) Console.WriteLine("   challenge game-ended: " + http.GetStringAsync($"http://127.0.0.1:8302/game-ended?key={joinKey}&result=win&rift=1&riftmax=1&secs=480&coin=9000&traps=20&wavesecs=420&stats=Kills:0,Deaths:2,MinionKills:200,NumSmallMinionKills:150,NumLargeMinionKills:45,NumBossKills:5,BestCombo:6,WaveCount:6,baseKillScore:2650,comboScore:900,DeathScoreMultiplier:6.48,TimeScoreMultiplier:1,RiftPointScoreMultiplier:1.17,WaveScoreMultiplier:1,TotalDynamicScore:26914,ParTimeForStar:300").Result);
    Drain(1500);
    Send(new RequestChallengeLeaderboardInfo { MapID = challenge.GameMapID, PlayerCount = 1 }); Drain(500);
    Send(new RequestCurrentChallengeLeaderboardInfo { PlayerCount = 1 }); Drain(500);
    Send(new RequestPreviousChallengeLeaderboardInfo { PlayerCount = 1 }); Drain(500);
}
// ---- progression test: inbox, open chests, upgrade a trap
Send(new RequestPlayerMessages()); Drain(800);
for (ulong id = 1; id <= 6; id++) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(800); }
foreach (ulong t in new ulong[] { 100036, 100040, 100036 }) { Send(new RequestUpgradeTrap { TrapProtoGUID = t }); Drain(500); }
// ---- hero store test
Send(new RequestStoreData { Locale = "en" }); Drain(800);
foreach (ulong o in new ulong[] { 5001, 5001, 7595 }) { Send(new RequestVirtualCurrencyTransaction { OfferID = o, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(800); }
// ---- vanity store test: buy chests with gibs, open them
foreach (ulong o in new ulong[] { 9051, 9052, 9304, 9010, 9011 }) { Send(new RequestVirtualCurrencyTransaction { OfferID = o, CurrencyType = ePriceCurrencyType.Gibs, Quantity = 1 }); Drain(600); }
Send(new RequestPlayerMessages()); Drain(800);
for (ulong id = 7; id <= 14; id++) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(800); }
Console.WriteLine("== tier chest test");
foreach (ulong o in new ulong[] { 9001, 9004 }) { Send(new RequestVirtualCurrencyTransaction { OfferID = o, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(600); }
Send(new RequestVirtualCurrencyTransaction { OfferID = 9002, CurrencyType = ePriceCurrencyType.Gibs, Quantity = 1 }); Drain(600);
for (ulong id = 11; id <= 12; id++) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(600); }
Console.WriteLine("== skin test");
Send(new RequestStoreData { Locale = "en" }); Drain(800);
foreach (ulong o in new ulong[] { 1100361, 1100361 }) { Send(new RequestVirtualCurrencyTransaction { OfferID = o, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(600); }
for (ulong id = 1; id <= 25; id++) { Send(new RequestClaimMessageItems { PlayerMessageID = id }); Drain(300); }
// ---- guild test
Console.WriteLine("== guild test");
Send(new RequestCheckGuildName { Name = "ab" }); Drain(300);
Send(new RequestCheckGuildName { Name = "Orc Grinders" }); Drain(300);
Send(new RequestCheckGuildTag { Tag = "TOOLONG" }); Drain(300);
Send(new RequestCreateGuild { GuildName = "Orc Grinders", GuildTag = "grnd" }); Drain(600);
Send(new RequestCreateGuild { GuildName = "Second", GuildTag = "SEC" }); Drain(400);
Send(new RequestCheckGuildTag { Tag = "GRND" }); Drain(300);
Send(new RequestGetGuildDetail { GuildID = 1 }); Drain(400);
Send(new RequestSetGuildMOTD { MOTD = "Traps first, questions later" }); Drain(400);
Send(new RequestSetGuildDescription { Description = "Revival guild" }); Drain(400);
Send(new RequestToggleGuildAcceptingApplications { GuildID = 1, IsAcceptingApplications = false }); Drain(400);
Send(new RequestGuildListSearchByName { GuildName = "orc", OnlyGuildsAcceptingApplications = false }); Drain(400);
Send(new RequestSendGuildInvite { TargetPlayerName = "Somebody" }); Drain(300);
Send(new RequestGetPlayerProfile { TargetAccountSUID = 1 }); Drain(300);
Send(new RequestGetApplicationsForGuild()); Drain(300);
Send(new RequestLeaveGuild()); Drain(300);
Send(new RequestGetGuildDetailByTag { GuildTag = "grnd" }); Drain(400);
Send(new RequestDisbandGuild()); Drain(600);
Send(new RequestGetGuildDetail { GuildID = 1 }); Drain(300);
Send(new RequestCreateGuild { GuildName = "Orc Grinders", GuildTag = "GRND" }); Drain(600);
// ---- consumables store test
Console.WriteLine("== consumables test");
Send(new RequestStoreData { Locale = "en" }); Drain(600);
Send(new RequestVirtualCurrencyTransaction { OfferID = 3_000_000 + 100960, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(600);
Send(new RequestVirtualCurrencyTransaction { OfferID = 3_000_000 + 102222, CurrencyType = ePriceCurrencyType.Skulls, Quantity = 1 }); Drain(600);
