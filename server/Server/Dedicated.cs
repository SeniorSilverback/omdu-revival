// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Dedicated matches (config DedicatedMatches): instead of the party leader's game hosting the match,
// this server starts a game server for it (SpitfireGame.exe in server mode, through
// SpitfireOMDU.exe -omdudedicated, on this PC) and every player, the leader included, joins it.
// The results come from that game server's own log, so a player's game can't change them; what a
// player's launcher reports only says that their game has closed.
//
// Sabotage (config DedicatedSabotage) gets two: one per team, linked by the hook through shared
// memory (omdu_sabotage.txt), the second on the first's port + 10 (7777 -> 7787), as the original
// servers ran it. Each team's results come from its own server's log.
//
// Matches start one at a time (each server reads the shared match settings when it starts) and run
// side by side once started, each on its own port.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NetworkProtocols;

namespace OMDU.Server;

public static class Dedicated
{
    public static bool For(Lobby l) =>
        ServerConfig.Current.DedicatedMatches && (!l.IsSabotage || ServerConfig.Current.DedicatedSabotage);

    // Sabotage's second team plays on the first server's port + this.
    public const int SecondTeamOffset = GameLaunch.SabotageSecondPort - 7777;

    sealed class Srv
    {
        public int Port;
        public string Name = "";                  // for the log: "match server", "team 1 server" ...
        public List<Lobby.Member> Members = new();
        public string LogPath = "";
        public Process Proc;
        public MatchLog Result;
        public int Bots;                          // test bots on this server
    }

    sealed class Match
    {
        public ulong LobbyId;
        public string Map = "";
        public bool Sabotage;
        public List<Srv> Servers = new();
        public List<Lobby.Member> Members = new();
        public readonly ConcurrentDictionary<int, bool> Open = new();   // join keys not settled yet
        public volatile bool Over;
        public bool AutoTest;                     // bots only, nobody joins (the autotest command)
        public IEnumerable<int> Ports => Servers.Select(s => s.Port);
    }

    static readonly ConcurrentDictionary<int, Match> ByKey = new();     // every join key of a running match
    static readonly ConcurrentDictionary<int, Match> ByPort = new();
    static readonly ConcurrentDictionary<int, bool> Settled = new();    // keys whose result came from the server
    static readonly SemaphoreSlim StartGate = new(1, 1);

