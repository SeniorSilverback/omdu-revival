// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Several players on one server (friends connect over Tailscale). Each Dashboard logs in with its
// Steam ID. A Steam ID the server doesn't know gets the Dashboard's original "create nickname"
// popup, and the chosen name becomes a new account with its own save and loadouts in
// players\<account>\. The very first Steam ID to log in takes over the existing single-player save
// (player.json and decks.json next to the server), so nobody loses progress.
//
// Accounts are listed in accounts.json. Every request is handled with its account active
// (PlayerState.Current, Decks, the name shown to others all follow it).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetworkProtocols;

namespace OMDU.Server;

public static class Accounts
{
    public sealed class Account
    {
        public ulong Suid { get; set; }
        public ulong SteamId { get; set; }
        public string Name { get; set; } = "";
        public string Folder { get; set; } = "";       // "" = the server folder (the original save)
        public DateTime Created { get; set; }
        public DateTime LastLogin { get; set; }
        public bool Banned { get; set; }
        public string BanReason { get; set; } = "";
    }

    private sealed class Store
    {
        public ulong NextSuid { get; set; } = 2;
        public List<Account> Accounts { get; set; } = new();
        public List<ulong[]> Friends { get; set; } = new();          // pairs of account SUIDs
        public List<ulong[]> FriendRequests { get; set; } = new();   // [from, to]
        public List<string> BannedIps { get; set; } = new();
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static string _path = "";
    private static Store _store = new();
    private static readonly System.Threading.AsyncLocal<Account> Active = new();

    public static Account Current => Active.Value;
    // The name others see: the active account's, or the configured name in single-player use.
    public static string CurrentName => Active.Value?.Name ?? ServerConfig.Current.PlayerName;
    public static ulong CurrentSuid => Active.Value?.Suid ?? 1;

    public static void Load(string path)
    {
        _path = path;
        if (File.Exists(path))
        {
            try { _store = JsonSerializer.Deserialize<Store>(File.ReadAllText(path)) ?? new(); }
            catch (Exception e) { Log.Error($"Could not read {path}: {e.Message}. No accounts known."); _store = new(); }
        }
        Log.Info(_store.Accounts.Count == 0 ? "Accounts: none yet (the first login takes over the existing save)"
                                            : $"Accounts: {string.Join(", ", _store.Accounts.Select(a => a.Name))}");
    }

    private static void Save()
    {
        SaveFile.Write(_path, JsonSerializer.Serialize(_store, Json));
    }

    public static List<Account> All() { lock (Gate) return _store.Accounts.ToList(); }
    public static Account BySuid(ulong suid) { lock (Gate) return _store.Accounts.FirstOrDefault(a => a.Suid == suid); }
    // A player renames their own account (chat /name). Same rules as a new account's name.
    // Returns null when done, else why not.
    public static string Rename(Account a, string name)
    {
        name = (name ?? "").Trim();
        if (a == null) return "No account.";
        if (name.Length < 3) return "Names need at least 3 characters.";
        if (name.Length > 16) return "Names can be at most 16 characters.";
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9 _\-]+$")) return "Names can only use letters, digits, spaces, _ and -.";
        lock (Gate)
        {
            if (_store.Accounts.Any(x => x != a && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) return $"Someone on this server is already called {name}.";
            Log.Info($"Account {a.Suid} renamed: {a.Name} -> {name}");
            a.Name = name;
            Save();
        }
        return null;
    }

    public static Account ByName(string name) { lock (Gate) return _store.Accounts.FirstOrDefault(a => string.Equals(a.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)); }

    private static string Dir(Account a) => a.Folder == "" ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, a.Folder);

    // Makes this account the one requests work on: its save, decks and name.
    public static void Use(Account a)
    {
        if (a == null) return;
        Active.Value = a;
        string dir = Dir(a);
        Directory.CreateDirectory(dir);
        bool fresh = PlayerState.Activate(Path.Combine(dir, "player.json"));
        Decks.Activate(Path.Combine(dir, "decks.json"));
        if (fresh) FirstLoad(a);
        ProfileVanity.KeepEquipped();   // cheap; a no-op once the equipped items are owned
    }

    public static void Enter(Session s)
    {
        if (s.Account != null) Use(s.Account);
    }

    // Runs f with another account active (to read its level, avatar ...), then switches back.
    public static T With<T>(Account a, Func<T> f)
    {
        Account prev = Active.Value;
        Use(a);
        try { return f(); }
        finally
        {
            if (prev != null) Use(prev);
            else { Active.Value = null; PlayerState.Deactivate(); Decks.Deactivate(); }
        }
    }

    // ---------------------------------------------------------------- bans

    // An account by number or name.
    public static Account Find(string who) =>
        ulong.TryParse(who, out ulong n) && BySuid(n) is Account a ? a : ByName(who);

    public static void SetBanned(Account a, bool banned, string reason = "")
    {
        lock (Gate) { a.Banned = banned; a.BanReason = banned ? reason ?? "" : ""; Save(); }
        if (banned) Kick(a, "banned");
    }

