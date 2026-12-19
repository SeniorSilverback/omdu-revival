// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Guilds, as in the original (wiki, Game Mechanics): any player can found one for 1000 skulls and
// invite friends. A guild has a name, a tag shown next to member names, a message of the day, a
// description, a roster with ranks (member, officer, leader) and a transaction log. Guilds gave no
// gameplay bonus.
//
// Guilds are kept in guilds.json next to the server, apart from player.json, so that when more
// players can connect they share the same guilds. For now the only account is the local player
// (AccountSUID 1); invites and applications answer "player not found" until multiplayer exists.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetworkProtocols;

namespace OMDU.Server;

public static partial class Guilds
{
    public static ulong MyAccount => Accounts.CurrentSuid;   // the account of the request being handled

    public sealed class Member
    {
        public ulong AccountSUID { get; set; }
        public string Name { get; set; } = "";
        public eGuildMemberRank Rank { get; set; }
        public DateTime Joined { get; set; }
    }

    public sealed class LogEntry
    {
        public DateTime When { get; set; }
        public eGuildTransactionLogEvent Event { get; set; }
        public ulong Actor { get; set; }
        public string ActorName { get; set; } = "";
        public ulong Target { get; set; }
        public string TargetName { get; set; } = "";
        public string Text { get; set; } = "";   // the new MOTD or description
    }

    public sealed class Guild
    {
        public ulong Id { get; set; }
        public string Name { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Motd { get; set; } = "";
        public string Description { get; set; } = "";
        public bool AcceptingApplications { get; set; } = true;
        public DateTime FoundedOn { get; set; }
        public List<Member> Members { get; set; } = new();
        public List<LogEntry> Log { get; set; } = new();
    }

    public sealed class Store
    {
        public ulong NextId { get; set; } = 1;
        public List<Guild> Guilds { get; set; } = new();
        public ulong NextRequestId { get; set; } = 1;
        public List<Invite> Invites { get; set; } = new();
        public List<Application> Applications { get; set; } = new();
    }

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static string _path = "";
    private static Store _store = new();

    public static void Load(string path)
    {
        _path = path;
        if (File.Exists(path))
        {
            try { _store = JsonSerializer.Deserialize<Store>(File.ReadAllText(path)) ?? new(); }
            catch (Exception e) { Log.Error($"Could not read {path}: {e.Message}. Starting with no guilds."); _store = new(); }
        }
        Log.Info($"Guilds loaded from {path} ({_store.Guilds.Count} guild{(_store.Guilds.Count == 1 ? "" : "s")}" +
                 (Mine() is Guild g ? $", you are in [{g.Tag}] {g.Name}" : "") + ")");
    }

