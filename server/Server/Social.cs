// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Friends, as the Dashboard's friends panel expects them: send a request by name, the other
// player accepts or denies it, friends see each other's online state and can invite each other
// into a lobby (the party). Friendships and pending requests are kept in accounts.json.
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Social
{
    public static bool Handles(BotNetMessage m) => m is RequestGetFriends or RequestGetFriendRequests or RequestCreateFriendRequestByName
        or RequestCreateFriendRequestByAccountSUID or RequestAcceptFriendRequest or RequestDenyFriendRequest or RequestDeleteFriend;

    public static IEnumerable<BotNetMessage> Handle(Session s, BotNetMessage msg)
    {
        Accounts.Account me = s.Account;
        if (me == null) yield break;
        switch (msg)
        {
            case RequestGetFriends r:
                yield return Reply.To(r, new ResponseGetFriends
                {
                    Status = eGetFriendsStatus.GetFriends_Success,
                    Friends = Accounts.FriendsOf(me.Suid).Select(Accounts.BySuid).Where(a => a != null).Select(Item).ToList(),
                });
                break;

            case RequestGetFriendRequests r:
                yield return Reply.To(r, new ResponseGetFriendRequests
                {
                    Status = eGetFriendRequestsStatus.GetFriendRequests_Success,
                    FriendRequests = Accounts.RequestsTo(me.Suid).Select(Accounts.BySuid).Where(a => a != null)
                        .Select(a => new FriendRequestItem { AccountSUID = a.Suid, PlayerName = a.Name, GuildTag = Guilds.TagOf(a.Suid) }).ToList(),
                });
                break;

            case RequestCreateFriendRequestByName r:
            {
                var (st, name) = Request(me, Accounts.ByName(r.PlayerName));
                yield return Reply.To(r, new ResponseCreateFriendRequestByName { Status = st, PlayerName = name ?? r.PlayerName ?? "" });
                break;
            }
            case RequestCreateFriendRequestByAccountSUID r:
            {
                var target = Accounts.BySuid(r.AccountSUID);
                var (st, _) = Request(me, target);
                yield return Reply.To(r, new ResponseCreateFriendRequestByAccountSUID { Status = st, AccountSUID = r.AccountSUID });
                break;
            }

            case RequestAcceptFriendRequest r:
            {
                var other = Accounts.BySuid(r.AccountSUID);
                var st = other == null || !Accounts.HasRequest(other.Suid, me.Suid) ? eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Failure
                       : Accounts.AreFriends(me.Suid, other.Suid) ? eAcceptFriendRequestStatus.AcceptFriendRequestStatus_FailureAlreadyFriends
                       : eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success;
                if (st == eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success)
                {
                    Accounts.AddFriends(me.Suid, other.Suid);
                    Log.Info($"{me.Name} and {other.Name} are now friends");
                    Accounts.Push(other.Suid, new FriendRequestAccepted { RecipientAccountSUID = me.Suid, RecipientName = me.Name });
                    Accounts.Push(other.Suid, new PushFriendUpdate { UpdatedFriendItem = Item(me) });
                }
                yield return Reply.To(r, new ResponseAcceptFriendRequest { AccountSUID = r.AccountSUID, Status = st });
                if (st == eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success)
                    yield return Reply.Push(s, new PushFriendUpdate { UpdatedFriendItem = Item(other) });
                break;
            }

            case RequestDenyFriendRequest r:
            {
                bool ok = Accounts.RemoveRequest(r.AccountSUID, me.Suid);
                yield return Reply.To(r, new ResponseDenyFriendRequest
                {
                    AccountSUID = r.AccountSUID,
                    Status = ok ? eDenyFriendRequestStatus.DenyFriendRequestStatus_Success : eDenyFriendRequestStatus.DenyFriendRequestStatus_Failure,
                });
                break;
            }

            case RequestDeleteFriend r:
            {
                var other = Accounts.BySuid(r.AccountSUID);
                bool ok = other != null && Accounts.RemoveFriends(me.Suid, other.Suid);
                if (ok)
                {
                    Log.Info($"{me.Name} removed {other.Name} as a friend");
                    Accounts.Push(other.Suid, new FriendRemoved { FriendAccountSUID = me.Suid, FriendName = me.Name });
                }
                yield return Reply.To(r, new ResponseDeleteFriend
                {
                    AccountSUID = r.AccountSUID,
                    Status = other == null ? eDeleteFriendStatus.DeleteFriendStatus_AccountUnknown
                           : ok ? eDeleteFriendStatus.DeleteFriendStatus_Success : eDeleteFriendStatus.DeleteFriendStatus_Failure,
                });
                break;
            }
        }
    }

    private static (eCreateFriendRequestStatus, string) Request(Accounts.Account me, Accounts.Account target)
    {
        if (target == null || target.Suid == me.Suid) return (eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown, null);
        if (Accounts.AreFriends(me.Suid, target.Suid)) return (eCreateFriendRequestStatus.CreateFriendRequestStatus_AlreadyFriends, target.Name);
        if (Accounts.HasRequest(me.Suid, target.Suid)) return (eCreateFriendRequestStatus.CreateFriendRequestStatus_RequestAlreadyExists, target.Name);
        if (Accounts.HasRequest(target.Suid, me.Suid))
        {
            // They already asked us: that's a yes.
            Accounts.AddFriends(me.Suid, target.Suid);
            Accounts.Push(target.Suid, new FriendRequestAccepted { RecipientAccountSUID = me.Suid, RecipientName = me.Name });
            Accounts.Push(target.Suid, new PushFriendUpdate { UpdatedFriendItem = Item(me) });
            Log.Info($"{me.Name} and {target.Name} are now friends");
            return (eCreateFriendRequestStatus.CreateFriendRequestStatus_FriendAlreadyRequested, target.Name);
        }
        Accounts.AddRequest(me.Suid, target.Suid);
        Accounts.Push(target.Suid, new FriendRequestReceived { OriginatorAccountSUID = me.Suid, OriginatorName = me.Name, GuildTag = Guilds.TagOf(me.Suid) });
        Log.Info($"Friend request: {me.Name} -> {target.Name}");
        return (eCreateFriendRequestStatus.CreateFriendRequestStatus_Success, target.Name);
    }

    public static FriendItem Item(Accounts.Account a)
    {
        var (level, avatar, badge, background, title) = Accounts.With(a, () =>
        {
            PlayerState p = PlayerState.Current;
            return (p.Level, p.Avatar, p.Badge, p.Background, p.Title);
        });
        return new FriendItem
        {
            AccountSUID = a.Suid, PlayerName = a.Name, GuildTag = Guilds.TagOf(a.Suid), GuildName = Guilds.NameOf(a.Suid),
            Level = level, Avatar = avatar, Badge = badge, Background = background, Title = title, IsRobotEmployee = false,
            Presence = Presence(a.Suid),
        };
    }

    public static ePlayerPresence Presence(ulong suid)
    {
        Session s = Accounts.SessionOf(suid);
        if (s == null) return ePlayerPresence.PlayerPresence_Offline;
        if (s.Lobby != null) return s.Lobby.InGame ? ePlayerPresence.PlayerPresence_InGame : ePlayerPresence.PlayerPresence_InLobby;
        return ePlayerPresence.PlayerPresence_Online;
    }

    // Tells a player's online friends that they came online, went offline, joined a lobby ...
    public static void PresenceChanged(Accounts.Account a, ePlayerPresence presence)
    {
        foreach (ulong f in Accounts.FriendsOf(a.Suid))
            Accounts.Push(f, new FriendPresenceChanged { AccountSUID = a.Suid, PlayerName = a.Name, Presence = presence });
        Guilds.PresenceChanged(a, presence);
    }
}