    public static bool IsIpBanned(System.Net.IPAddress ip)
    {
        string k = Net.V4(ip)?.ToString();
        lock (Gate) return k != null && _store.BannedIps.Contains(k);
    }

    public static bool SetIpBanned(string ip, bool banned)
    {
        if (!System.Net.IPAddress.TryParse(ip, out var addr)) return false;
        string k = Net.V4(addr).ToString();
        lock (Gate)
        {
            _store.BannedIps.Remove(k);
            if (banned) _store.BannedIps.Add(k);
            Save();
        }
        if (banned)
            foreach (Session s in OnlineSessions.Where(x => Net.V4(x.Connection.RemoteAddress)?.ToString() == k).ToList())
                s.Connection.Close($"IP {k} banned");
        return true;
    }

    public static (List<Account> Accounts, List<string> Ips) Bans()
    {
        lock (Gate) return (_store.Accounts.Where(a => a.Banned).ToList(), _store.BannedIps.ToList());
    }

    // Disconnects the account's Dashboard, if it's online. Returns whether it was.
    public static bool Kick(Account a, string why)
    {
        Session s = SessionOf(a.Suid);
        if (s == null) return false;
        s.Connection.Close(why);
        return true;
    }

    // ---------------------------------------------------------------- who is online

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, Session> Online = new();

    public static Session SessionOf(ulong suid) => Online.TryGetValue(suid, out Session s) ? s : null;
    public static bool IsOnline(ulong suid) => Online.ContainsKey(suid);
    public static IEnumerable<Session> OnlineSessions => Online.Values.ToList();

    // Sends a message to another player's Dashboard, if they are online.
    public static void Push(ulong suid, BotNetMessage m)
    {
        Session s = SessionOf(suid);
        if (s == null) return;
        _ = s.Connection.Send(Reply.Push(s, m));
    }

    public static void Disconnected(Session s)
    {
        bool inGame = Lobby.KeepInGame(s);
        if (!inGame) Lobby.RemoveMember(s, "disconnected");
        if (!inGame) Party.Disconnected(s);   // (in a match: kept in the party too, for the next lobby)
        Chat.Forget(s);
        if (s.Account == null) return;
        if (Online.TryGetValue(s.Account.Suid, out Session cur) && cur == s) Online.TryRemove(s.Account.Suid, out _);
        Social.PresenceChanged(s.Account, ePlayerPresence.PlayerPresence_Offline);
        Log.Info($"{s.Account.Name} went offline");
    }

    // ---------------------------------------------------------------- friends (stored with the accounts)

    public static List<ulong> FriendsOf(ulong suid) { lock (Gate) return _store.Friends.Where(p => p.Contains(suid)).Select(p => p[0] == suid ? p[1] : p[0]).ToList(); }
    public static bool AreFriends(ulong a, ulong b) { lock (Gate) return _store.Friends.Any(p => p.Contains(a) && p.Contains(b)); }
    public static List<ulong> RequestsTo(ulong suid) { lock (Gate) return _store.FriendRequests.Where(r => r[1] == suid).Select(r => r[0]).ToList(); }
    public static bool HasRequest(ulong from, ulong to) { lock (Gate) return _store.FriendRequests.Any(r => r[0] == from && r[1] == to); }
    public static void AddRequest(ulong from, ulong to) { lock (Gate) { _store.FriendRequests.Add(new[] { from, to }); Save(); } }
    public static bool RemoveRequest(ulong from, ulong to) { lock (Gate) { int n = _store.FriendRequests.RemoveAll(r => r[0] == from && r[1] == to); Save(); return n > 0; } }
    public static void AddFriends(ulong a, ulong b)
    {
        lock (Gate)
        {
            _store.FriendRequests.RemoveAll(r => (r[0] == a && r[1] == b) || (r[0] == b && r[1] == a));
            if (!_store.Friends.Any(p => p.Contains(a) && p.Contains(b))) _store.Friends.Add(new[] { a, b });
            Save();
        }
    }
    public static bool RemoveFriends(ulong a, ulong b) { lock (Gate) { int n = _store.Friends.RemoveAll(p => p.Contains(a) && p.Contains(b)); Save(); return n > 0; } }

    // What the server does at start-up for the original save, for any other account the first time
    // its save is loaded: hero unlocks, consumables, the starter set.
    public static void FirstLoad(Account a)
    {
        bool starter = PlayerState.Current.StarterPending;
        Progression.InitHeroes();
        Consumables.Init(freshAccount: starter);
        if (starter)
        {
            Progression.GrantStarterSet();
            PlayerState.Mutate(p => p.StarterPending = false);
        }
        Log.Info($"Account {a.Name} ready (level {PlayerState.Current.Level}, {PlayerState.Current.Skulls} skulls)");
    }

    // ---------------------------------------------------------------- login