    private static void Save()
    {
        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_store, Json));
        File.Move(tmp, _path, overwrite: true);
    }

    // ---------------------------------------------------------------- lookups

    public static Guild Mine() { lock (Gate) return Of(MyAccount); }
    private static Guild Of(ulong account) => _store.Guilds.FirstOrDefault(g => g.Members.Any(m => m.AccountSUID == account));
    private static Guild ById(ulong id) => _store.Guilds.FirstOrDefault(g => g.Id == id);
    private static Guild ByTag(string tag) => _store.Guilds.FirstOrDefault(g => string.Equals(g.Tag, tag?.Trim(), StringComparison.OrdinalIgnoreCase));
    private static Guild ByName(string name) => _store.Guilds.FirstOrDefault(g => string.Equals(g.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
    public static string TagOf(ulong account) { lock (Gate) return Of(account)?.Tag ?? ""; }
    public static ulong IdOf(ulong account) { lock (Gate) return Of(account)?.Id ?? 0; }
    public static List<(ulong Id, string Name, string Tag)> AllGuilds() { lock (Gate) return _store.Guilds.Select(g => (g.Id, g.Name, g.Tag)).ToList(); }
    public static List<ulong> MembersOf(ulong guildId) { lock (Gate) return ById(guildId)?.Members.Select(m => m.AccountSUID).ToList() ?? new List<ulong>(); }
    public static string NameOf(ulong account) { lock (Gate) return Of(account)?.Name ?? ""; }
    public static string MyTag => Mine()?.Tag ?? "";
    public static string MyName => Mine()?.Name ?? "";
    public static ulong MyId => Mine()?.Id ?? 0;
    private static string PlayerName => Accounts.CurrentName;

    // ---------------------------------------------------------------- rules

    // The Dashboard checks names and tags with these before it asks the server (a pattern that
    // does NOT match gives its failure status). The server checks them again on creation.
    private static readonly (eGuildCreationField Field, string Pattern, eGuildOperationStatus Fail)[] Rules =
    {
        (eGuildCreationField.Name, @"^.{3,}$", eGuildOperationStatus.GuildName_TooShort),
        (eGuildCreationField.Name, @"^.{0,30}$", eGuildOperationStatus.GuildName_TooLong),      // patch 1.8: 30 characters
        (eGuildCreationField.Name, @"^[A-Za-z0-9 ]+$", eGuildOperationStatus.GuildName_NotAlphaNumeric),
        (eGuildCreationField.Tag, @"^.{2,}$", eGuildOperationStatus.GuildTag_TooShort),
        (eGuildCreationField.Tag, @"^.{0,5}$", eGuildOperationStatus.GuildTag_TooLong),
        (eGuildCreationField.Tag, @"^[A-Za-z0-9]+$", eGuildOperationStatus.GuildTag_NotAlphaNumeric),
    };

    public static ResponseGuildCreationRequirements Requirements()
    {
        var g = ServerConfig.Current.Guilds;
        return new ResponseGuildCreationRequirements
        {
            CreationRequirements = new GuildCreationRequirements
            {
                CostSkullsToCreateGuild = g.CostSkulls, MinLevelToCreateGuild = g.MinLevel, MaximumRosterSize = g.MaxMembers,
            },
            GuildCreationRegexes = Rules.GroupBy(r => r.Field).Select(grp => new GuildCreationRegex
            {
                Field = grp.Key,
                Patterns = grp.Select(r => new GuildRegexPattern { Pattern = r.Pattern, FailureStatus = r.Fail, LocalizationKey = "" }).ToList(),
            }).ToList(),
        };
    }

    private static eGuildOperationStatus Check(eGuildCreationField field, string value)
    {
        value = (value ?? "").Trim();
        foreach (var r in Rules.Where(r => r.Field == field))
            if (!Regex.IsMatch(value, r.Pattern)) return r.Fail;
        lock (Gate)
        {
            if (field == eGuildCreationField.Name && ByName(value) != null) return eGuildOperationStatus.GuildName_Taken;
            if (field == eGuildCreationField.Tag && ByTag(value) != null) return eGuildOperationStatus.GuildTag_Taken;
        }
        return eGuildOperationStatus.Success;
    }

    // ---------------------------------------------------------------- network shapes

    private static GuildDetail Detail(Guild g) => new()
    {
        ID = g.Id, Name = g.Name, Tag = g.Tag, ActivePoints = 0, LifetimePoints = 0,
        AcceptingApplications = g.AcceptingApplications, GuildMMR = Sabotage.GuildEntries(g.Id),
        MOTD = g.Motd, Description = g.Description, FoundedOn = g.FoundedOn,
        TransactionLog = g.Log.Select(e => Entry(g, e)).ToList(),
    };

    // The log is polymorphic on the wire: each event has its own subclass, and a plain base entry
    // is not sent at all (it arrives as nothing).
    private static GuildLogEntryForNetwork NewEntry(eGuildTransactionLogEvent ev) => ev switch
    {
        eGuildTransactionLogEvent.CreateGuild => new CreateGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.DisbandGuild => new DisbandGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.AcceptApplication => new OfficerAcceptApplicationLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberLeft => new MemberLeaveGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberPromoted => new PromoteMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberDemoted => new DemoteMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.LeaderAssigned => new AssignLeaderLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberKicked => new OfficerKickMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.AcceptInvite => new PlayerAcceptInviteLogEntryForNetwork(),
        eGuildTransactionLogEvent.SeasonalReward => new GuildSeasonalRewardLogEntryForNetwork(),
        eGuildTransactionLogEvent.AbsenteeLeaderReplaced => new AbsenteeLeaderReplacedLogEntryForNetwork(),
        eGuildTransactionLogEvent.ChangeMOTD => new ChangeMOTDLogEntryForNetwork(),
        eGuildTransactionLogEvent.ChangeDescription => new ChangeDescriptionLogEntryForNetwork(),
        _ => new CreateGuildLogEntryForNetwork(),
    };

    private static GuildLogEntryForNetwork Entry(Guild g, LogEntry e)
    {
        GuildLogEntryForNetwork n = NewEntry(e.Event);
        n.GuildID = g.Id; n.CreatedOn = e.When; n.EventType = e.Event;
        n.ActorAccountSUID = e.Actor; n.ActorPlayerName = e.ActorName ?? "";
        n.TargetAccountSUID = e.Target; n.TargetPlayerName = e.TargetName ?? "";
        if (n is ChangeMOTDLogEntryForNetwork motd) motd.MOTD = e.Text ?? "";
        if (n is ChangeDescriptionLogEntryForNetwork desc) desc.Description = e.Text ?? "";
        return n;
    }


    private static GuildMemberEntry MemberEntry(Guild g, Member m)
    {
        Accounts.Account a = Accounts.BySuid(m.AccountSUID);
        var (level, avatar, badge, background, title) = a == null ? (1u, 0UL, 0UL, 0UL, 0UL)
            : Accounts.With(a, () => { PlayerState p = PlayerState.Current; return (p.Level, p.Avatar, p.Badge, p.Background, p.Title); });
        bool online = Accounts.IsOnline(m.AccountSUID);
        return new GuildMemberEntry
        {
            AccountSUID = m.AccountSUID, GuildID = g.Id, Name = a?.Name ?? m.Name,
            GuildTag = g.Tag, GuildName = g.Name,
            Presence = Social.Presence(m.AccountSUID),
            AccountLevel = level, Rank = m.Rank,
            LastLogin = online ? DateTime.UtcNow : a?.LastLogin ?? m.Joined, DateJoined = m.Joined,
            SelectedAvatar = avatar, SelectedBadge = badge, SelectedBackground = background, SelectedTitle = title,
            IsRobotEmployee = false, PlayerBoosts = new List<PlayerBoostStatus>(),
        };
    }

    private static List<GuildMemberEntry> Roster(Guild g) => g.Members.Select(m => MemberEntry(g, m)).ToList();

    private static GuildLeaderboardInfoForNetwork ListEntry(Guild g, uint rank) => new()
    {
        Rank = rank, GuildID = g.Id, Name = g.Name, Tag = g.Tag, Description = g.Description,
        MemberCount = (ulong)g.Members.Count, ActiveGuildPoints = 0, BestSeasonID = 0, BestSeasonPoints = 0,
        AcceptingApplications = g.AcceptingApplications, GuildMMR = Sabotage.GuildEntries(g.Id),
    };

    // Pushes the player's account (skulls, guild) so the Dashboard's header and caches update.
    private static IEnumerable<BotNetMessage> AccountPush(Session s) =>
        Handlers.Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().Select(m => (BotNetMessage)Reply.Push(s, m)).ToList();

    private static LogEntry AddLog(Guild g, eGuildTransactionLogEvent ev)
    {
        var e = new LogEntry { When = DateTime.UtcNow, Event = ev, Actor = MyAccount, ActorName = PlayerName };
        g.Log.Add(e);
        return e;
    }

    // ---------------------------------------------------------------- handlers

    public static IEnumerable<BotNetMessage> Handle(Session s, BotNetMessage msg)
    {
        switch (msg)
        {
            case RequestCheckGuildName r:
                yield return Reply.To(r, new ResponseCheckGuildName { Status = Check(eGuildCreationField.Name, r.Name) });
                break;
            case RequestCheckGuildTag r:
                yield return Reply.To(r, new ResponseCheckGuildTag { Status = Check(eGuildCreationField.Tag, r.Tag) });
                break;
            case RequestCreateGuild r:
                foreach (var m in Create(s, r)) yield return m;
                break;
            case RequestGetGuildDetail r:
                lock (Gate) yield return Reply.To(r, DetailResponse(ById(r.GuildID)));
                break;
            case RequestGetGuildDetailByTag r:
                lock (Gate) yield return Reply.To(r, DetailResponse(ByTag(r.GuildTag)));
                break;
            case RequestSetGuildMOTD r:
                foreach (var m in Edit(s, r, g => g.Motd = Clip(r.MOTD, 500), eGuildTransactionLogEvent.ChangeMOTD,
                             st => new ResponseSetGuildMOTD { Status = st }, motd: true)) yield return m;
                break;
            case RequestSetGuildDescription r:
                foreach (var m in Edit(s, r, g => g.Description = Clip(r.Description, 1000), eGuildTransactionLogEvent.ChangeDescription,
                             st => new ResponseSetGuildDescription { Status = st })) yield return m;
                break;
            case RequestToggleGuildAcceptingApplications r:
                foreach (var m in Edit(s, r, g => g.AcceptingApplications = r.IsAcceptingApplications, null,
                             st => new ResponseToggleGuildAcceptingApplications { Status = st, IsAcceptingApplications = r.IsAcceptingApplications })) yield return m;
                break;
            case RequestLeaveGuild r:
                foreach (var m in Leave(s, r)) yield return m;
                break;
            case RequestDisbandGuild r:
                foreach (var m in Disband(s, r)) yield return m;
                break;
            case RequestGetPlayerProfile r:
                yield return Reply.To(r, Profile(r.TargetAccountSUID));
                break;
            case RequestGuildListFindByName r:
                yield return Reply.To(r, List(g => string.Equals(g.Name, r.GuildName?.Trim(), StringComparison.OrdinalIgnoreCase), r.OnlyGuildsAcceptingApplications));
                break;
            case RequestGuildListSearchByName r:
                yield return Reply.To(r, List(g => Contains(g.Name, r.GuildName), r.OnlyGuildsAcceptingApplications));
                break;
            case RequestGuildListFindByTag r:
                yield return Reply.To(r, List(g => string.Equals(g.Tag, r.GuildTag?.Trim(), StringComparison.OrdinalIgnoreCase), r.OnlyGuildsAcceptingApplications));
                break;
            case RequestGuildListSearchByTag r:
                yield return Reply.To(r, List(g => Contains(g.Tag, r.GuildTag), r.OnlyGuildsAcceptingApplications));
                break;
            case RequestGetApplicationsForGuild r:
                yield return Reply.To(r, ApplicationsForGuild()); break;
            case RequestGetGuildInvitesForGuild r:
                yield return Reply.To(r, InvitesForGuild()); break;
            case RequestGetIncomingGuildInvites r:
                yield return Reply.To(r, IncomingInvites()); break;
            case RequestGetOutgoingGuildApplications r:
                yield return Reply.To(r, OutgoingApplications()); break;
            case RequestSendGuildInvite r:
                yield return Reply.To(r, SendInvite(r.TargetPlayerName)); break;
            case RequestAcceptGuildInvite r:
                foreach (var m in AcceptInvite(s, r)) yield return m; break;
            case RequestRejectGuildInvite r:
                yield return Reply.To(r, RejectInvite(r.InviteID)); break;
            case RequestCancelGuildInvite r:
                yield return Reply.To(r, CancelInvite(r.InviteID)); break;
            case RequestApplyToGuild r:
                yield return Reply.To(r, Apply(r.GuildName, r.Message)); break;
            case RequestAcceptGuildApplication r:
                yield return Reply.To(r, AcceptApplication(r.ApplicationID)); break;
            case RequestRejectGuildApplication r:
                yield return Reply.To(r, RejectApplication(r.ApplicationID)); break;
            case RequestCancelGuildApplication r:
                yield return Reply.To(r, CancelApplication(r.ApplicationID)); break;
            case RequestPromoteGuildMember r:
                yield return Reply.To(r, new ResponsePromoteGuildMember { Status = ChangeRank(r.TargetAccountSUID, +1) }); break;
            case RequestDemoteGuildMember r:
                yield return Reply.To(r, new ResponseDemoteGuildMember { Status = ChangeRank(r.TargetAccountSUID, -1) }); break;
            case RequestRemoveGuildMember r:
                yield return Reply.To(r, new ResponseRemoveGuildMember { Status = Kick(r.TargetAccountSUID) }); break;
            case RequestAssignGuildLeader r:
                yield return Reply.To(r, new ResponseAssignGuildLeader { Status = AssignLeader(r.TargetAccountSUID) }); break;
        }
    }

    public static bool Handles(BotNetMessage msg) => msg is RequestCheckGuildName or RequestCheckGuildTag or RequestCreateGuild
        or RequestGetGuildDetail or RequestGetGuildDetailByTag or RequestSetGuildMOTD or RequestSetGuildDescription
        or RequestToggleGuildAcceptingApplications or RequestLeaveGuild or RequestDisbandGuild or RequestGetPlayerProfile
        or RequestGuildListFindByName or RequestGuildListSearchByName or RequestGuildListFindByTag or RequestGuildListSearchByTag
        or RequestGetApplicationsForGuild or RequestGetGuildInvitesForGuild or RequestGetIncomingGuildInvites
        or RequestGetOutgoingGuildApplications or RequestSendGuildInvite or RequestApplyToGuild
        or RequestAcceptGuildInvite or RequestRejectGuildInvite or RequestCancelGuildInvite
        or RequestAcceptGuildApplication or RequestRejectGuildApplication or RequestCancelGuildApplication
        or RequestPromoteGuildMember or RequestDemoteGuildMember or RequestRemoveGuildMember or RequestAssignGuildLeader;

    private static string Clip(string v, int max) { v ??= ""; return v.Length > max ? v[..max] : v; }
    private static bool Contains(string have, string want) =>
        string.IsNullOrWhiteSpace(want) || have.Contains(want.Trim(), StringComparison.OrdinalIgnoreCase);

    private static ResponseGetGuildDetail DetailResponse(Guild g) => g == null
        ? new ResponseGetGuildDetail { Status = eGuildOperationStatus.UnknownGuild, Roster = new List<GuildMemberEntry>() }
        : new ResponseGetGuildDetail { Status = eGuildOperationStatus.Success, GuildDetail = Detail(g), Roster = Roster(g) };

    private static IEnumerable<BotNetMessage> Create(Session s, RequestCreateGuild r)
    {
        var cfg = ServerConfig.Current.Guilds;
        string name = (r.GuildName ?? "").Trim(), tag = (r.GuildTag ?? "").Trim();
        eGuildOperationStatus st;
        if (Mine() != null) st = eGuildOperationStatus.AlreadyInGuild;
        else if (PlayerState.Current.Level < cfg.MinLevel) st = eGuildOperationStatus.NotHighEnoughLevel;
        else if (PlayerState.Current.Skulls < cfg.CostSkulls) st = eGuildOperationStatus.CreateGuild_NotEnoughSkulls;
        else if ((st = Check(eGuildCreationField.Name, name)) == eGuildOperationStatus.Success)
            st = Check(eGuildCreationField.Tag, tag);
        if (st != eGuildOperationStatus.Success)
        {
            Log.Info($"Guild \"{name}\" [{tag}] not created: {st}");
            yield return Reply.To(r, new ResponseCreateGuild { Status = st, Roster = new List<GuildMemberEntry>() });
            yield break;
        }
        Guild g;
        lock (Gate)
        {
            g = new Guild { Id = _store.NextId++, Name = name, Tag = tag.ToUpperInvariant(), FoundedOn = DateTime.UtcNow };
            g.Members.Add(new Member { AccountSUID = MyAccount, Name = PlayerName, Rank = eGuildMemberRank.Leader, Joined = g.FoundedOn });
            AddLog(g, eGuildTransactionLogEvent.CreateGuild);
            _store.Guilds.Add(g);
            Save();
        }
        PlayerState.Mutate(p => p.Skulls -= cfg.CostSkulls);
        Log.Info($"Guild founded: [{g.Tag}] {g.Name} (-{cfg.CostSkulls} skulls, now {PlayerState.Current.Skulls})");
        yield return Reply.To(r, new ResponseCreateGuild { Status = eGuildOperationStatus.Success, GuildDetail = Detail(g), Roster = Roster(g) });
        foreach (var m in AccountPush(s)) yield return m;
        Chat.JoinedGuild(MyAccount, g.Id, g.Name);
    }

    private static IEnumerable<BotNetMessage> Edit(Session s, BotNetMessage r, Action<Guild> change, eGuildTransactionLogEvent? ev,
                                                   Func<eGuildOperationStatus, BotNetMessage> response, bool motd = false)
    {
        Guild g; LogEntry e = null; GuildDetail detail = null;
        eGuildOperationStatus st;
        lock (Gate)
        {
            g = Of(MyAccount);
            Member me = g?.Members.First(m => m.AccountSUID == MyAccount);
            if (g == null) st = eGuildOperationStatus.RequestingPlayerNotInGuild;
            else if (me!.Rank < eGuildMemberRank.Officer) st = eGuildOperationStatus.InsufficientRank;
            else
            {
                change(g);
                if (ev.HasValue)
                {
                    e = AddLog(g, ev.Value);
                    e.Text = ev == eGuildTransactionLogEvent.ChangeMOTD ? g.Motd : ev == eGuildTransactionLogEvent.ChangeDescription ? g.Description : "";
                }
                Save();
                detail = Detail(g);
                st = eGuildOperationStatus.Success;
            }
        }
        yield return Reply.To(r, response(st));
        if (st != eGuildOperationStatus.Success) yield break;
        Log.Info($"Guild [{g!.Tag}] updated ({r.GetType().Name.Replace("Request", "")})");
        yield return Reply.Push(s, new PushGuildDetailUpdate { Status = eGuildOperationStatus.Success, GuildDetail = detail! });
        if (e != null) yield return Reply.Push(s, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) });
        if (motd) yield return Reply.Push(s, new PushGuildMOTD { MOTD = g.Motd });
        // ... and to the other members who are online.
        PushMembers(g, new PushGuildDetailUpdate { Status = eGuildOperationStatus.Success, GuildDetail = detail }, except: MyAccount);
        if (e != null) PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) }, except: MyAccount);
        if (motd) PushMembers(g, new PushGuildMOTD { MOTD = g.Motd }, except: MyAccount);
    }

    private static IEnumerable<BotNetMessage> Leave(Session s, RequestLeaveGuild r)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Of(MyAccount);
            Member me = g?.Members.First(m => m.AccountSUID == MyAccount);
            if (g == null) st = eGuildOperationStatus.PlayerNotInGuild;
            else if (me!.Rank == eGuildMemberRank.Leader) st = eGuildOperationStatus.LeaderCannotLeaveGuild;   // disband or hand over first
            else
            {
                g.Members.Remove(me);
                var e = new LogEntry { When = DateTime.UtcNow, Event = eGuildTransactionLogEvent.MemberLeft, Actor = MyAccount, ActorName = PlayerName };
                g.Log.Add(e);
                Save();
                st = eGuildOperationStatus.Success;
                Log.Info($"{PlayerName} left guild [{g.Tag}] {g.Name}");
                PushMembers(g, new PushGuildMemberEntryRemoved { RemovedPlayerAccountSUID = MyAccount });
                Chat.LeftGuild(MyAccount, g.Id);
                PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) });
            }
        }
        yield return Reply.To(r, new ResponseLeaveGuild { Status = st });
        if (st != eGuildOperationStatus.Success) yield break;
        yield return Reply.Push(s, new PushLeftGuild());
        foreach (var m in AccountPush(s)) yield return m;
    }

    private static IEnumerable<BotNetMessage> Disband(Session s, RequestDisbandGuild r)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Of(MyAccount);
            Member me = g?.Members.First(m => m.AccountSUID == MyAccount);
            if (g == null) st = eGuildOperationStatus.PlayerNotInGuild;
            else if (me!.Rank != eGuildMemberRank.Leader) st = eGuildOperationStatus.PlayerIsNotGuildLeader;
            else
            {
                _store.Guilds.Remove(g);
                _store.Invites.RemoveAll(i => i.GuildId == g.Id);
                _store.Applications.RemoveAll(a => a.GuildId == g.Id);
                Save();
                st = eGuildOperationStatus.Success;
                Log.Info($"Guild disbanded: [{g.Tag}] {g.Name}");
                PushMembers(g, new PushGuildDisbanded(), except: MyAccount);
                Chat.GuildClosed(g.Members.Select(m => m.AccountSUID), g.Id);
            }
        }
        yield return Reply.To(r, new ResponseDisbandGuild { Status = st });
        if (st != eGuildOperationStatus.Success) yield break;
        yield return Reply.Push(s, new PushGuildDisbanded());
        foreach (var m in AccountPush(s)) yield return m;
    }

    private static ResponseGetPlayerProfile Profile(ulong account)
    {
        Accounts.Account a = Accounts.BySuid(account);
        if (a == null)
            return new ResponseGetPlayerProfile { Status = eGuildOperationStatus.PlayerNotFound, PlayerBoosts = new List<PlayerBoostStatus>() };
        return Accounts.With(a, () =>
        {
            PlayerState p = PlayerState.Current;
            return new ResponseGetPlayerProfile
            {
                Status = eGuildOperationStatus.Success, PlayerBoosts = new List<PlayerBoostStatus>(),
                MemberDetail = new AccountPlayerProfile
                {
                    AccountSUID = a.Suid, Name = a.Name, AccountLevel = p.Level,
                    AvatarKey = p.Avatar, Badge = p.Badge, Background = p.Background, Title = p.Title,
                    SiegeWins = 0, SurvivalWins = (ulong)p.Heroes.Values.Sum(h => (long)h.Wins),
                },
            };
        });
    }

    private static ResponseGuildListInfo List(Func<Guild, bool> match, bool onlyAccepting)
    {
        lock (Gate)
        {
            var found = _store.Guilds.Where(match).Where(g => !onlyAccepting || g.AcceptingApplications).OrderBy(g => g.Name).ToList();
            return new ResponseGuildListInfo
            {
                Status = found.Count > 0 ? eGuildOperationStatus.Success : eGuildOperationStatus.UnknownGuild,
                GuildList = found.Select((g, i) => ListEntry(g, (uint)i + 1)).ToList(),
            };
        }
    }
}