    static string LogDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "My Games", "Orcs Must Die Unchained", "SpitfireGame", "Logs");

    // Free ports for a match (two for Sabotage), or an error when MaxDedicatedMatches are running.
    public static string Reserve(Lobby l, out List<int> ports)
    {
        var cfg = ServerConfig.Current;
        for (int i = 0; i < Math.Max(1, cfg.MaxDedicatedMatches); i++)
        {
            int p = (int)cfg.DedicatedPort + i;
            ports = l.IsSabotage ? new List<int> { p, p + SecondTeamOffset } : new List<int> { p };
            if (ports.Any(PortOpen)) continue;   // something else uses it (a match hosted the old way)
            var taken = new List<int>();
            foreach (int x in ports) { if (ByPort.TryAdd(x, null)) taken.Add(x); else break; }
            if (taken.Count == ports.Count) return null;
            foreach (int x in taken) ByPort.TryRemove(x, out _);
        }
        ports = new List<int>();
        return $"the server is already running {cfg.MaxDedicatedMatches} match(es); try again when one has ended";
    }

    public static void Release(IEnumerable<int> ports) { foreach (int p in ports) ByPort.TryRemove(p, out _); }

    // The game server's command line (after SpitfireGame.exe).
    // A server with only test bots waits for nobody (PlayerReadyCount=0: the game starts with no players).
    // -omduautotest: the hook's stand-in player that never readies (full build breaks) is for the
    // autotest only; a bots-only server in a player's Sabotage match (the other team) readies as normal.
    public static string ServerArgs(string mapName, int players, int port, string logName, int bots = 0, bool autoTest = false) =>
        $"server {mapName}?PlayerReadyCount={(players == 0 && bots > 0 ? 0 : Math.Max(1, players))} -seekfreeloadingpcconsole -port={port} -log={logName}" + (autoTest ? " -omduautotest" : "");

    // Starts the match's game server(s) and, once they are ready, sends every player to theirs.
    // Runs in the background; on failure the players are returned to the Dashboard.
    public static void Start(Lobby l, List<Lobby.Member> members, string mapName, List<int> ports)
    {
        var m = new Match { LobbyId = l.Id, Map = mapName, Sabotage = l.IsSabotage, Members = members.ToList() };
        if (l.IsSabotage)
        {
            // The leader's team first (it becomes side 0 of the link), then the other team.
            uint first = members[0].Team;
            m.Servers.Add(NewSrv(l, ports[0], $"team {first} server", members.Where(x => x.Team == first)));
            m.Servers.Add(NewSrv(l, ports[1], "other team's server", members.Where(x => x.Team != first)));
        }
        else m.Servers.Add(NewSrv(l, ports[0], "match server", members));
        foreach (Srv s in m.Servers) ByPort[s.Port] = m;
        foreach (Lobby.Member x in members) { ByKey[x.JoinKey] = m; m.Open[x.JoinKey] = true; }
        _ = Task.Run(() => Run(m));
    }

    static Srv NewSrv(Lobby l, int port, string name, IEnumerable<Lobby.Member> members) => new()
    {
        Port = port, Name = name, Members = members.ToList(),
        LogPath = Path.Combine(LogDir, $"OMDUMatch_{l.Id}{(l.IsSabotage ? "_" + port : "")}.log"),
    };

    static async Task Run(Match m)
    {
        string launcher = Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64", "SpitfireOMDU.exe");
        bool ready = true;
        await StartGate.WaitAsync();
        try
        {
            if (!File.Exists(launcher)) throw new FileNotFoundException($"{launcher} not found (run Install.bat)");
            foreach (Srv s in m.Servers)
            {
                // Starting coin is the map's coin shared by the team size the server expects; each
                // server reads it from DefaultGame.ini when it starts.
                bool leadersTeam = m.Members.Count == 0 ? s == m.Servers[0] : s.Members.Contains(m.Members[0]) || m.Servers.Count == 1;
                int bots = s.Bots = GameLaunch.SetServerBots(leadersTeam);
                if (bots > 0) Log.Info($"Lobby {m.LobbyId}: {s.Name} gets {bots} test bot(s)");
                // Sabotage: the other team's bots can't use cards, so this server's hook spawns that many
                // of the match's wave cards a round for them.
                int incoming = m.Sabotage ? GameLaunch.OtherTeamBots(leadersTeam) * 2 : 0;   // two minion cards per bot (spells can't be sent yet)
                File.WriteAllText(Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64", $"omdu_botwaves_{s.Port}.txt"), $"{incoming}\r\n");
                if (incoming > 0) Log.Info($"Lobby {m.LobbyId}: {s.Name} gets {incoming} wave card(s) a round from the other team's bots");
                GameLaunch.SetPlayerCount(Math.Max(1, s.Members.Count + bots));
                if (!await StartOne(m, s, launcher)) { ready = false; break; }
            }
        }
        catch (Exception e) { Log.Error($"Lobby {m.LobbyId}: could not start the match server: {e.Message}"); ready = false; }
        finally { StartGate.Release(); }

        if (!ready)
        {
            Stop(m);
            SettleRest(m);
            return;
        }

        foreach (Srv s in m.Servers)
        {
            Log.Info($"Lobby {m.LobbyId}: {s.Name} ready on port {s.Port}, sending {s.Members.Count} player(s) to it");
            foreach (Lobby.Member x in s.Members)
            {
                uint ip = AddressFor(x.Session);
                var start = new DataStartGame
                {
                    TargetIP = ip, Port = (uint)s.Port, PlayerJoinKey = x.JoinKey,
                    GameStateID = Guid.NewGuid(), AdditionaGameLaunchParams = "",
                };
                _ = x.Session.Connection.Send(Reply.Push(x.Session, start));
                Log.Info($"Lobby {m.LobbyId}: {x.Account?.Name ?? "player"} joins at {new IPAddress(ip)}:{s.Port}");
            }
        }

        // Watch the logs for the end of the match; give up after DedicatedMaxMinutes. Sabotage's two
        // servers end together; the second gets up to 20 s after the first.
        var end = DateTime.UtcNow.AddMinutes(Math.Max(5, ServerConfig.Current.DedicatedMaxMinutes));
        if (m.AutoTest) end = DateTime.UtcNow.AddMinutes(45);   /* a bot-only match that hangs doesn't hold the batch for hours */
        DateTime nextNote = DateTime.UtcNow.AddMinutes(2);
        DateTime? firstDone = null;
        while (!m.Over && DateTime.UtcNow < end)
        {
            await Task.Delay(1000);
            foreach (Srv s in m.Servers.Where(x => x.Result == null))
            {
                string text = ReadLog(s.LogPath);
                if (MatchLog.HasEndStats(text)) { s.Result = MatchLog.Parse(text); firstDone ??= DateTime.UtcNow; }
            }
            if (m.Servers.All(s => s.Result != null)) break;
            if (m.AutoTest && DateTime.UtcNow >= nextNote)
            {
                nextNote = DateTime.UtcNow.AddMinutes(2);
                foreach (Srv s in m.Servers)
                {
                    var wv = System.Text.RegularExpressions.Regex.Matches(ReadLog(s.LogPath), @"WaveCount = (\d+)");
                    Log.Info($"Autotest: {s.Name} running" + (wv.Count > 0 ? $", wave {wv[^1].Groups[1].Value}" : ""));
                }
            }
            if (firstDone != null && DateTime.UtcNow - firstDone > TimeSpan.FromSeconds(20)) break;
            if (firstDone == null && m.Servers.Any(s => s.Proc.HasExited)) break;
            if (!m.AutoTest && m.Open.IsEmpty) { Log.Info($"Lobby {m.LobbyId}: every player has left; closing the match server(s)"); break; }
        }
        if (m.Servers.Any(s => s.Result != null))
        {
            foreach (Srv s in m.Servers.Where(x => x.Result != null))
                Log.Info($"Lobby {m.LobbyId}: {s.Name}: match over ({s.Result.Result}, rift points {s.Result.RiftLeft}/{s.Result.RiftStart}, " +
                         $"{s.Result.Players.Count} player object(s) in its report)");
            SettleRest(m);
            // The hook closes each game server a few seconds after its stats; make sure.
            for (int i = 0; i < 30 && m.Servers.Any(s => !s.Proc.HasExited); i++) await Task.Delay(1000);
        }
        else
        {
            if (!m.Over && DateTime.UtcNow >= end) Log.Warn($"Lobby {m.LobbyId}: the match ran over {ServerConfig.Current.DedicatedMaxMinutes} minutes; closing it");
            else if (m.Servers.Any(s => s.Proc.HasExited)) Log.Warn($"Lobby {m.LobbyId}: a match server exited before the match ended");
            SettleRest(m);
        }
        Stop(m);
    }

    // Starts one game server and waits until it takes players.
    static async Task<bool> StartOne(Match m, Srv s, string launcher)
    {
        // A log of the same name still held open (a match server left running from an earlier server
        // run: lobby numbers start over at 1001) can't be replaced, and this server's results would never
        // be found ("a match server exited before the match ended"): a new name then.
        try { if (File.Exists(s.LogPath)) File.Delete(s.LogPath); }
        catch
        {
            string alt = Path.Combine(Path.GetDirectoryName(s.LogPath)!, Path.GetFileNameWithoutExtension(s.LogPath) + "_" + DateTime.Now.ToString("HHmmss") + ".log");
            Log.Warn($"Lobby {m.LobbyId}: {Path.GetFileName(s.LogPath)} is in use (an old match server still running? close SpitfireGame.exe in Task Manager); using {Path.GetFileName(alt)}");
            s.LogPath = alt;
        }
        var psi = new ProcessStartInfo(launcher, (ServerConfig.Current.DedicatedShowConsole ? "-omdudedicatedshow " : "-omdudedicated ")
                                                 + ServerArgs(m.Map, s.Members.Count, s.Port, Path.GetFileName(s.LogPath), s.Bots, m.AutoTest))
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(launcher),
        };
        Log.Info($"Lobby {m.LobbyId}: starting the {s.Name} on port {s.Port}: {psi.Arguments}");
        s.Proc = Process.Start(psi);
        KillWithServer(s.Proc);
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(15, ServerConfig.Current.DedicatedStartSeconds));
        while (DateTime.UtcNow < deadline && !s.Proc.HasExited)
        {
            await Task.Delay(500);
            // Ready once its network port is open (the log is written in blocks, so its "ready"
            // line can show up later).
            if (PortOpen(s.Port) || ReadLog(s.LogPath).Contains("Initializing Game Engine Completed"))
            {
                await Task.Delay(1500);   // let it finish setting up
                if (!s.Proc.HasExited) return true;
                break;
            }
        }
        Log.Error($"Lobby {m.LobbyId}: the {s.Name} did not come up" + (s.Proc.HasExited ? $" (it exited, code {s.Proc.ExitCode})" : "") + $"; see {s.LogPath}");
        return false;
    }

    // Every player still waiting gets their result: from their server's report; for Sabotage, a
    // team whose server wrote none gets the opposite of the other team's; otherwise nothing.
    static void SettleRest(Match m)
    {
        // Everyone's line for the stats page, from their own server's report.
        var lines = new List<(Lobby.Member X, PostGame.Mate Mate)>();
        foreach (Srv s in m.Servers)
            foreach (Lobby.Member x in s.Members)
            {
                if (x.Account == null) continue;
                MatchLog.Player p = s.Result?.Find(x.Account.Suid, x.Account.Name);
                MatchStats st = s.Result != null ? s.Result.StatsOf(p) : new MatchStats();
                var mate = Accounts.With(x.Account, () => new PostGame.Mate
                {
                    Name = x.Account.Name, GuildTag = Guilds.TagOf(x.Account.Suid), GuildName = Guilds.NameOf(x.Account.Suid),
                    Hero = x.HeroGuid, Level = PlayerState.Current.Level,
                    Avatar = PlayerState.Current.Avatar, Background = PlayerState.Current.Background,
                    Badge = PlayerState.Current.Badge, Title = PlayerState.Current.Title,
                });
                mate.Stats = st;
                mate.Coin = p?.Coin ?? 0; mate.Traps = p?.Traps ?? 0;
                if (mate.Coin == 0 && st.Has("TotalCoin")) mate.Coin = st.U("TotalCoin");
                if (mate.Traps == 0 && st.Has("TrapsBuilt")) mate.Traps = st.U("TrapsBuilt");
                lines.Add((x, mate));
            }
        // The test bots, from their server's report (entries named "Bot <hero>"; minions are "Player").
        var bots = new List<(Srv S, PostGame.Mate Mate)>();
        foreach (Srv s in m.Servers)
            foreach (MatchLog.Player p in s.Result?.Players ?? new List<MatchLog.Player>())
            {
                string hero = GameLaunch.BotHeroOf(p.Name);
                if (hero == null) continue;
                var info = GameData.Items.Values.FirstOrDefault(i => i.Kind == GameData.ItemKind.Hero && string.Equals(i.Name, hero, StringComparison.OrdinalIgnoreCase));
                MatchStats st = s.Result.StatsOf(p);
                // The game counts no damage for bots (MobDamageDealt stays 0): use the hook's own count of
                // the bot's hits (Dmg_<item>_m<mode>), which catches its weapon and abilities.
                if (st.U("MobDamageDealt") == 0)
                {
                    double dmg = st.Values.Where(kv => System.Text.RegularExpressions.Regex.IsMatch(kv.Key, @"^Dmg_.+_m\d+$")).Sum(kv => (double)kv.Value);
                    if (dmg > 0) st.Values["MobDamageDealt"] = dmg;
                }
                // A portrait for the results screens: the hero's own avatar where there is one, else crossed swords.
                string avatar = hero.ToLowerInvariant() switch
                {
                    "hogarth" => "Avatar_Standard_HogarthAxe", "gabriella" => "Avatar_Standard_SorceressWand",
                    "tundra" => "Avatar_Standard_TundraStaff", "zoey" => "Avatar_Premium_ZoeySpecial", _ => "Avatar_Standard_CrossSwords",
                };
                ulong avatarGuid = ProfileVanity.All.Values.FirstOrDefault(v => v.Type == "Avatar" && v.Name == avatar)?.Guid ?? 0;
                var mate = new PostGame.Mate { Name = "Bot " + hero, Hero = info?.Guid ?? 0, Level = 1, Stats = st, Coin = p.Coin, Traps = p.Traps, Avatar = avatarGuid };
                if (mate.Coin == 0 && st.Has("TotalCoin")) mate.Coin = st.U("TotalCoin");
                if (mate.Traps == 0 && st.Has("TrapsBuilt")) mate.Traps = st.U("TrapsBuilt");
                bots.Add((s, mate));
            }
        foreach (var (x, _) in lines)
        {
            Srv own = m.Servers.FirstOrDefault(s => s.Members.Contains(x));
            GameLaunch.MatesFor[x.JoinKey] = lines.Where(l => l.X != x).Select(l => new PostGame.Mate
            {
                Name = l.Mate.Name, GuildTag = l.Mate.GuildTag, GuildName = l.Mate.GuildName, Hero = l.Mate.Hero,
                Avatar = l.Mate.Avatar, Background = l.Mate.Background, Badge = l.Mate.Badge, Title = l.Mate.Title,
                Level = l.Mate.Level, Coin = l.Mate.Coin, Traps = l.Mate.Traps, Stats = l.Mate.Stats,
                SameTeam = l.X.Team == x.Team,
            }).Concat(bots.Select(b => new PostGame.Mate
            {
                Name = b.Mate.Name, Hero = b.Mate.Hero, Level = 1, Coin = b.Mate.Coin, Traps = b.Mate.Traps, Stats = b.Mate.Stats, Avatar = b.Mate.Avatar,
                SameTeam = b.S == own || m.Servers.Count == 1,
            })).ToList();
        }
        foreach (Srv s in m.Servers)
        {
            MatchLog r = s.Result;
            string result = r?.Result ?? "unknown";
            if (r == null && m.Sabotage && m.Servers.FirstOrDefault(o => o != s && o.Result != null)?.Result is MatchLog other)
                result = other.Result == "win" ? "loss" : other.Result == "loss" ? "win" : "unknown";
            foreach (Lobby.Member x in s.Members)
            {
                if (!m.Open.TryRemove(x.JoinKey, out _)) continue;
                Settled[x.JoinKey] = true;
                if (result == "unknown") { GameLaunch.Ended(x.JoinKey, "unknown"); continue; }
                MatchLog.Player p = r?.Find(x.Account?.Suid ?? 0, x.Account?.Name ?? "");
                if (r != null && p == null) Log.Warn($"Lobby {m.LobbyId}: no stats for {x.Account?.Name ?? "a player"} in the {s.Name}'s report");
                MatchStats stats = r != null ? r.StatsOf(p) : new MatchStats();
                uint coin = p?.Coin ?? 0, traps = p?.Traps ?? 0;
                if (coin == 0 && stats.Has("TotalCoin")) coin = stats.U("TotalCoin");
                if (traps == 0 && stats.Has("TrapsBuilt")) traps = stats.U("TrapsBuilt");
                try { GameLaunch.Ended(x.JoinKey, result, r?.RiftLeft ?? -1, r?.RiftStart ?? -1, r?.Seconds ?? 0, coin, traps, r?.WaveSeconds ?? 0, stats); }
                catch (Exception e) { Log.Error($"Lobby {m.LobbyId}: results for {x.Account?.Name}: {e.Message}"); }
            }
        }
    }

    // ---- Autotest: bot-only matches back to back (admin command "autotest <runs>"; the next Sabotage
    // or match launch runs them instead of sending the players in). Nobody has to start the game each
    // time: each run's result is logged, and its logs are kept in server\logs\autotest.
    public static int AutoTestRuns;
    public static volatile bool AutoTestStop;
    public static void StartAutoTest(Lobby l, List<Lobby.Member> members, string mapName, List<int> ports, int runs)
    {
        AutoTestStop = false;
        _ = Task.Run(async () =>
        {
            var lines = new List<string>();
            string dir = Path.Combine(AppContext.BaseDirectory, "logs", "autotest", DateTime.Now.ToString("yyyy-MM-dd_HHmm"));
            try { Directory.CreateDirectory(dir); } catch { }
            for (int i = 1; i <= runs && !AutoTestStop; i++)
            {
                var m = new Match { LobbyId = l.Id, Map = mapName, Sabotage = l.IsSabotage, AutoTest = true };
                if (l.IsSabotage)
                {
                    m.Servers.Add(NewSrv(l, ports[0], "team 1 server (bots)", new List<Lobby.Member>()));
                    m.Servers.Add(NewSrv(l, ports[1], "team 2 server (bots)", new List<Lobby.Member>()));
                }
                else m.Servers.Add(NewSrv(l, ports[0], "match server (bots)", new List<Lobby.Member>()));
                foreach (Srv s in m.Servers) ByPort[s.Port] = m;
                Log.Info($"Autotest {i}/{runs} on {mapName}: starting");
                try
                {
                    string w64 = Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64");
                    string hook0 = Path.Combine(w64, "omdu_hook_server.txt"); if (File.Exists(hook0)) File.Delete(hook0);   /* each run's own hook log */
                    foreach (string pat in new[] { "omdu_build_*.txt", "omdu_trail_*.txt" })   /* and its own builds and minion trails */
                        foreach (string f in Directory.GetFiles(w64, pat)) File.Delete(f);
                }
                catch { }
                var t0 = DateTime.Now;
                await Run(m);
                var parts = new List<string>();
                foreach (Srv s in m.Servers)
                {
                    MatchLog r = s.Result;
                    if (r == null) { parts.Add($"{s.Name}: no result"); continue; }
                    double traps = r.Players.Sum(p => p.Stats.Has("TrapKills") ? p.Stats.Values["TrapKills"] : 0);
                    double kills = r.Players.Sum(p => p.Stats.Has("MinionKills") ? p.Stats.Values["MinionKills"] : 0);
                    int waves = r.Game.Has("WaveCount") ? (int)r.Game.Values["WaveCount"] : -1;
                    parts.Add($"{s.Name}: {r.Result}, wave {waves}, rift {r.RiftLeft}/{r.RiftStart}, trap kills {traps}, kills {kills}");
                }
                string line = $"run {i}: {(int)(DateTime.Now - t0).TotalMinutes} min; " + string.Join("; ", parts);
                lines.Add(line);
                Log.Info("Autotest " + line);
                // the run's logs: the match logs and the hook's
                try
                {
                    foreach (Srv s in m.Servers) if (File.Exists(s.LogPath)) File.Copy(s.LogPath, Path.Combine(dir, $"run{i}_{Path.GetFileName(s.LogPath)}"), true);
                    string hook = Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64", "omdu_hook_server.txt");
                    if (File.Exists(hook)) File.Copy(hook, Path.Combine(dir, $"run{i}_omdu_hook_server.txt"), true);
                    foreach (string pat in new[] { "omdu_build_*.txt", "omdu_trail_*.txt" })
                        foreach (string f in Directory.GetFiles(Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64"), pat))
                            File.Copy(f, Path.Combine(dir, $"run{i}_{Path.GetFileName(f)}"), true);
                    File.WriteAllLines(Path.Combine(dir, "results.txt"), lines);
                }
                catch (Exception e) { Log.Warn($"Autotest: keeping the logs: {e.Message}"); }
                await Task.Delay(3000);
            }
            Log.Notice($"Autotest done ({lines.Count} run(s)); results in {dir}\\results.txt");
            foreach (string x in lines) Log.Notice("  " + x);
            Release(ports);
            foreach (Lobby.Member x in members) GameLaunch.Ended(x.JoinKey, "unknown");
        });
    }

    // Autotest straight from the server window: a lobby of one (the first account, its first owned hero
    // and deck; the bots take their tiers and guardians from it), nobody sent in.
    public static string AutoTestDirect(GameMap map, int runs)
    {
        Accounts.Account a = Accounts.All().FirstOrDefault();
        if (a == null) return "no account on this server yet";
        var l = new Lobby { Id = (ulong)(900000 + Environment.TickCount % 90000), GameType = eGameType.DirectSabotage, MapId = map.MapID };
        var mem = new Lobby.Member { Account = a, MemberId = 1, JoinKey = 424242, Team = 1, HeroSelected = true, Ready = true };
        Accounts.With(a, () =>
        {
            mem.HeroGuid = Progression.Heroes.Values.Select(h => h.Guid).FirstOrDefault(g => PlayerState.Current.Owned.ContainsKey(g));
            mem.DeckId = Decks.FirstId();
            return 0;
        });
        if (mem.HeroGuid == 0) return "the first account owns no hero";
        lock (l.Members) l.Members.Add(mem);
        string e = Reserve(l, out List<int> ports);
        if (e != null) return e;
        e = GameLaunch.Prepare(l);
        if (e != null) { Release(ports); return e; }
        Log.Info($"Autotest: {runs} run(s) on {map.MapName} from the server window");
        StartAutoTest(l, new List<Lobby.Member>(), map.MapName, ports, runs);
        return null;
    }

    // Match servers go when this server goes, however it ends (its window closed, a crash): their
    // launchers are put in a job that Windows closes with this process, and each launcher already
    // takes its match server with it. One left running kept its port and log open (a later match
    // moved to 7778 and its results were lost).
    static IntPtr _job;
    static void KillWithServer(Process p)
    {
        if (!OperatingSystem.IsWindows() || p == null) return;
        try
        {
            if (_job == IntPtr.Zero)
            {
                _job = CreateJobObjectW(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = 0x2000;   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                int len = System.Runtime.InteropServices.Marshal.SizeOf(info);
                IntPtr ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(len);
                System.Runtime.InteropServices.Marshal.StructureToPtr(info, ptr, false);
                SetInformationJobObject(_job, 9, ptr, (uint)len);   // JobObjectExtendedLimitInformation
                System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr);
            }
            if (!AssignProcessToJobObject(_job, p.Handle)) Log.Warn("Match server: could not tie it to this server (it may stay open if the server window is closed)");
        }
        catch (Exception e) { Log.Warn($"Match server: could not tie it to this server: {e.Message}"); }
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr CreateJobObjectW(IntPtr attr, string name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION { public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }

    // A player's launcher says their game has closed. Returns false when the key is not from a
    // dedicated match (the normal report handling applies then).
    public static bool PlayerGameClosed(int joinKey)
    {
        if (Settled.TryRemove(joinKey, out _)) { ByKey.TryRemove(joinKey, out _); return true; }   // results already given
        if (!ByKey.TryRemove(joinKey, out Match m)) return false;
        if (m.Open.TryRemove(joinKey, out _))
        {
            // Closed before the match ended: they left. Whatever their game reported is not used.
            Log.Info($"Lobby {m.LobbyId}: a player's game closed before the match ended (join key {joinKey}); no result for them");
            GameLaunch.Ended(joinKey, "unknown");
        }
        return true;
    }

    static void Stop(Match m)
    {
        m.Over = true;
        foreach (Srv s in m.Servers)
        {
            try { if (s.Proc != null && !s.Proc.HasExited) { s.Proc.Kill(entireProcessTree: true); Log.Info($"Lobby {m.LobbyId}: closed the {s.Name}"); } }
            catch (Exception e) { Log.Warn($"Lobby {m.LobbyId}: closing the {s.Name}: {e.Message}"); }
        }
        foreach (Lobby.Member x in m.Members) if (!Settled.ContainsKey(x.JoinKey)) ByKey.TryRemove(x.JoinKey, out _);
        Release(m.Ports);
    }

    // On server shutdown.
    public static void StopAll()
    {
        foreach (Match m in ByPort.Values.Where(x => x != null).Distinct().ToList()) Stop(m);
    }

    // Whether a program on this PC listens on this port (the game's net driver is TCP).
    static bool PortOpen(int port)
    {
        try
        {
            var p = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();
            return p.GetActiveTcpListeners().Any(e => e.Port == port) || p.GetActiveUdpListeners().Any(e => e.Port == port);
        }
        catch { return false; }
    }

    static string ReadLog(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var rd = new StreamReader(f);
            return rd.ReadToEnd();
        }
        catch { return ""; }
    }

    // Where a player reaches the match server (on this PC): see Net.ServerAddressFor. Players on
    // this PC join at 127.0.0.1 (omdu_launch.txt says "join", so SpitfireOMDU.exe doesn't host it).
    static uint AddressFor(Session s) => Net.ServerAddressFor(s);
}
