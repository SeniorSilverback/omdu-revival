// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Guild membership with several players: invites (an officer invites a player by name, the player
// accepts or declines, officers can cancel), applications (a player applies to a guild that accepts
// applications, officers accept or reject, the player can cancel), ranks (the leader promotes
// members to officer and demotes them, officers kick members, the leader kicks anyone and can hand
// over leadership). Every change reaches the guild's online members straight away.
using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OMDU.Server;

public static partial class Guilds
{
    public sealed class Invite
    {
        public ulong Id { get; set; }
        public ulong GuildId { get; set; }
        public ulong Account { get; set; }      // the invited player
        public ulong InvitedBy { get; set; }
        public DateTime When { get; set; }
    }

    public sealed class Application
    {
        public ulong Id { get; set; }
        public ulong GuildId { get; set; }
        public ulong Account { get; set; }      // the applicant
        public string Message { get; set; } = "";
        public eApplicationStatus Status { get; set; } = eApplicationStatus.Pending;
        public DateTime When { get; set; }
    }

    // ---------------------------------------------------------------- helpers

    // Sends a message to every online member of a guild (except one).
    private static void PushMembers(Guild g, BotNetMessage m, ulong except = 0)
    {
        foreach (Member x in g.Members.ToList())
            if (x.AccountSUID != except) Accounts.Push(x.AccountSUID, m);
    }

    private static void PushOfficers(Guild g, BotNetMessage m)
    {
        foreach (Member x in g.Members.Where(x => x.Rank >= eGuildMemberRank.Officer).ToList())
            Accounts.Push(x.AccountSUID, m);
    }

    private static string NameOfAccount(ulong suid) => Accounts.BySuid(suid)?.Name ?? "";

    private static GuildInvite ToNet(Invite i)
    {
        Guild g = ById(i.GuildId);
        return new GuildInvite
        {
            InviteID = i.Id, PlayerAccountID = i.Account, GuildID = i.GuildId, PlayerName = NameOfAccount(i.Account),
            GuildName = g?.Name ?? "", GuildTag = g?.Tag ?? "", RequestDate = i.When,
        };
    }

    private static GuildApplication ToNet(Application a)
    {
        Guild g = ById(a.GuildId);
        return new GuildApplication
        {
            ApplicationID = a.Id, PlayerAccountID = a.Account, PlayerName = NameOfAccount(a.Account), GuildID = a.GuildId,
            GuildName = g?.Name ?? "", GuildTag = g?.Tag ?? "", Message = a.Message ?? "", Status = a.Status, RequestDate = a.When,
        };
    }

    private static Member MeIn(Guild g) => g?.Members.FirstOrDefault(m => m.AccountSUID == MyAccount);

    private static LogEntry AddLog(Guild g, eGuildTransactionLogEvent ev, ulong target)
    {
        LogEntry e = AddLog(g, ev);
        e.Target = target;
        e.TargetName = NameOfAccount(target);
        return e;
    }

