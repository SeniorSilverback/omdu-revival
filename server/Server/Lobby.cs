// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Lobbies, solo or with friends (the "party"): create -> invite friends -> everyone picks deck,
// hero and skin -> everyone ready -> the leader's PC hosts the match, the others join it.
// Message order follows a real 2019 session recorded in the Dashboard's output_log:
//   PushLobbyJoined, DataLobbyDetail (SelectTeam), DataLobbyDetail (SelectCharacters)
//   RequestLobbyDeckList -> ResponseLobbyDeckList
//   RequestLobbySelectDeck / SelectCharacter / SelectPlayerSkin / UpdateDeck -> DataLobbyDetail
//   RequestLobbySelectReady -> DataLobbyDetail (Launching, InGame), DataStartGame
//   game exits -> DataLobbyEvent LobbyLeft
// Invites: ServerInviteToLobby (leader) -> ServerAckInviteToLobby; RecipientRequestInviteToLobby
// (friend's popup) -> ResponseServerInviteToLobby -> ResponseServerAckInviteToLobby (friend),
// RecipientResponseInviteToLobby (leader), then the friend joins like the leader did.
// Every change is sent to all members as a DataLobbyDetail.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using NetworkProtocols;

namespace OMDU.Server;

public sealed class Lobby
{
    public sealed class Member
    {
        public Session Session;
        public Accounts.Account Account;
        public ulong MemberId;
        public ulong DeckId;
        public ulong HeroGuid;
        public bool HeroSelected;
        public ulong SkinGuid;
        public ulong DyeId;
        public bool Ready;
        public uint Team = 1;           // Sabotage: 1 or 2 (other matches: always 1)
        public int JoinKey;
        public List<Decks.Card> LobbyDeckOverride;   // deck edits made inside the lobby
    }

    public ulong Id;
    public eGameType GameType;
    public ulong MapId;
    public string Name = "";
    public ulong KeystoneId;          // Chaos Trials: the leader's key (0 for other matches)
    public List<ulong> KeystoneMods = new();
    public eLobbyState State = eLobbyState.LobbyState_Game_SelectTeam;
    public readonly List<Member> Members = new();
    public readonly HashSet<ulong> PendingInvites = new();   // account SUIDs
    public Member Owner => Members.FirstOrDefault();
    public bool InGame => State == eLobbyState.LobbyState_Game_InGame;
    public bool IsSabotage => GameType is eGameType.DirectSabotage or eGameType.MatchmadeSabotage;
    public const int SabotageTeamSize = 3;
    public int Capacity => IsSabotage ? 2 * SabotageTeamSize : MaxMembers;
    public Challenges.Challenge Challenge => Challenges.ByMap(MapId);

    // The member of a session, and its deck (a weekly challenge brings its own).
    public Member Of(Session s) { lock (Members) return Members.FirstOrDefault(m => m.Session == s); }
    public Decks.Deck DeckOf(Member m) => Challenge is Challenges.Challenge c ? Challenges.DeckOf(c) : Accounts.With(m.Account, () => Decks.Find(m.DeckId));

    public static int MaxMembers => (int)Math.Max(1, ServerConfig.Current.MaxPartySize);
    private static long _nextId = 1000;
    private static ulong _nextMember = 1;
    private static readonly Random Rng = new();
    private static readonly ConcurrentDictionary<ulong, Lobby> All = new();

    // ---------------------------------------------------------------- messages

    private GameLobbyMember MemberEntry(Member m) => Accounts.With(m.Account, () =>
    {
        Decks.Deck deck = DeckOf(m);
        PlayerState p = PlayerState.Current;
        return new GameLobbyMember
        {
            SessionToken = m.Session.SessionToken,
            MemberID = (uint)m.MemberId,
            Name = Accounts.CurrentName,
            GuildID = Guilds.MyId, GuildTag = Guilds.MyTag, GuildName = Guilds.MyName,
            Ready = m.Ready,
            Team = m.Team,
            SelectedCharacter = m.HeroGuid,
            IsCharacterSelected = m.HeroSelected,
            GameSessionPlayerGUID = m.JoinKey,
            AccountSUID = m.Session.AccountSUID,
            PartyID = 0,
            Level = p.Level, Avatar = p.Avatar, Badge = p.Badge, Background = p.Background, Title = p.Title,
            IsPendingInvite = false,
            IsRobotEmployee = false,
            SelectedPlayerSkin = m.SkinGuid,
            SelectedDeckGUID = m.DeckId,
            SelectedDeck = deck != null ? Decks.ToEntry(deck, m.LobbyDeckOverride) : new DeckEntry(),
            PlayerBoosts = new List<PlayerBoostStatus>(),
            IsStreamModeEnabled = false,
        };
    });

