// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Parties: the friends list's "Invite to party". A party is a group of up to three players that
// stays together between matches; when its leader makes a lobby, the others are put in it too.
//   ServerInviteToParty (leader)  -> ServerAckInviteToParty; RecipientRequestInviteToParty (friend)
//   ResponseServerInviteToParty (friend's answer) -> ResponseServerAckInviteToParty (friend),
//       RecipientResponseInviteToParty (leader), PlayerJoinedParty (everyone)
//   ServerLeaveParty -> ServerAckLeaveParty; PlayerLeftParty / PartyClosed to the others
//   RequestKickPlayerFromParty -> ResponseKickPlayerFromParty; PushPlayerKickedFromParty
//   RequestPartyStatus -> ResponsePartyStatus; RequestPartyLeaderViewSync -> PushPartyLeaderViewSync
//   RequestDirectLobbyCreateParty -> a lobby with the whole party in it
//   RequestCreateLobbyKeystoneParty -> the same for a Chaos Key of the leader's
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public sealed class Party
{
    public const int MaxMembers = 3;
    public ulong Id;
    public ulong Leader;
    public readonly List<ulong> Members = new();      // account numbers, leader first
    public readonly HashSet<ulong> Invited = new();

    private static long _nextId;
    private static readonly ConcurrentDictionary<ulong, Party> All = new();
    // Leads a party of two or more (the party leader achievement).
    public static bool LeadsParty(ulong suid) => All.Values.Any(p => p.Leader == suid && p.Members.Count > 1);
    private static readonly object Gate = new();

    public static bool Handles(BotNetMessage m) =>
        m is ServerInviteToParty or ResponseServerInviteToParty or ServerLeaveParty or RequestKickPlayerFromParty
          or RequestPartyStatus or RequestPartyLeaderViewSync or RequestDirectLobbyCreateParty
          or RequestCreateLobbyKeystoneParty;

    public static IEnumerable<BotNetMessage> Handle(Session s, BotNetMessage msg)
    {
        lock (Gate)
        {
            return msg switch
            {
                ServerInviteToParty r => Invite(s, r),
                ResponseServerInviteToParty r => Answer(s, r),
                ServerLeaveParty r => LeaveRequest(s, r),
                RequestKickPlayerFromParty r => Kick(s, r),
                RequestPartyStatus r => new List<BotNetMessage> { Reply.To(r, Status(s.Party, r.PartyID)) },
                RequestPartyLeaderViewSync r => ViewSync(s, r),
                RequestDirectLobbyCreateParty r => CreateLobby(s, r),
                RequestCreateLobbyKeystoneParty r => WithParty(s, Lobby.CreateKeystone(s, new RequestCreateLobbyKeystone
                {
                    KeystoneID = r.KeystoneID, LobbyName = r.LobbyName,
                    RequestID = r.RequestID, SessionToken = r.SessionToken, SecurityToken = r.SecurityToken,
                }).ToList()),
                _ => new List<BotNetMessage>(),
            };
        }
    }

    public static NetworkPartyMember MemberCard(ulong suid, bool leader)
    {
        Accounts.Account a = Accounts.BySuid(suid);
        if (a == null) return new NetworkPartyMember { AccountSUID = suid, PlayerName = "", GuildTag = "", GuildName = "" };
        var card = Accounts.With(a, () => new NetworkPartyMember
        {
            AccountSUID = suid, PlayerName = a.Name, AccountLevel = PlayerState.Current.Level,
            Avatar = PlayerState.Current.Avatar, Background = PlayerState.Current.Background,
            Badge = PlayerState.Current.Badge, Title = PlayerState.Current.Title,
        });
        card.GuildTag = Guilds.TagOf(suid); card.GuildName = Guilds.NameOf(suid);
        card.IsLeader = leader;
        return card;
    }

    NetworkPartyMember Card(ulong suid) => MemberCard(suid, suid == Leader);

    void ToOthers(ulong except, Func<BotNetMessage> make)
    {
        foreach (ulong m in Members.Where(m => m != except).ToList()) Accounts.Push(m, make());
    }

    static ResponsePartyStatus Status(Party p, ulong asked) => p == null
        ? new ResponsePartyStatus { PartyID = asked, Status = ePartyOperationStatus.PartyNotFound, Members = new(), Invitees = new() }
        : new ResponsePartyStatus
        {
            PartyID = p.Id, Status = ePartyOperationStatus.Success,
            Members = p.Members.Select(p.Card).ToList(),
            Invitees = p.Invited.Select(i => MemberCard(i, false)).ToList(),
        };

    // ---------------------------------------------------------------- invites

    static List<BotNetMessage> Invite(Session s, ServerInviteToParty r)
    {
        Accounts.Account target = (r.AccountSUID != 0 ? Accounts.BySuid(r.AccountSUID) : null) ?? Accounts.ByName(r.PlayerName);
        Party p = s.Party;
        Session ts = target != null ? Accounts.SessionOf(target.Suid) : null;
        ePartyOperationStatus st =
            target == null || target.Suid == s.AccountSUID ? ePartyOperationStatus.PlayerNotFound
            : ts == null ? ePartyOperationStatus.RecipientOffline
            : p != null && p.Leader != s.AccountSUID ? ePartyOperationStatus.LeaderIneligible
            : ts.Party != null ? ePartyOperationStatus.RecipientAlreadyInParty
            : ts.Lobby != null && ts.Lobby.InGame ? ePartyOperationStatus.RecipientUnavailable
            : p != null && p.Invited.Contains(target.Suid) ? ePartyOperationStatus.RecipientAlreadyInvited
            : p != null && p.Members.Count + p.Invited.Count >= MaxMembers ? ePartyOperationStatus.PartyIsFull
            : ePartyOperationStatus.Success;
        var replies = new List<BotNetMessage>();
        if (st == ePartyOperationStatus.Success)
        {
            if (p == null)
            {
                p = new Party { Id = (ulong)System.Threading.Interlocked.Increment(ref _nextId), Leader = s.AccountSUID };
                p.Members.Add(s.AccountSUID);
                All[p.Id] = p;
                s.Party = p;
                Log.Info($"Party {p.Id}: made by {s.Account?.Name}");
            }
            p.Invited.Add(target.Suid);
            Accounts.Push(target.Suid, new RecipientRequestInviteToParty { PartyID = p.Id, Leader = p.Card(p.Leader) });
            Log.Info($"Party {p.Id}: {s.Account?.Name} invited {target.Name}");
        }
        else Log.Info($"Party invite from {s.Account?.Name} to {r.PlayerName} refused: {st}");
        replies.Add(Reply.To(r, new ServerAckInviteToParty { PartyID = p?.Id ?? 0, AccountSUID = target?.Suid ?? r.AccountSUID, Status = st }));
        return replies;
    }

    static List<BotNetMessage> Answer(Session s, ResponseServerInviteToParty r)
    {
        All.TryGetValue(r.PartyID, out Party p);
        bool invited = p != null && p.Invited.Remove(s.AccountSUID);
        var replies = new List<BotNetMessage>();
        if (!r.DidJoin)
        {
            if (p != null && invited)
            {
                Accounts.Push(p.Leader, new RecipientResponseInviteToParty
                {
                    PartyID = p.Id, AccountSUID = s.AccountSUID, PartyMember = MemberCard(s.AccountSUID, false), DidJoin = ePartyJoinResponses.PlayerRefused,
                });
                Log.Info($"Party {p.Id}: {s.Account?.Name} declined");
                p.CloseIfAlone();
            }
            replies.Add(Reply.To(r, new ResponseServerAckInviteToParty { PartyID = r.PartyID, Status = ePartyOperationStatus.Success }));
            return replies;
        }
        ePartyOperationStatus st =
            p == null ? ePartyOperationStatus.PartyNotFound
            : !invited ? ePartyOperationStatus.PlayerNotInvited
            : p.Members.Count >= MaxMembers ? ePartyOperationStatus.PartyIsFull
            : s.Party != null && s.Party != p ? ePartyOperationStatus.RecipientAlreadyInParty
            : ePartyOperationStatus.Success;
        if (st != ePartyOperationStatus.Success)
        {
            if (p != null)
                Accounts.Push(p.Leader, new RecipientResponseInviteToParty
                {
                    PartyID = p.Id, AccountSUID = s.AccountSUID, PartyMember = MemberCard(s.AccountSUID, false), DidJoin = ePartyJoinResponses.ServerRefused,
                });
            Log.Info($"Party {r.PartyID}: {s.Account?.Name} could not join: {st}");
            replies.Add(Reply.To(r, new ResponseServerAckInviteToParty { PartyID = r.PartyID, Status = st }));
            p?.CloseIfAlone();
            return replies;
        }
        p.Members.Add(s.AccountSUID);
        s.Party = p;
        Log.Info($"Party {p.Id}: {s.Account?.Name} joined ({p.Members.Count} players)");
        Accounts.Push(p.Leader, new RecipientResponseInviteToParty
        {
            PartyID = p.Id, AccountSUID = s.AccountSUID, PartyMember = p.Card(s.AccountSUID), DidJoin = ePartyJoinResponses.Joined,
        });
        replies.Add(Reply.To(r, new ResponseServerAckInviteToParty { PartyID = p.Id, Status = ePartyOperationStatus.Success }));
        // Everyone learns about everyone.
        foreach (ulong m in p.Members.ToList())
        {
            if (m == s.AccountSUID) continue;
            Accounts.Push(m, new PlayerJoinedParty { PartyID = p.Id, PartyMember = p.Card(s.AccountSUID) });
            replies.Add(Reply.Push(s, new PlayerJoinedParty { PartyID = p.Id, PartyMember = p.Card(m) }));
        }
        replies.Add(Reply.Push(s, Status(p, p.Id)));
        Chat.PartyGroupChanged(p);
        return replies;
    }

    // ---------------------------------------------------------------- leaving

    static List<BotNetMessage> LeaveRequest(Session s, ServerLeaveParty r)
    {
        Party p = s.Party;
        var replies = new List<BotNetMessage>();
        if (p == null || (r.PartyID != 0 && r.PartyID != p.Id))
        {
            replies.Add(Reply.To(r, new ServerAckLeaveParty { PartyID = r.PartyID, Status = ePartyOperationStatus.PartyNotFound }));
            return replies;
        }
        ulong id = p.Id;
        p.Remove(s, kicked: false);
        replies.Add(Reply.To(r, new ServerAckLeaveParty { PartyID = id, Status = ePartyOperationStatus.Success }));
        return replies;
    }

    static List<BotNetMessage> Kick(Session s, RequestKickPlayerFromParty r)
    {
        Party p = s.Party;
        Session target = Accounts.SessionOf(r.AccountSUID);
        ePartyOperationStatus st =
            p == null ? ePartyOperationStatus.PartyNotFound
            : p.Leader != s.AccountSUID ? ePartyOperationStatus.LeaderIneligible
            : !p.Members.Contains(r.AccountSUID) || r.AccountSUID == s.AccountSUID ? ePartyOperationStatus.PlayerNotFound
            : ePartyOperationStatus.Success;
        if (st == ePartyOperationStatus.Success)
        {
            Accounts.Push(r.AccountSUID, new PushPlayerKickedFromParty { PartyID = p.Id, AccountSUID = r.AccountSUID });
            if (target != null) p.Remove(target, kicked: true);
            else p.RemoveSuid(r.AccountSUID, kicked: true);
        }
        return new List<BotNetMessage> { Reply.To(r, new ResponseKickPlayerFromParty { PartyID = r.PartyID, AccountSUID = r.AccountSUID, Status = st }) };
    }

    // A player went offline.
    // A Dashboard that dropped during a match kept its place in the party: the new one takes it.
    public static void Reattach(Session s)
    {
        lock (Gate)
        {
            if (s.Party != null) return;
            Party p = All.Values.FirstOrDefault(x => x.Members.Contains(s.AccountSUID));
            if (p == null) return;
            s.Party = p;
            Log.Info($"Party {p.Id}: {s.Account?.Name ?? "a player"} is back");
        }
    }

    public static void Disconnected(Session s)
    {
        lock (Gate) s.Party?.Remove(s, kicked: false);
    }

    void Remove(Session s, bool kicked)
    {
        s.Party = null;
        Chat.LeftPartyGroup(s, this);
        RemoveSuid(s.AccountSUID, kicked);
    }

    void RemoveSuid(ulong suid, bool kicked)
    {
        if (!Members.Remove(suid)) return;
        Log.Info($"Party {Id}: {Accounts.BySuid(suid)?.Name ?? suid.ToString()} {(kicked ? "was kicked" : "left")}");
        var gone = MemberCard(suid, false);
        ToOthers(suid, () => new PlayerLeftParty { PartyID = Id, PartyMember = gone });
        if (suid == Leader && Members.Count > 0)
        {
            Leader = Members[0];
            Log.Info($"Party {Id}: {Accounts.BySuid(Leader)?.Name} leads now");
            foreach (ulong m in Members.ToList()) Accounts.Push(m, new PushPartyMemberUpdate { PartyID = Id, PartyMember = Card(Leader) });
        }
        CloseIfAlone();
    }

    // A party with one player and no invites out ends.
    void CloseIfAlone()
    {
        if (Members.Count > 1 || Invited.Count > 0) return;
        All.TryRemove(Id, out _);
        foreach (ulong m in Members.ToList())
        {
            Session ms = Accounts.SessionOf(m);
            if (ms != null) { ms.Party = null; Chat.LeftPartyGroup(ms, this); }
            Accounts.Push(m, new PartyClosed { PartyID = Id });
        }
        Members.Clear();
        Log.Info($"Party {Id}: closed");
    }

    // ---------------------------------------------------------------- following the leader

    static List<BotNetMessage> ViewSync(Session s, RequestPartyLeaderViewSync r)
    {
        Party p = s.Party;
        if (p != null && p.Leader == s.AccountSUID)
            p.ToOthers(s.AccountSUID, () => new PushPartyLeaderViewSync
            {
                MapGUID = r.MapGUID, GameType = r.GameType, SyncType = r.SyncType, LeaderSceneID = r.LeaderSceneID,
                MemberMapStats = new List<PartyMemberMapStat>(),
                KeystoneDetail = r.KeystoneID != 0 ? (Accounts.With(s.Account, () => Chaos.Find(r.KeystoneID)) is Chaos.Key key ? Chaos.Packet(key) : new KeystoneDetailPacket()) : new KeystoneDetailPacket(),
            });
        return new List<BotNetMessage>();
    }

    static List<BotNetMessage> CreateLobby(Session s, RequestDirectLobbyCreateParty r)
    {
        var replies = Lobby.Create(s, new RequestDirectLobbyCreate
        {
            PlayerName = s.Account?.Name ?? "", LobbyName = r.LobbyName, IsPrivate = true, GameType = r.GameType, MapGUID = r.MapGUID,
            RequestID = r.RequestID, SessionToken = r.SessionToken, SecurityToken = r.SecurityToken,
        }).ToList();
        return WithParty(s, replies);
    }

    // A lobby made the normal way by a party leader takes the party along.
    // (A moment later, so the leader's Dashboard has its own lobby first.)
    public static List<BotNetMessage> WithParty(Session s, List<BotNetMessage> replies)
    {
        if (s.Party != null)
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await System.Threading.Tasks.Task.Delay(700);
                try { BringParty(s); } catch (Exception e) { Log.Warn($"Party: bringing the party: {e.Message}"); }
            });
        return replies;
    }

    // The leader made a lobby: the rest of the party is put in it.
    public static void BringParty(Session leader)
    {
        Party p;
        lock (Gate) p = leader.Party;
        if (p == null || p.Leader != leader.AccountSUID || leader.Lobby == null) return;
        foreach (ulong m in p.Members.Where(m => m != leader.AccountSUID).ToList())
        {
            Session ms = Accounts.SessionOf(m);
            if (ms == null || ms.Lobby == leader.Lobby) continue;
            if (ms.Lobby != null && ms.Lobby.InGame) continue;
            Lobby.JoinParty(ms, leader.Lobby);
        }
    }
}