    // A player joins a guild (accepted invite or application): roster, log and everyone's screens.
    private static void Join(Guild g, ulong account, eGuildTransactionLogEvent ev, ulong actor)
    {
        var member = new Member { AccountSUID = account, Name = NameOfAccount(account), Rank = eGuildMemberRank.Member, Joined = DateTime.UtcNow };
        g.Members.Add(member);
        // The player's other invites and applications are done with.
        _store.Invites.RemoveAll(i => i.Account == account);
        _store.Applications.RemoveAll(a => a.Account == account);
        var e = new LogEntry
        {
            When = DateTime.UtcNow, Event = ev, Actor = actor, ActorName = NameOfAccount(actor),
            Target = account, TargetName = member.Name,
        };
        g.Log.Add(e);
        Save();
        Log.Info($"{member.Name} joined guild [{g.Tag}] {g.Name}");
        PushMembers(g, new PushGuildMemberEntryAdded { MemberEntry = MemberEntry(g, member) }, except: account);
        PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) }, except: account);
        // The new member's Dashboard shows the guild tag next to their name.
        Chat.JoinedGuild(account, g.Id, g.Name);
        Session s = Accounts.SessionOf(account);
        if (s != null) foreach (var m in Accounts.With(Accounts.BySuid(account), () => AccountPush(s).ToList())) _ = s.Connection.Send(m);
    }

    // ---------------------------------------------------------------- lists

    private static ResponseGetApplicationsForGuild ApplicationsForGuild()
    {
        lock (Gate)
        {
            Guild g = Mine();
            return new ResponseGetApplicationsForGuild
            {
                Status = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild : eGuildOperationStatus.Success,
                IncomingApplications = g == null ? new() : _store.Applications.Where(a => a.GuildId == g.Id && a.Status == eApplicationStatus.Pending).Select(ToNet).ToList(),
            };
        }
    }

    private static ResponseGetGuildInvitesForGuild InvitesForGuild()
    {
        lock (Gate)
        {
            Guild g = Mine();
            return new ResponseGetGuildInvitesForGuild
            {
                Status = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild : eGuildOperationStatus.Success,
                GuildInvites = g == null ? new() : _store.Invites.Where(i => i.GuildId == g.Id).Select(ToNet).ToList(),
            };
        }
    }

    private static ResponseGetIncomingGuildInvites IncomingInvites()
    {
        lock (Gate)
            return new ResponseGetIncomingGuildInvites
            {
                Status = eGuildOperationStatus.Success,
                Invites = _store.Invites.Where(i => i.Account == MyAccount).Select(ToNet).ToList(),
            };
    }

    private static ResponseGetOutgoingGuildApplications OutgoingApplications()
    {
        lock (Gate)
            return new ResponseGetOutgoingGuildApplications
            {
                Status = eGuildOperationStatus.Success,
                Applications = _store.Applications.Where(a => a.Account == MyAccount).Select(ToNet).ToList(),
            };
    }

    // ---------------------------------------------------------------- invites

    private static ResponseSendGuildInvite SendInvite(string targetName)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Mine();
            Member me = MeIn(g);
            Accounts.Account target = Accounts.ByName(targetName);
            st = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
               : me.Rank < eGuildMemberRank.Officer ? eGuildOperationStatus.InsufficientRank
               : target == null ? eGuildOperationStatus.PlayerNotFound
               : Of(target.Suid) != null ? eGuildOperationStatus.AlreadyInGuild
               : g.Members.Count >= ServerConfig.Current.Guilds.MaxMembers ? eGuildOperationStatus.GuildRosterFull
               : _store.Invites.Any(i => i.GuildId == g.Id && i.Account == target.Suid) ? eGuildOperationStatus.ApplyToGuild_ExistingInvite
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success)
            {
                var inv = new Invite { Id = _store.NextRequestId++, GuildId = g.Id, Account = target.Suid, InvitedBy = MyAccount, When = DateTime.UtcNow };
                _store.Invites.Add(inv);
                Save();
                Accounts.Push(target.Suid, new PushGuildInviteAdded { AddedInvite = ToNet(inv) });
                Log.Info($"{PlayerName} invited {target.Name} to guild [{g.Tag}]");
            }
            else Log.Info($"Guild invite from {PlayerName} to \"{targetName}\" refused: {st}");
        }
        return new ResponseSendGuildInvite { Status = st };
    }

    private static IEnumerable<BotNetMessage> AcceptInvite(Session s, RequestAcceptGuildInvite r)
    {
        eGuildOperationStatus st;
        Guild g = null;
        lock (Gate)
        {
            Invite inv = _store.Invites.FirstOrDefault(i => i.Id == r.InviteID && i.Account == MyAccount);
            g = inv == null ? null : ById(inv.GuildId);
            st = inv == null || g == null ? eGuildOperationStatus.UnknownGuild
               : Mine() != null ? eGuildOperationStatus.AlreadyInGuild
               : g.Members.Count >= ServerConfig.Current.Guilds.MaxMembers ? eGuildOperationStatus.GuildRosterFull
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success) Join(g, MyAccount, eGuildTransactionLogEvent.AcceptInvite, inv.InvitedBy);
        }
        yield return Reply.To(r, st == eGuildOperationStatus.Success
            ? new ResponseAcceptGuildInvite { Status = st, GuildDetail = Detail(g), Roster = Roster(g) }
            : new ResponseAcceptGuildInvite { Status = st, Roster = new List<GuildMemberEntry>() });
    }

    private static ResponseRejectGuildInvite RejectInvite(ulong inviteId)
    {
        bool ok;
        lock (Gate)
        {
            Invite inv = _store.Invites.FirstOrDefault(i => i.Id == inviteId && i.Account == MyAccount);
            ok = inv != null && _store.Invites.Remove(inv);
            if (ok) { Save(); Log.Info($"{PlayerName} declined a guild invite"); }
        }
        return new ResponseRejectGuildInvite { InviteID = inviteId, Status = ok ? eGuildOperationStatus.Success : eGuildOperationStatus.Failed };
    }

    private static ResponseCancelGuildInvite CancelInvite(ulong inviteId)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Mine();
            Invite inv = g == null ? null : _store.Invites.FirstOrDefault(i => i.Id == inviteId && i.GuildId == g.Id);
            st = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
               : MeIn(g).Rank < eGuildMemberRank.Officer ? eGuildOperationStatus.InsufficientRank
               : inv == null ? eGuildOperationStatus.Failed
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success)
            {
                _store.Invites.Remove(inv);
                Save();
                Accounts.Push(inv.Account, new PushGuildInviteRemoved { InviteID = inv.Id });
            }
        }
        return new ResponseCancelGuildInvite { InviteID = inviteId, Status = st };
    }

    // ---------------------------------------------------------------- applications

    private static ResponseApplyToGuild Apply(string guildName, string message)
    {
        eGuildOperationStatus st;
        Application app = null;
        lock (Gate)
        {
            Guild g = ByName(guildName) ?? ByTag(guildName);
            st = Mine() != null ? eGuildOperationStatus.AlreadyInGuild
               : g == null ? eGuildOperationStatus.UnknownGuild
               : !g.AcceptingApplications ? eGuildOperationStatus.ApplyToGuild_GuildNotAcceptingApplications
               : _store.Invites.Any(i => i.GuildId == g.Id && i.Account == MyAccount) ? eGuildOperationStatus.ApplyToGuild_ExistingInvite
               : _store.Applications.Any(a => a.GuildId == g.Id && a.Account == MyAccount && a.Status == eApplicationStatus.Pending) ? eGuildOperationStatus.ApplyToGuild_ExistingApplication
               : g.Members.Count >= ServerConfig.Current.Guilds.MaxMembers ? eGuildOperationStatus.GuildRosterFull
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success)
            {
                _store.Applications.RemoveAll(a => a.GuildId == g.Id && a.Account == MyAccount);   // an old rejected one
                app = new Application { Id = _store.NextRequestId++, GuildId = g.Id, Account = MyAccount, Message = Clip(message, 300), When = DateTime.UtcNow };
                _store.Applications.Add(app);
                Save();
                PushOfficers(g, new PushGuildApplicationAdded { AddedApplication = ToNet(app) });
                Log.Info($"{PlayerName} applied to guild [{g.Tag}]");
            }
        }
        return new ResponseApplyToGuild
        {
            Status = st,
            Application = app != null ? ToNet(app) : new GuildApplication
            {
                PlayerAccountID = MyAccount, PlayerName = PlayerName, GuildName = guildName ?? "", GuildTag = "", Message = message ?? "",
            },
        };
    }

    private static ResponseAcceptGuildApplication AcceptApplication(ulong applicationId)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Mine();
            Application app = g == null ? null : _store.Applications.FirstOrDefault(a => a.Id == applicationId && a.GuildId == g.Id);
            st = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
               : MeIn(g).Rank < eGuildMemberRank.Officer ? eGuildOperationStatus.InsufficientRank
               : app == null ? eGuildOperationStatus.NoApplicationsFound
               : Of(app.Account) != null ? eGuildOperationStatus.AlreadyInGuild
               : g.Members.Count >= ServerConfig.Current.Guilds.MaxMembers ? eGuildOperationStatus.GuildRosterFull
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success)
            {
                ulong applicant = app.Account;
                Join(g, applicant, eGuildTransactionLogEvent.AcceptApplication, MyAccount);
                Accounts.Push(applicant, new PushGuildApplicationAccepted { GuildDetail = Detail(g), Roster = Roster(g) });
            }
        }
        return new ResponseAcceptGuildApplication { Status = st };
    }

    private static ResponseRejectGuildApplication RejectApplication(ulong applicationId)
    {
        eGuildOperationStatus st;
        lock (Gate)
        {
            Guild g = Mine();
            Application app = g == null ? null : _store.Applications.FirstOrDefault(a => a.Id == applicationId && a.GuildId == g.Id);
            st = g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
               : MeIn(g).Rank < eGuildMemberRank.Officer ? eGuildOperationStatus.InsufficientRank
               : app == null ? eGuildOperationStatus.NoApplicationsFound
               : eGuildOperationStatus.Success;
            if (st == eGuildOperationStatus.Success)
            {
                app.Status = eApplicationStatus.Rejected;
                Save();
                Accounts.Push(app.Account, new PushGuildApplicationRejected { ApplicationID = app.Id, Status = eApplicationStatus.Rejected });
                Log.Info($"{PlayerName} rejected {NameOfAccount(app.Account)}'s application to [{g.Tag}]");
            }
        }
        return new ResponseRejectGuildApplication { ApplicationID = applicationId, Status = st };
    }

    private static ResponseCancelGuildApplication CancelApplication(ulong applicationId)
    {
        bool ok;
        lock (Gate)
        {
            Application app = _store.Applications.FirstOrDefault(a => a.Id == applicationId && a.Account == MyAccount);
            ok = app != null && _store.Applications.Remove(app);
            if (ok)
            {
                Save();
                if (ById(app.GuildId) is Guild g) PushOfficers(g, new PushGuildApplicationCancelled { ApplicationID = app.Id });
            }
        }
        return new ResponseCancelGuildApplication { ApplicationID = applicationId, Status = ok ? eGuildOperationStatus.Success : eGuildOperationStatus.Failed };
    }

    // ---------------------------------------------------------------- ranks

    // +1 promotes a member to officer, -1 demotes an officer to member. Only the leader can.
    private static eGuildOperationStatus ChangeRank(ulong target, int step)
    {
        lock (Gate)
        {
            Guild g = Mine();
            Member me = MeIn(g);
            Member t = g?.Members.FirstOrDefault(m => m.AccountSUID == target);
            eGuildOperationStatus st =
                g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
                : t == null ? eGuildOperationStatus.ModifyMember_RequestingPlayerAndMemberNotInSameGuild
                : me.Rank != eGuildMemberRank.Leader ? eGuildOperationStatus.InsufficientRank
                : t.Rank == eGuildMemberRank.Leader ? eGuildOperationStatus.ModifyMember_CannotDemoteLeader
                : step > 0 && t.Rank >= eGuildMemberRank.Officer ? eGuildOperationStatus.ModifyMember_MemberAtMaximumRank
                : step < 0 && t.Rank <= eGuildMemberRank.Member ? eGuildOperationStatus.ModifyMember_MemberAtMinimumRank
                : eGuildOperationStatus.Success;
            if (st != eGuildOperationStatus.Success) return st;
            t.Rank = step > 0 ? eGuildMemberRank.Officer : eGuildMemberRank.Member;
            LogEntry e = AddLog(g, step > 0 ? eGuildTransactionLogEvent.MemberPromoted : eGuildTransactionLogEvent.MemberDemoted, target);
            Save();
            Log.Info($"{PlayerName} {(step > 0 ? "promoted" : "demoted")} {t.Name} in [{g.Tag}]");
            PushMembers(g, new PushGuildMemberEntryUpdated { MemberEntry = MemberEntry(g, t) });
            PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) });
            return st;
        }
    }

    // Officers can remove members; the leader can remove anyone but themselves.
    private static eGuildOperationStatus Kick(ulong target)
    {
        lock (Gate)
        {
            Guild g = Mine();
            Member me = MeIn(g);
            Member t = g?.Members.FirstOrDefault(m => m.AccountSUID == target);
            eGuildOperationStatus st =
                g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
                : t == null ? eGuildOperationStatus.ModifyMember_MemberNotInGuild
                : t.Rank == eGuildMemberRank.Leader ? eGuildOperationStatus.ModifyMember_CannotKickLeader
                : me.Rank < eGuildMemberRank.Officer || (me.Rank == eGuildMemberRank.Officer && t.Rank >= eGuildMemberRank.Officer) ? eGuildOperationStatus.InsufficientRank
                : eGuildOperationStatus.Success;
            if (st != eGuildOperationStatus.Success) return st;
            g.Members.Remove(t);
            LogEntry e = AddLog(g, eGuildTransactionLogEvent.MemberKicked, target);
            Save();
            Log.Info($"{PlayerName} removed {t.Name} from [{g.Tag}]");
            PushMembers(g, new PushGuildMemberEntryRemoved { RemovedPlayerAccountSUID = target });
            PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) });
            Accounts.Push(target, new PushLeftGuild());
            Chat.LeftGuild(target, g.Id);
            Session ts = Accounts.SessionOf(target);
            if (ts != null) foreach (var m in Accounts.With(Accounts.BySuid(target), () => AccountPush(ts).ToList())) _ = ts.Connection.Send(m);
            return st;
        }
    }

    // The leader hands the guild to another member and becomes an officer.
    private static eGuildOperationStatus AssignLeader(ulong target)
    {
        lock (Gate)
        {
            Guild g = Mine();
            Member me = MeIn(g);
            Member t = g?.Members.FirstOrDefault(m => m.AccountSUID == target);
            eGuildOperationStatus st =
                g == null ? eGuildOperationStatus.RequestingPlayerNotInGuild
                : me.Rank != eGuildMemberRank.Leader ? eGuildOperationStatus.PlayerIsNotGuildLeader
                : t == null || t == me ? eGuildOperationStatus.ModifyMember_MemberNotInGuild
                : eGuildOperationStatus.Success;
            if (st != eGuildOperationStatus.Success) return st;
            t.Rank = eGuildMemberRank.Leader;
            me.Rank = eGuildMemberRank.Officer;
            LogEntry e = AddLog(g, eGuildTransactionLogEvent.LeaderAssigned, target);
            Save();
            Log.Info($"{PlayerName} made {t.Name} leader of [{g.Tag}]");
            PushMembers(g, new PushGuildMemberEntryUpdated { MemberEntry = MemberEntry(g, t) });
            PushMembers(g, new PushGuildMemberEntryUpdated { MemberEntry = MemberEntry(g, me) });
            PushMembers(g, new PushGuildTransactionLogEntryAdded { NewLogEntry = Entry(g, e) });
            return st;
        }
    }

    // Guild mates see each other come online, go offline, join lobbies ...
    public static void PresenceChanged(Accounts.Account a, ePlayerPresence presence)
    {
        Guild g;
        lock (Gate) g = Of(a.Suid);
        if (g != null) PushMembers(g, new GuildPresenceChanged { AccountSUID = a.Suid, PlayerName = a.Name, Presence = presence }, except: a.Suid);
    }
}