    private DataLobbyDetail Detail()
    {
        List<Member> members;
        lock (Members) members = Members.ToList();
        return new DataLobbyDetail
        {
            LobbyID = Id,
            GameType = GameType,
            OwnerSessionToken = Owner?.Session.SessionToken ?? 0,
            Name = Name,
            CurrentState = State,
            GameMapGUID = MapId,
            Description = "",
            IsPublicLobby = false,
            Members = members.Select(MemberEntry).Concat(TestPlaceholder(members)).ToList(),
        };
    }

    // Testing Sabotage alone (Sabotage.AllowEmptyTeam): the Dashboard only enables the team page's
    // Launch with someone on each team, so an empty team shows a placeholder there.
    private IEnumerable<GameLobbyMember> TestPlaceholder(List<Member> members)
    {
        if (!IsSabotage || !ServerConfig.Current.Sabotage.AllowEmptyTeam || State != eLobbyState.LobbyState_Game_SelectTeam) yield break;
        foreach (uint team in new[] { 1u, 2u })
            if (!members.Any(m => m.Team == team))
                yield return new GameLobbyMember
                {
                    MemberID = 900000 + team, Name = "Empty slot (test)", Team = team,
                    GuildName = "", GuildTag = "", Ready = false, Level = 1,
                    SelectedDeck = new DeckEntry(), PlayerBoosts = new List<PlayerBoostStatus>(),
                };
    }

    // The lobby's state for the requester (as the reply) and for everyone else (pushed).
    private IEnumerable<BotNetMessage> Broadcast(Session requester, BotNetMessage request)
    {
        DataLobbyDetail d = Detail();
        foreach (Member m in Members.ToList())
            if (m.Session != requester) _ = m.Session.Connection.Send(Reply.Push(m.Session, Detail()));
        if (request != null) yield return Reply.To(request, d);
        else if (requester != null) yield return Reply.Push(requester, d);
    }

    private void PushAll(Func<Session, BotNetMessage> make, Session except = null)
    {
        foreach (Member m in Members.ToList())
            if (m.Session != except) _ = m.Session.Connection.Send(Reply.Push(m.Session, make(m.Session)));
    }

    private static Lobby Current(Session s, ulong lobbyId, BotNetMessage r, out Member member, out BotNetMessage error)
    {
        error = null;
        member = s.Lobby?.Of(s);
        if (s.Lobby == null || member == null || (lobbyId != 0 && s.Lobby.Id != lobbyId))
        {
            Log.Warn($"{r.GetType().Name} for lobby {lobbyId}, but we are not in it");
            error = Reply.To(r, new ResponseLobbyRequest { LobbyID = lobbyId, Result = eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE });
        }
        return s.Lobby;
    }

    private Member AddMember(Session s, ulong deckId)
    {
        var m = new Member
        {
            Session = s, Account = s.Account,
            MemberId = (ulong)System.Threading.Interlocked.Increment(ref _nextMember),
            JoinKey = Rng.Next(100000, int.MaxValue),
            DeckId = deckId,
        };
        lock (Members)
        {
            // Sabotage: the leader starts on team 1, everyone else on the smaller team.
            if (IsSabotage && Members.Count > 0)
                m.Team = Members.Count(x => x.Team == 1) <= Members.Count(x => x.Team == 2) ? 1u : 2u;
            Members.Add(m);
        }
        s.Lobby = this;
        return m;
    }

    // ---------------------------------------------------------------- handlers

