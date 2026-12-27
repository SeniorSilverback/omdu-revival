// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Chat, the way the Dashboard expects it: the server tells each Dashboard which rooms it is in
// (JoinChatRoomPush / LeftChatRoomPush / ChatRoomClosed) and relays every line to everyone in the
// room, the sender included (BroadcastChatToRoom). Rooms:
//   Global  - everyone online on this server
//   Guild   - the online members of your guild
//   Party   - the players in your lobby, once there are two or more
//   Whisper - two players (opened from the friends list or the chat panel)
// The lobby screen has its own chat box (RequestSendLobbyChat -> DataLobbyChat).
// Nothing is stored: chat only reaches players who are online.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static class Chat
{
    public const ulong GlobalRoom = 1;
    private const ulong GuildBase = 1_000_000;
    private const ulong PartyBase = 2_000_000;
    private const ulong WhisperFlag = 1UL << 40;
    private const int MaxLength = 200;

    public static ulong GuildRoom(ulong guildId) => GuildBase + guildId;
    public static ulong PartyRoom(ulong lobbyId) => PartyBase + lobbyId;

    private static ulong WhisperRoom(ulong a, ulong b)
    {
        ulong lo = Math.Min(a, b), hi = Math.Max(a, b);
        return WhisperFlag | (lo << 20) | hi;
    }

    private static bool IsWhisper(ulong room, out ulong a, out ulong b)
    {
        a = (room >> 20) & 0xFFFFF; b = room & 0xFFFFF;
        return (room & WhisperFlag) != 0;
    }

    private static eChatRoomType TypeOf(ulong room) =>
        room == GlobalRoom ? eChatRoomType.Global
        : (room & WhisperFlag) != 0 ? eChatRoomType.Whisper
        : room >= PartyBase ? eChatRoomType.Party
        : room > GuildBase ? eChatRoomType.Guild
        : eChatRoomType.None;

    // The rooms each Dashboard has been told it is in.
    private static readonly ConcurrentDictionary<Session, HashSet<ulong>> Joined = new();

    private static HashSet<ulong> RoomsOf(Session s) => Joined.GetOrAdd(s, _ => new HashSet<ulong>());

    private static bool IsIn(Session s, ulong room) { var r = RoomsOf(s); lock (r) return r.Contains(room); }

    // Tells a Dashboard it is in a room (once).
    private static void Join(Session s, ulong room, string name, ulong whisperWith = 0)
    {
        if (s == null) return;
        var r = RoomsOf(s);
        lock (r) if (!r.Add(room)) return;
        _ = s.Connection.Send(Reply.Push(s, new JoinChatRoomPush
        {
            ChatID = room, ChatRoomType = TypeOf(room), RoomName = name ?? "", WhisperAccountSUID = whisperWith,
        }));
    }

    private static void Leave(Session s, ulong room, ulong who = 0)
    {
        if (s == null) return;
        var r = RoomsOf(s);
        lock (r) if (!r.Remove(room)) return;
        _ = s.Connection.Send(Reply.Push(s, new LeftChatRoomPush
        {
            ChatID = room, ChatRoomType = TypeOf(room), RoomName = "", AccountSUID = who != 0 ? who : s.AccountSUID,
        }));
    }

    private static void Close(Session s, ulong room)
    {
        if (s == null) return;
        var r = RoomsOf(s);
        lock (r) if (!r.Remove(room)) return;
        _ = s.Connection.Send(Reply.Push(s, new ChatRoomClosed { ChatID = room }));
    }

    public static void Forget(Session s) => Joined.TryRemove(s, out _);

    // ---------------------------------------------------------------- joining rooms

    // After login: the global room and the guild room.
    public static void LoggedIn(Session s)
    {
        if (s.Account == null) return;
        Join(s, GlobalRoom, "Global");
        // The release, in the Global chat for this player only, so anyone can see it at a glance.
        BroadcastChatToRoom hello = Line(GlobalRoom, $"OMDU Revival {BuildInfo.Version} (type /version any time).");
        hello.SenderName = "Server"; hello.GuildTag = ""; hello.GuildName = ""; hello.Level = 0;
        _ = s.Connection.Send(Reply.Push(s, hello));
        ulong g = Guilds.IdOf(s.Account.Suid);
        if (g != 0) Join(s, GuildRoom(g), Guilds.NameOf(s.Account.Suid));
    }

    public static void JoinedGuild(ulong account, ulong guildId, string name) => Join(Accounts.SessionOf(account), GuildRoom(guildId), name);

    public static void LeftGuild(ulong account, ulong guildId) => Leave(Accounts.SessionOf(account), GuildRoom(guildId), account);

    public static void GuildClosed(IEnumerable<ulong> members, ulong guildId)
    {
        foreach (ulong m in members) Close(Accounts.SessionOf(m), GuildRoom(guildId));
    }

    // A lobby with two or more players gets a party room.
    public static void PartyChanged(Lobby l)
    {
        List<Lobby.Member> members;
        lock (l.Members) members = l.Members.ToList();
        if (members.Count < 2) return;
        foreach (var m in members) Join(m.Session, PartyRoom(l.Id), "Party");
    }

    public static void LeftParty(Session s, ulong lobbyId) => Leave(s, PartyRoom(lobbyId));

    // A friends-list party (between matches) has its own party room.
    private const ulong PartyGroupBase = PartyBase + 900_000;
    public static ulong PartyGroupRoom(Party p) => PartyGroupBase + p.Id;

    public static void PartyGroupChanged(Party p)
    {
        if (p.Members.Count < 2) return;
        foreach (ulong m in p.Members.ToList()) Join(Accounts.SessionOf(m), PartyGroupRoom(p), "Party");
    }

    public static void LeftPartyGroup(Session s, Party p) => Close(s, PartyGroupRoom(p));

    public static void PartyClosed(IEnumerable<Session> members, ulong lobbyId)
    {
        foreach (Session s in members) Close(s, PartyRoom(lobbyId));
    }

    // ---------------------------------------------------------------- requests

    public static bool Handles(BotNetMessage m) =>
        m is RequestSendChat or RequestCreateWhisperChatRoom or RequestLeaveChatRoom or RequestSendLobbyChat
          or RequestPartyChatID or RequestCreateChatRoom;

    public static IEnumerable<BotNetMessage> Handle(Session s, BotNetMessage msg)
    {
        switch (msg)
        {
            case RequestSendChat r: Send(s, r.ChatID, r.ChatString); break;
            case RequestCreateWhisperChatRoom r: yield return Whisper(s, r); break;
            case RequestLeaveChatRoom r:
                if (IsWhisper(r.ChatID, out _, out _)) Leave(s, r.ChatID);
                break;
            case RequestSendLobbyChat r: LobbyChat(s, r); break;
            case RequestPartyChatID r:
                yield return Reply.To(r, new ResponsePartyChatID
                {
                    PartyID = r.PartyID,
                    ChatID = s.Lobby != null ? PartyRoom(s.Lobby.Id) : s.Party != null ? PartyGroupRoom(s.Party) : 0,
                    Status = s.Lobby != null || s.Party != null ? ePartyOperationStatus.Success : ePartyOperationStatus.Failure,
                });
                break;
            case RequestCreateChatRoom r:      // custom rooms are not offered
                yield return Reply.To(r, new ResponseCreateChatRoom { Status = eCreateChatRoomStatus.Failure, RoomType = eChatRoomType.Private });
                break;
        }
    }

    // The Dashboard drops any line holding something other than letters, digits, punctuation and
    // spaces, so the same characters are taken out here instead of the whole line vanishing.
    private static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var chars = text.Where(c => char.IsLetter(c) || char.IsNumber(c) || char.IsPunctuation(c) || char.IsSeparator(c)).ToArray();
        string t = new string(chars).Trim();
        return t.Length > MaxLength ? t.Substring(0, MaxLength) : t;
    }

    private static BroadcastChatToRoom Line(ulong room, string text)
    {
        ulong me = Accounts.CurrentSuid;
        return new BroadcastChatToRoom
        {
            ChatID = room, ChatString = text, SenderName = Accounts.CurrentName,
            GuildTag = Guilds.TagOf(me), GuildName = Guilds.NameOf(me), Level = PlayerState.Current.Level,
            IsRobotEmployee = false,
        };
    }

    private static void Send(Session s, ulong room, string raw)
    {
        string text = Clean(raw);
        if (text.Length == 0 || s.Account == null || !IsIn(s, room)) return;
        if (text.StartsWith('/')) { Command(s, text, msg => Line(room, msg)); return; }
        IEnumerable<Session> to;
        switch (TypeOf(room))
        {
            case eChatRoomType.Global:
                to = Accounts.OnlineSessions;
                break;
            case eChatRoomType.Guild:
                to = Guilds.MembersOf(Guilds.IdOf(s.Account.Suid)).Select(Accounts.SessionOf);
                break;
            case eChatRoomType.Party:
                if (s.Party != null && PartyGroupRoom(s.Party) == room)
                {
                    to = s.Party.Members.ToList().Select(Accounts.SessionOf).Where(x => x != null).ToList();
                    break;
                }
                if (s.Lobby == null || PartyRoom(s.Lobby.Id) != room) return;
                lock (s.Lobby.Members) to = s.Lobby.Members.Select(m => m.Session).ToList();
                break;
            case eChatRoomType.Whisper:
                IsWhisper(room, out ulong a, out ulong b);
                ulong other = a == s.Account.Suid ? b : a;
                Session os = Accounts.SessionOf(other);
                if (os != null) Join(os, room, s.Account.Name, s.Account.Suid);   // opens their tab on the first line
                to = new[] { s, os };
                break;
            default: return;
        }
        BroadcastChatToRoom line = Line(room, text);
        Log.Info($"[{TypeOf(room)}] {line.SenderName}: {text}");
        foreach (Session x in to.Where(x => x != null && IsIn(x, room)).Distinct().ToList())
            _ = x.Connection.Send(Reply.Push(x, line));
    }

    // A "/" command (ChatCommands): answered to the sender only, in the box it was typed in, and
    // nobody else sees it. Afterwards the Dashboard gets the account and inventory again.
    private static void Command(Session s, string text, Func<string, BotNetMessage> answer)
    {
        foreach (string msg in ChatCommands.Run(s, text))
        {
            BotNetMessage m = answer(msg);
            if (m is BroadcastChatToRoom b) { b.SenderName = "Server"; b.GuildTag = ""; b.GuildName = ""; b.Level = 0; }
            _ = s.Connection.Send(Reply.Push(s, m));
        }
        _ = s.Connection.Send(Reply.Push(s, new PushPlayerInventoryUpdate { Items = GameData.CurrentInventory() }));
        foreach (BotNetMessage m in Handlers.Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
            _ = s.Connection.Send(Reply.Push(s, m));
        _ = s.Connection.Send(Reply.Push(s, Sabotage.MmrPush()));
    }

    private static BotNetMessage Whisper(Session s, RequestCreateWhisperChatRoom r)
    {
        Accounts.Account other = Accounts.BySuid(r.AccountSUID);
        if (s.Account == null || other == null || other.Suid == s.Account.Suid)
            return Reply.To(r, new ResponseCreateChatRoom { Status = eCreateChatRoomStatus.Failure, RoomType = eChatRoomType.Whisper });
        if (!Accounts.IsOnline(other.Suid))
            return Reply.To(r, new ResponseCreateChatRoom { Status = eCreateChatRoomStatus.UserNotOnline, RoomType = eChatRoomType.Whisper });
        ulong room = WhisperRoom(s.Account.Suid, other.Suid);
        // The room has to be in the Dashboard's list before the response arrives.
        Join(s, room, other.Name, other.Suid);
        return Reply.To(r, new ResponseCreateChatRoom { ChatID = room, Status = eCreateChatRoomStatus.Success, RoomType = eChatRoomType.Whisper });
    }

    private static void LobbyChat(Session s, RequestSendLobbyChat r)
    {
        Lobby l = s.Lobby;
        string text = Clean(r.ChatLine);
        if (l == null || text.Length == 0) return;
        if (text.StartsWith('/'))
        {
            Command(s, text, msg => new DataLobbyChat
            {
                LobbyID = l.Id, PlayerName = "Server", GuildTag = "", GuildName = "", Level = 0,
                IsRobotEmployee = false, ChatLine = msg, TeamOnly = true,
            });
            return;
        }
        ulong me = Accounts.CurrentSuid;
        var line = new DataLobbyChat
        {
            LobbyID = l.Id, PlayerName = Accounts.CurrentName, GuildTag = Guilds.TagOf(me), GuildName = Guilds.NameOf(me),
            Level = PlayerState.Current.Level, IsRobotEmployee = false, ChatLine = text, TeamOnly = r.TeamOnly,
        };
        Log.Info($"[Lobby {l.Id}] {line.PlayerName}: {text}");
        List<Session> to;
        lock (l.Members) to = l.Members.Select(m => m.Session).ToList();
        foreach (Session x in to) _ = x.Connection.Send(Reply.Push(x, line));
    }
}