    public static IEnumerable<BotNetMessage> Login(Session s, SteamLoginRequest r)
    {
        if (SteamTicket.Refuse(s, r.SteamID, r.AuthToken) is string why)
        {
            Log.Warn($"Login refused for Steam ID {r.SteamID} from {s.Connection.RemoteAddress}: {why}");
            yield return Reply.To(r, NewLoginResponse(r, eAuthLoginUserStatus.AuthLoginUserStatus_SteamAuthenticationFailed, null));
            yield break;
        }
        Account a;
        lock (Gate)
        {
            a = _store.Accounts.FirstOrDefault(x => x.SteamId == r.SteamID);
            if (a == null && _store.Accounts.Count == 0)
            {
                // The first player takes over the existing single-player save and name.
                a = new Account { Suid = 1, SteamId = r.SteamID, Name = ServerConfig.Current.PlayerName, Folder = "", Created = DateTime.UtcNow };
                _store.Accounts.Add(a);
                _store.NextSuid = Math.Max(_store.NextSuid, 2);
                Log.Info($"Account {a.Name} created for Steam ID {r.SteamID} (the existing save)");
            }
            if (a != null) { a.LastLogin = DateTime.UtcNow; Save(); }
        }
        if (a != null && a.Banned)
        {
            Log.Warn($"Login refused: {a.Name} is banned{(a.BanReason != "" ? $" ({a.BanReason})" : "")}");
            yield return Reply.To(r, NewLoginResponse(r, eAuthLoginUserStatus.AuthLoginUserStatus_Banned, null));
            yield break;
        }
        if (a == null)
        {
            Log.Info($"Unknown Steam ID {r.SteamID}: asking the Dashboard for a nickname");
            yield return Reply.To(r, NewLoginResponse(r, eAuthLoginUserStatus.AuthLoginUserStatus_NeedUsername, null));
            yield break;
        }
        s.Account = a;
        s.AccountSUID = a.Suid;
        s.Name = a.Name;
        s.SteamId = r.SteamID;
        Use(a);
        Online[a.Suid] = s;
        Log.Info($"{a.Name} logged in (account {a.Suid})");
        Lobby.Reattach(s);
        Party.Reattach(s);
        Social.PresenceChanged(a, ePlayerPresence.PlayerPresence_Online);
        yield return Reply.To(r, NewLoginResponse(r, eAuthLoginUserStatus.AuthLoginUserStatus_Success, a));
    }

    private static SteamLoginResponse NewLoginResponse(SteamLoginRequest r, eAuthLoginUserStatus status, Account a) => new()
    {
        Status = status, AccountSUID = a?.Suid ?? 0, Username = a?.Name ?? "",
        GameInProgress = false, GameType = eGameType.None, PlayerCurrency = ePriceCurrencyType.USD,
        GuildID = 0, GuildName = "", GuildTag = "",   // filled in by Handlers.FixUp for the active account
    };

    // The nickname popup: validate the name and create the account. The Dashboard logs in again
    // straight after a success.
    public static IEnumerable<BotNetMessage> CreateWithNickname(Session s, RequestValidateAccountForSteam r)
    {
        if (SteamTicket.Refuse(s, r.SteamID, r.AuthToken) is string why)
        {
            Log.Warn($"New account refused for Steam ID {r.SteamID} from {s.Connection.RemoteAddress}: {why}");
            yield return Reply.To(r, new ResponseValidateAccountForSteam { Status = eAuthLoginUserStatus.AuthLoginUserStatus_SteamAuthenticationFailed });
            yield break;
        }
        string name = (r.Nickname ?? "").Trim();
        eAuthLoginUserStatus st;
        lock (Gate)
        {
            if (_store.Accounts.Any(x => x.SteamId == r.SteamID)) st = eAuthLoginUserStatus.AuthLoginUserStatus_Success;
            else if (name.Length < 3) st = eAuthLoginUserStatus.AuthLoginUserStatus_NicknameTooShort;
            else if (name.Length > 16) st = eAuthLoginUserStatus.AuthLoginUserStatus_NicknameTooLong;
            else if (!Regex.IsMatch(name, @"^[A-Za-z0-9 _\-]+$")) st = eAuthLoginUserStatus.AuthLoginUserStatus_InvalidNickname;
            else if (_store.Accounts.Any(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))) st = eAuthLoginUserStatus.AuthLoginUserStatus_NicknameExists;
            else
            {
                var a = new Account
                {
                    Suid = _store.NextSuid++, SteamId = r.SteamID, Name = name, Created = DateTime.UtcNow,
                };
                a.Folder = Path.Combine("players", a.Suid.ToString());
                _store.Accounts.Add(a);
                Save();
                Log.Info($"Account {name} created for Steam ID {r.SteamID} (account {a.Suid}, saved in {a.Folder})");
                st = eAuthLoginUserStatus.AuthLoginUserStatus_Success;
            }
        }
        if (st != eAuthLoginUserStatus.AuthLoginUserStatus_Success) Log.Info($"Nickname \"{name}\" refused: {st}");
        yield return Reply.To(r, new ResponseValidateAccountForSteam { Status = st });
    }
}