    public static IEnumerable<BotNetMessage> Create(Session s, RequestDirectLobbyCreate r)
    {
        GameMap map = GameData.FindMap(r.MapGUID);
        if (map == null)
        {
            Log.Warn($"Lobby requested for unknown map {r.MapGUID}");
            yield return Reply.To(r, new ResponseLobbyRequest { Result = eLobbyRequestResult.LobbyRequest_Failed_NoCreate });
            yield break;
        }
        if (s.Lobby != null) RemoveMember(s, "made a new lobby");
        var lobby = new Lobby
        {
            Id = (ulong)System.Threading.Interlocked.Increment(ref _nextId),
            GameType = r.GameType,
            MapId = r.MapGUID,
            Name = r.LobbyName ?? "",
        };
        lobby.AddMember(s, Challenges.ByMap(r.MapGUID)?.DeckId ?? Decks.FirstId());
        All[lobby.Id] = lobby;
        Log.Info($"Lobby {lobby.Id}: {map.MapDisplayName} ({r.GameType}), leader {Accounts.CurrentName}");
        if (s.Account != null) Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_InLobby);

        yield return Reply.Push(s, lobby.Joined(s));
        yield return Reply.To(r, lobby.Detail());
        if (lobby.IsSabotage) yield break;   // Sabotage: the team page first; the leader's Launch locks the teams
        lobby.State = eLobbyState.LobbyState_Game_SelectCharacters;   // -> hero select page
        yield return Reply.Push(s, lobby.Detail());
    }

    // ---------------------------------------------------------------- Sabotage team page

    public static IEnumerable<BotNetMessage> SelectTeam(Session s, RequestLobbySelectTeam r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        eLobbyRequestResult result =
            !l.IsSabotage || l.State != eLobbyState.LobbyState_Game_SelectTeam ? eLobbyRequestResult.LobbyRequest_Failed_InvalidState
            : r.Team is not (1 or 2) ? eLobbyRequestResult.LobbyRequest_Failed_InvalidTeam
            : m.Team != r.Team && l.Members.Count(x => x.Team == r.Team) >= SabotageTeamSize ? eLobbyRequestResult.LobbyRequest_Failed_TeamFull
            : eLobbyRequestResult.LobbyRequest_Succeeded;
        if (result != eLobbyRequestResult.LobbyRequest_Succeeded)
        {
            yield return Reply.To(r, new ResponseLobbyRequest { LobbyID = l.Id, Result = result });
            yield break;
        }
        m.Team = r.Team;
        Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} moved to team {r.Team}");
        foreach (BotNetMessage x in l.Broadcast(s, r)) yield return x;
    }

    public static IEnumerable<BotNetMessage> SelectMap(Session s, RequestLobbyMap r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        GameMap map = GameData.FindMap(r.MapID);
        if (m != l.Owner || l.State != eLobbyState.LobbyState_Game_SelectTeam || map == null || (l.IsSabotage && !GameData.IsSabotageMap(r.MapID)))
        {
            yield return Reply.To(r, new ResponseLobbyRequest { LobbyID = l.Id, Result = eLobbyRequestResult.LobbyRequest_Failed_InvalidState });
            yield break;
        }
        l.MapId = r.MapID;
        Log.Info($"Lobby {l.Id}: map changed to {map.MapDisplayName}");
        foreach (BotNetMessage x in l.Broadcast(s, r)) yield return x;
    }

    // The leader's Launch on the team page: both teams need someone, then everyone picks heroes.
    public static IEnumerable<BotNetMessage> LockTeams(Session s, RequestLobbyLockTeams r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        eLobbyRequestResult result =
            m != l.Owner || l.State != eLobbyState.LobbyState_Game_SelectTeam ? eLobbyRequestResult.LobbyRequest_Failed_InvalidState
            : l.IsSabotage && !ServerConfig.Current.Sabotage.AllowEmptyTeam && (!l.Members.Any(x => x.Team == 1) || !l.Members.Any(x => x.Team == 2)) ? eLobbyRequestResult.LobbyRequest_Failed_NotAllPlayersOnTeam
            : eLobbyRequestResult.LobbyRequest_Succeeded;
        if (result != eLobbyRequestResult.LobbyRequest_Succeeded)
        {
            Log.Info($"Lobby {l.Id}: teams not locked ({result})");
            yield return Reply.To(r, new ResponseLobbyRequest { LobbyID = l.Id, Result = result });
            yield break;
        }
        l.State = eLobbyState.LobbyState_Game_SelectCharacters;
        Log.Info($"Lobby {l.Id}: teams locked ({string.Join(" vs ", new[] { 1u, 2u }.Select(t => l.Members.Count(x => x.Team == t)))}), picking heroes");
        foreach (BotNetMessage x in l.Broadcast(s, r)) yield return x;
    }

    private PushLobbyJoined Joined(Session s) => new()
    {
        LobbyID = Id, Name = Name, GameType = GameType,
        OwnerSessionToken = Owner?.Session.SessionToken ?? s.SessionToken,
        CurrentState = State, KeystoneModifierGUIDs = KeystoneMods.ToList(),
    };

    // Chaos Trials: play one of your keys. The key decides the map; the match is hosted as usual.
    public static IEnumerable<BotNetMessage> CreateKeystone(Session s, RequestCreateLobbyKeystone r)
    {
        Chaos.Key key = Chaos.Find(r.KeystoneID);
        GameMap map = key != null ? GameData.FindMap(key.Map) : null;
        if (key == null || map == null)
        {
            Log.Warn($"Chaos lobby requested for key {r.KeystoneID}, which {(key == null ? "this account does not have" : $"has unknown map {key.Map}")}");
            yield return Reply.To(r, new ResponseLobbyRequest { Result = eLobbyRequestResult.LobbyRequest_Failed_NoCreate });
            yield break;
        }
        if (s.Lobby != null) RemoveMember(s, "made a new lobby");
        var lobby = new Lobby
        {
            Id = (ulong)System.Threading.Interlocked.Increment(ref _nextId),
            GameType = eGameType.PVEDirectKeystone,
            MapId = key.Map,
            Name = r.LobbyName ?? "",
            KeystoneId = key.Id,
            KeystoneMods = key.Mods.ToList(),
        };
        lobby.AddMember(s, Decks.FirstId());
        All[lobby.Id] = lobby;
        Log.Info($"Lobby {lobby.Id}: Chaos Trial {Chaos.BucketName(key.Bucket)} tier {key.Level} on {map.MapDisplayName} ({key.Mods.Count} modifiers), leader {Accounts.CurrentName}");
        if (s.Account != null) Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_InLobby);
        yield return Reply.Push(s, lobby.Joined(s));
        yield return Reply.To(r, lobby.Detail());
        lobby.State = eLobbyState.LobbyState_Game_SelectCharacters;
        yield return Reply.Push(s, lobby.Detail());
    }

    public static IEnumerable<BotNetMessage> DeckList(Session s, RequestLobbyDeckList r)
    {
        Lobby l = Current(s, r.LobbyID, r, out _, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        yield return Reply.To(r, new ResponseLobbyDeckList
        {
            Result = eLobbyRequestResult.LobbyRequest_Succeeded,
            Decks = l?.Challenge is Challenges.Challenge c ? new List<DeckEntry> { Challenges.DeckEntryOf(c) }
                  : Decks.All().Select(d => Decks.ToEntry(d)).ToList(),
        });
    }

    public static IEnumerable<BotNetMessage> SelectDeck(Session s, RequestLobbySelectDeck r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        if (l.Challenge == null)   // the challenge loadout can't be swapped
        {
            if (Decks.Find(r.SelectedDeck) == null)
            {
                yield return Reply.To(r, new ResponseLobbyRequest { LobbyID = l.Id, Result = eLobbyRequestResult.LobbyRequest_Failed_DeckDNE });
                yield break;
            }
            m.DeckId = r.SelectedDeck;
            m.LobbyDeckOverride = null;
            Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} picked deck #{m.DeckId}");
        }
        foreach (var x in l.Broadcast(s, r)) yield return x;
    }

    public static IEnumerable<BotNetMessage> SelectCharacter(Session s, RequestLobbySelectCharacter r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        m.HeroGuid = r.SelectedCharacter;
        m.HeroSelected = r.IsCharacterSelected;
        string name = GameData.Items.TryGetValue(r.SelectedCharacter, out var hero) ? hero.Name : r.SelectedCharacter.ToString();
        Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} picked {name}{(r.IsCharacterSelected ? " (locked in)" : "")}");
        foreach (var x in l.Broadcast(s, r)) yield return x;
    }

    public static IEnumerable<BotNetMessage> SelectSkin(Session s, RequestLobbySelectPlayerSkin r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        m.SkinGuid = r.SelectedSkin;
        m.DyeId = r.HeroicDyeUnlockID;
        yield return Reply.Push(s, new DataLobbyEvent { LobbyID = l.Id, EventCode = eLobbyEventCodes.SkinChanged, Value = 0 });
        foreach (var x in l.Broadcast(s, r)) yield return x;
    }

    public static IEnumerable<BotNetMessage> UpdateDeck(Session s, RequestLobbyUpdateDeck r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        if (l.Challenge == null)   // the challenge loadout is fixed
        {
            m.LobbyDeckOverride = (r.Items ?? new()).Select(i => new Decks.Card { ItemGuid = i.InventoryProtoGUID, Slot = (int)i.Slot }).ToList();
            // Changes made in the lobby are kept, the same way the Dashboard saves them to the deck afterwards.
            if (r.DeckGUID != 0) Decks.SetCards(r.DeckGUID, m.LobbyDeckOverride);
            Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} edited the deck in the lobby ({m.LobbyDeckOverride.Count} cards)");
        }
        foreach (var x in l.Broadcast(s, r)) yield return x;
    }

    public static IEnumerable<BotNetMessage> SelectReady(Session s, RequestLobbySelectReady r)
    {
        Lobby l = Current(s, r.LobbyID, r, out Member m, out BotNetMessage error);
        if (error != null) { yield return error; yield break; }
        m.Ready = r.Ready;
        Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} {(r.Ready ? "ready" : "not ready")}");
        foreach (var x in l.Broadcast(s, r)) yield return x;
        if (!m.Ready) yield break;

        List<Member> members;
        lock (l.Members) members = l.Members.ToList();
        if (members.Any(x => !x.Ready)) yield break;                     // waiting for the others
        if (members.Any(x => !x.HeroSelected || x.HeroGuid == 0))
        {
            Log.Warn($"Lobby {l.Id}: everyone is ready but not everyone has a hero, waiting");
            yield break;
        }
        if (l.State == eLobbyState.LobbyState_Game_Launching || l.InGame) yield break;

        l.State = eLobbyState.LobbyState_Game_Launching;
        foreach (var x in l.Broadcast(s, null)) yield return x;

        bool dedicated = Dedicated.For(l);
        List<int> matchPorts = new();
        string error2 = dedicated ? Dedicated.Reserve(l, out matchPorts) : null;
        error2 ??= GameLaunch.Prepare(l);
        if (error2 != null && dedicated) Dedicated.Release(matchPorts);
        if (error2 != null)
        {
            Log.Error($"Lobby {l.Id}: could not prepare the game: {error2}");
            l.State = eLobbyState.LobbyState_Game_SelectCharacters;
            foreach (Member x in members) x.Ready = false;
            l.PushAll(ss => new DataLobbyEvent { LobbyID = l.Id, EventCode = eLobbyEventCodes.GameCanceled, Value = 0 }, except: s);
            yield return Reply.Push(s, new DataLobbyEvent { LobbyID = l.Id, EventCode = eLobbyEventCodes.GameCanceled, Value = 0 });
            foreach (var x in l.Broadcast(s, null)) yield return x;
            yield break;
        }

        l.State = eLobbyState.LobbyState_Game_InGame;
        foreach (var x in l.Broadcast(s, null)) yield return x;
        foreach (Member x in members)
        {
            GameLaunch.Expect(x.JoinKey, x.Session, l, x, members);
            if (x.Account != null) Social.PresenceChanged(x.Account, ePlayerPresence.PlayerPresence_InGame);
        }
        // Dedicated match: this server starts a game server and sends everyone to it once it's up.
        if (dedicated && Dedicated.AutoTestRuns > 0)
        {
            int runs = Dedicated.AutoTestRuns; Dedicated.AutoTestRuns = 0;
            Dedicated.StartAutoTest(l, members, GameData.FindMap(l.MapId).MapName, matchPorts, runs);
            Log.Info($"Lobby {l.Id}: autotest, {runs} bot-only match(es); nobody joins");
            yield break;
        }
        if (dedicated)
        {
            Dedicated.Start(l, members, GameData.FindMap(l.MapId).MapName, matchPorts);
            Log.Info($"Lobby {l.Id}: dedicated match starting ({members.Count} player{(members.Count == 1 ? "" : "s")})");
            yield break;
        }
        // The leader's game hosts the map (our launcher swaps 127.0.0.1 for the map prepared above);
        // everyone else connects to the leader's PC.
        foreach (Member x in members)
        {
            uint ip = x == l.Owner ? 0x0100007Fu : HostAddressFor(l.Owner.Session, x.Session);
            // Sabotage: the other team plays on the second server on the leader's PC.
            int port = l.IsSabotage && x.Team != l.Owner.Team ? GameLaunch.SabotageSecondPort : 7777;
            var start = new DataStartGame
            {
                TargetIP = ip, Port = (uint)port, PlayerJoinKey = x.JoinKey,
                GameStateID = Guid.NewGuid(), AdditionaGameLaunchParams = "",
            };
            if (x.Session == s) yield return Reply.Push(s, start);
            else _ = x.Session.Connection.Send(Reply.Push(x.Session, start));
            if (x != l.Owner) Log.Info($"Lobby {l.Id}: {x.Account?.Name} joins the host at {new IPAddress(ip)}:{port}{(port != 7777 ? " (other Sabotage team)" : "")}");
        }
        Log.Info($"Lobby {l.Id}: game starting ({members.Count} player{(members.Count == 1 ? "" : "s")})");
    }

    // The host's address as seen from another player. If the host plays on the server's own PC,
    // its connection comes from 127.0.0.1; the other player then reaches it at the address they used
    // to reach the server (e.g. its Tailscale address).
    private static uint HostAddressFor(Session host, Session other)
    {
        IPAddress a = Net.V4(host.Connection.RemoteAddress);
        // The leader plays on this server's PC: the other player reaches that PC (see Net).
        if (a == null || IPAddress.IsLoopback(a)) return Net.ServerAddressFor(other);
        return Net.Pack(a);
    }

    public static IEnumerable<BotNetMessage> Leave(Session s, RequestLobbyLeave r)
    {
        ulong id = s.Lobby?.Id ?? r.LobbyID;
        RemoveMember(s, "left");
        yield return Reply.Push(s, new DataLobbyEvent { LobbyID = id, EventCode = eLobbyEventCodes.LobbyLeft, Value = 0 });
        yield return Reply.To(r, new ResponseLobbyRequest { LobbyID = id, Result = eLobbyRequestResult.LobbyRequest_Succeeded });
    }

    // Takes a player out of their lobby. When the leader goes, the lobby closes for everyone.
    public static void RemoveMember(Session s, string why)
    {
        Lobby l = s.Lobby;
        if (l == null) return;
        s.Lobby = null;
        Member m = l.Of(s);
        bool wasOwner = m != null && m == l.Owner;
        lock (l.Members) if (m != null) l.Members.Remove(m);
        Chat.LeftParty(s, l.Id);
        Log.Info($"Lobby {l.Id}: {m?.Account?.Name ?? "player"} {why}");
        if (s.Account != null) Social.PresenceChanged(s.Account, Accounts.SessionOf(s.Account.Suid) == s ? ePlayerPresence.PlayerPresence_Online : ePlayerPresence.PlayerPresence_Offline);
        if (wasOwner || l.Members.Count == 0)
        {
            All.TryRemove(l.Id, out _);
            foreach (Member other in l.Members.ToList())
            {
                other.Session.Lobby = null;
                _ = other.Session.Connection.Send(Reply.Push(other.Session, new DataLobbyEvent { LobbyID = l.Id, EventCode = eLobbyEventCodes.LobbyLeft, Value = 0 }));
                if (other.Account != null) Social.PresenceChanged(other.Account, ePlayerPresence.PlayerPresence_Online);
            }
            if (l.Members.Count > 0) Log.Info($"Lobby {l.Id}: closed (the leader left)");
            Chat.PartyClosed(l.Members.Select(x => x.Session).ToList(), l.Id);
            lock (l.Members) l.Members.Clear();
        }
        else if (!l.InGame) l.PushAll(ss => l.Detail());
    }

    // A Dashboard that drops while its player's game runs (a network blip, the Dashboard restarted)
    // used to take the player out of the match's lobby, and the leader's closed it for everyone:
    // the results then had nowhere to go and the Dashboard offered "rejoin", which started the map
    // again alone. Now the player stays in the lobby until their game ends, and a Dashboard that
    // logs in again is put back in their place (Reattach).
    public static bool KeepInGame(Session s)
    {
        Lobby l = s.Lobby;
        if (l == null || !l.InGame || l.Of(s) == null) return false;
        Log.Info($"Lobby {l.Id}: {s.Account?.Name ?? "a player"}'s Dashboard dropped during the match; kept in the lobby for when it's back");
        return true;
    }

    public static void Reattach(Session s)
    {
        foreach (Lobby l in All.Values)
        {
            if (!l.InGame) continue;
            Member m;
            lock (l.Members) m = l.Members.FirstOrDefault(x => x.Account != null && x.Account.Suid == s.AccountSUID && x.Session != s);
            if (m == null) continue;
            Session old = m.Session;
            m.Session = s;
            s.Lobby = l;
            if (old != null) old.Lobby = null;
            GameLaunch.Rebind(old, s);
            Log.Info($"Lobby {l.Id}: {s.Account?.Name ?? "a player"}'s Dashboard is back during the match; results will go to it");
            return;
        }
    }

    // Called (via the launcher) when a player's game has exited: return that player to the Dashboard
    // menus instead of offering to rejoin. The lobby closes once every player is back.
    public static IEnumerable<BotNetMessage> GameEnded(Session s, bool leave = true)
    {
        Lobby l = s.Lobby;
        if (l == null) yield break;
        s.Lobby = null;
        Member m = l.Of(s);
        lock (l.Members) if (m != null) l.Members.Remove(m);
        Chat.LeftParty(s, l.Id);
        if (l.Members.Count == 0) { All.TryRemove(l.Id, out _); l.State = eLobbyState.LobbyState_Game_Finished; }
        if (s.Account != null) Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_Online);
        Log.Info($"Lobby {l.Id}: game finished for {m?.Account?.Name ?? "player"}, returning to the Dashboard");
        var d = l.Detail();
        d.CurrentState = eLobbyState.LobbyState_Game_Finished;
        if (m != null) d.Members.Insert(0, l.MemberEntry(m));
        yield return Reply.Push(s, d);
        if (leave) yield return Reply.Push(s, new DataLobbyEvent { LobbyID = l.Id, EventCode = eLobbyEventCodes.LobbyLeft, Value = 0 });
    }

    // ---------------------------------------------------------------- invites (the party)

    public static IEnumerable<BotNetMessage> Invite(Session s, ServerInviteToLobby r)
    {
        Lobby l = s.Lobby;
        Accounts.Account target = Accounts.BySuid(r.AccountSUID) ?? Accounts.ByName(r.PlayerName);
        eLobbyRequestResult st =
            l == null ? eLobbyRequestResult.LobbyRequest_Failed_NotInLobby
            : l.Owner?.Session != s ? eLobbyRequestResult.LobbyRequest_Failed_NotOwner
            : target == null || target.Suid == s.AccountSUID ? eLobbyRequestResult.LobbyRequest_Failed_PlayerDNE
            : !Accounts.IsOnline(target.Suid) ? eLobbyRequestResult.LobbyRequest_Failed_PlayerOffline
            : l.InGame || l.State == eLobbyState.LobbyState_Game_Launching ? eLobbyRequestResult.LobbyRequest_Failed_InvalidState
            : l.Members.Count + l.PendingInvites.Count >= l.Capacity ? eLobbyRequestResult.LobbyRequest_Failed_LobbyFull
            : l.PendingInvites.Contains(target.Suid) ? eLobbyRequestResult.LobbyRequest_Failed_InvitePending
            : eLobbyRequestResult.LobbyRequest_Succeeded;
        if (st == eLobbyRequestResult.LobbyRequest_Succeeded)
        {
            lock (l.PendingInvites) l.PendingInvites.Add(target.Suid);
            Accounts.Push(target.Suid, new RecipientRequestInviteToLobby
            {
                LobbyID = l.Id, LobbyGameType = l.GameType, LeaderName = Accounts.CurrentName, GuildTag = Guilds.MyTag,
            });
            Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} invited {target.Name}");
        }
        else Log.Info($"Lobby invite from {Accounts.CurrentName} to {r.PlayerName} refused: {st}");
        yield return Reply.To(r, new ServerAckInviteToLobby { LobbyID = l?.Id ?? 0, AccountSUID = r.AccountSUID, Status = st });
    }

    public static IEnumerable<BotNetMessage> AnswerInvite(Session s, ResponseServerInviteToLobby r)
    {
        All.TryGetValue(r.LobbyID, out Lobby l);
        bool wasInvited = false;
        if (l != null) lock (l.PendingInvites) wasInvited = l.PendingInvites.Remove(s.AccountSUID);
        Session leader = l?.Owner?.Session;

        if (!r.DidJoin)
        {
            Log.Info($"Lobby {r.LobbyID}: {Accounts.CurrentName} declined the invite");
            if (leader != null)
                _ = leader.Connection.Send(Reply.Push(leader, new RecipientResponseInviteToLobby
                {
                    LobbyID = r.LobbyID, AccountSUID = s.AccountSUID, Username = Accounts.CurrentName,
                    DidJoin = eLobbyInviteStatus.LobbyInviteStatus_Failed_Rejected,
                }));
            yield return Reply.To(r, new ResponseServerAckInviteToLobby { LobbyID = r.LobbyID, DidJoin = false, Status = eLobbyRequestResult.LobbyRequest_Succeeded });
            yield break;
        }

        eLobbyRequestResult st =
            l == null || leader == null ? eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE
            : !wasInvited ? eLobbyRequestResult.LobbyRequest_Failed
            : l.InGame || l.State == eLobbyState.LobbyState_Game_Launching ? eLobbyRequestResult.LobbyRequest_Failed_InvalidState
            : l.Members.Count >= l.Capacity ? eLobbyRequestResult.LobbyRequest_Failed_LobbyFull
            : eLobbyRequestResult.LobbyRequest_Succeeded;
        if (st != eLobbyRequestResult.LobbyRequest_Succeeded)
        {
            Log.Info($"Lobby {r.LobbyID}: {Accounts.CurrentName} could not join: {st}");
            yield return Reply.To(r, new ResponseServerAckInviteToLobby { LobbyID = r.LobbyID, DidJoin = true, Status = st });
            yield break;
        }

        if (s.Lobby != null && s.Lobby != l) RemoveMember(s, "joined another lobby");
        l.AddMember(s, l.Challenge?.DeckId ?? Decks.FirstId());
        Log.Info($"Lobby {l.Id}: {Accounts.CurrentName} joined ({l.Members.Count} players)");
        if (s.Account != null) Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_InLobby);
        _ = leader.Connection.Send(Reply.Push(leader, new RecipientResponseInviteToLobby
        {
            LobbyID = l.Id, AccountSUID = s.AccountSUID, Username = Accounts.CurrentName,
            DidJoin = eLobbyInviteStatus.LobbyInviteStatus_Succeeded,
        }));
        yield return Reply.To(r, new ResponseServerAckInviteToLobby { LobbyID = l.Id, DidJoin = true, Status = eLobbyRequestResult.LobbyRequest_Succeeded });
        yield return Reply.Push(s, l.Joined(s));
        foreach (var x in l.Broadcast(s, null)) yield return x;
        Chat.PartyChanged(l);
    }

    // A party member follows their leader into a lobby (no invite needed).
    public static void JoinParty(Session s, Lobby l)
    {
        if (l.InGame || l.Members.Count >= l.Capacity) return;
        if (s.Lobby != null && s.Lobby != l) RemoveMember(s, "followed the party leader");
        l.AddMember(s, l.Challenge?.DeckId ?? Decks.FirstId());
        Log.Info($"Lobby {l.Id}: {s.Account?.Name} joined with the party ({l.Members.Count} players)");
        if (s.Account != null) Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_InLobby);
        _ = s.Connection.Send(Reply.Push(s, l.Joined(s)));
        foreach (var x in l.Broadcast(s, null)) _ = s.Connection.Send(x);
        Chat.PartyChanged(l);
    }
}
