// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Dedicated matches (config DedicatedMatches): instead of the party leader's game hosting the match,
// this server starts a game server for it (SpitfireGame.exe in server mode, through
// SpitfireOMDU.exe -omdudedicated, on this PC) and every player, the leader included, joins it.
// The results come from that game server's own log, so a player's game can't change them; what a
// player's launcher reports only says that their game has closed.
//
// Matches start one at a time (each reads the shared match settings when it starts) and run side
// by side once started, each on its own port.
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
    public static bool For(Lobby l) => ServerConfig.Current.DedicatedMatches && !l.IsSabotage;

    sealed class Match
    {
        public ulong LobbyId;
        public string Map = "";
        public int Port;
        public string LogPath = "";
        public List<Lobby.Member> Members = new();
        public readonly ConcurrentDictionary<int, bool> Open = new();   // join keys not settled yet
        public Process Proc;
        public volatile bool Over;
    }

    static readonly ConcurrentDictionary<int, Match> ByKey = new();     // every join key of a running match
    static readonly ConcurrentDictionary<int, Match> ByPort = new();
    static readonly ConcurrentDictionary<int, bool> Settled = new();    // keys whose result came from the server
    static readonly SemaphoreSlim StartGate = new(1, 1);

    static string LogDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "My Games", "Orcs Must Die Unchained", "SpitfireGame", "Logs");

    // A free port, or an error when MaxDedicatedMatches are already running.
    public static string Reserve(out int port)
    {
        var cfg = ServerConfig.Current;
        for (int i = 0; i < Math.Max(1, cfg.MaxDedicatedMatches); i++)
        {
            port = (int)cfg.DedicatedPort + i;
            if (PortOpen(port)) continue;   // something else uses it (a match hosted the old way)
            if (ByPort.TryAdd(port, null)) return null;
        }
        port = 0;
        return $"the server is already running {cfg.MaxDedicatedMatches} match(es); try again when one has ended";
    }

    public static void Release(int port) => ByPort.TryRemove(port, out _);

    // The game server's command line (after SpitfireGame.exe).
    public static string ServerArgs(string mapName, int players, int port, ulong lobbyId) =>
        $"server {mapName}?PlayerReadyCount={Math.Max(1, players)} -seekfreeloadingpcconsole -port={port} -log=OMDUMatch_{lobbyId}.log";

    // Starts the match's game server and, once it is ready, sends every player to it. Runs in the
    // background; on failure the players are returned to the Dashboard.
    public static void Start(Lobby l, List<Lobby.Member> members, string mapName, int port)
    {
        var m = new Match { LobbyId = l.Id, Map = mapName, Port = port, Members = members.ToList(),
                            LogPath = Path.Combine(LogDir, $"OMDUMatch_{l.Id}.log") };
        ByPort[port] = m;
        foreach (Lobby.Member x in members) { ByKey[x.JoinKey] = m; m.Open[x.JoinKey] = true; }
        _ = Task.Run(() => Run(l, m));
    }

    static async Task Run(Lobby l, Match m)
    {
        string launcher = Path.Combine(GameLaunch.MatchRoot, "Binaries", "Win64", "SpitfireOMDU.exe");
        bool ready = false;
        await StartGate.WaitAsync();
        try
        {
            if (!File.Exists(launcher)) throw new FileNotFoundException($"{launcher} not found (run Install.bat)");
            try { if (File.Exists(m.LogPath)) File.Delete(m.LogPath); } catch { }
            var psi = new ProcessStartInfo(launcher, (ServerConfig.Current.DedicatedShowConsole ? "-omdudedicatedshow " : "-omdudedicated ") + ServerArgs(m.Map, m.Members.Count, m.Port, m.LobbyId))
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(launcher),
            };
            Log.Info($"Lobby {m.LobbyId}: starting the match server on port {m.Port}: {psi.Arguments}");
            m.Proc = Process.Start(psi);
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(15, ServerConfig.Current.DedicatedStartSeconds));
            while (DateTime.UtcNow < deadline && !m.Proc.HasExited)
            {
                await Task.Delay(500);
                // Ready once its network port is open (the log is written in 4 KB blocks, so its
                // "ready" line can show up much later).
                if (PortOpen(m.Port) || ReadLog(m.LogPath).Contains("Initializing Game Engine Completed"))
                {
                    await Task.Delay(1500);   // let it finish setting up
                    ready = !m.Proc.HasExited;
                    break;
                }
            }
        }
        catch (Exception e) { Log.Error($"Lobby {m.LobbyId}: could not start the match server: {e.Message}"); }
        finally { StartGate.Release(); }

        if (!ready)
        {
            Log.Error($"Lobby {m.LobbyId}: the match server did not come up" + (m.Proc?.HasExited == true ? $" (it exited, code {m.Proc.ExitCode})" : "") + $"; see {m.LogPath}");
            Stop(m);
            SettleRest(m, null);
            return;
        }

        Log.Info($"Lobby {m.LobbyId}: match server ready on port {m.Port}, sending {m.Members.Count} player(s) to it");
        foreach (Lobby.Member x in m.Members)
        {
            uint ip = AddressFor(x.Session);
            var start = new DataStartGame
            {
                TargetIP = ip, Port = (uint)m.Port, PlayerJoinKey = x.JoinKey,
                GameStateID = Guid.NewGuid(), AdditionaGameLaunchParams = "",
            };
            _ = x.Session.Connection.Send(Reply.Push(x.Session, start));
            Log.Info($"Lobby {m.LobbyId}: {x.Account?.Name ?? "player"} joins at {new IPAddress(ip)}:{m.Port}");
        }

        // Watch the log for the end of the match; give up after DedicatedMaxMinutes.
        var end = DateTime.UtcNow.AddMinutes(Math.Max(5, ServerConfig.Current.DedicatedMaxMinutes));
        MatchLog result = null;
        while (!m.Over && DateTime.UtcNow < end)
        {
            await Task.Delay(1000);
            if (m.Proc.HasExited && !MatchLog.HasEndStats(ReadLog(m.LogPath))) break;
            string text = ReadLog(m.LogPath);
            if (MatchLog.HasEndStats(text)) { result = MatchLog.Parse(text); break; }
            if (m.Open.IsEmpty) { Log.Info($"Lobby {m.LobbyId}: every player has left; closing the match server"); break; }
        }
        if (result != null)
        {
            Log.Info($"Lobby {m.LobbyId}: match over ({result.Result}, rift points {result.RiftLeft}/{result.RiftStart}, " +
                     $"{result.Players.Count} player object(s) in the server's report)");
            SettleRest(m, result);
            // The hook closes the game server a few seconds after the stats; make sure.
            for (int i = 0; i < 30 && !m.Proc.HasExited; i++) await Task.Delay(1000);
        }
        else
        {
            if (!m.Over && DateTime.UtcNow >= end) Log.Warn($"Lobby {m.LobbyId}: the match ran over {ServerConfig.Current.DedicatedMaxMinutes} minutes; closing it");
            else if (m.Proc.HasExited) Log.Warn($"Lobby {m.LobbyId}: the match server exited before the match ended (code {m.Proc.ExitCode})");
            SettleRest(m, null);
        }
        Stop(m);
    }

    // Every player still waiting gets their result: from the server's report, or nothing (no
    // report: the server failed or the match never ended).
    static void SettleRest(Match m, MatchLog r)
    {
        foreach (Lobby.Member x in m.Members)
        {
            if (!m.Open.TryRemove(x.JoinKey, out _)) continue;
            Settled[x.JoinKey] = true;
            if (r == null) { GameLaunch.Ended(x.JoinKey, "unknown"); continue; }
            MatchLog.Player p = r.Find(x.Account?.Suid ?? 0, x.Account?.Name ?? "");
            if (p == null) Log.Warn($"Lobby {m.LobbyId}: no stats for {x.Account?.Name ?? "a player"} in the server's report");
            MatchStats stats = r.StatsOf(p);
            uint coin = p?.Coin ?? 0, traps = p?.Traps ?? 0;
            if (coin == 0 && stats.Has("TotalCoin")) coin = stats.U("TotalCoin");
            if (traps == 0 && stats.Has("TrapsBuilt")) traps = stats.U("TrapsBuilt");
            try { GameLaunch.Ended(x.JoinKey, r.Result, r.RiftLeft, r.RiftStart, r.Seconds, coin, traps, r.WaveSeconds, stats); }
            catch (Exception e) { Log.Error($"Lobby {m.LobbyId}: results for {x.Account?.Name}: {e.Message}"); }
        }
    }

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
        try { if (m.Proc != null && !m.Proc.HasExited) { m.Proc.Kill(entireProcessTree: true); Log.Info($"Lobby {m.LobbyId}: closed the match server"); } }
        catch (Exception e) { Log.Warn($"Lobby {m.LobbyId}: closing the match server: {e.Message}"); }
        foreach (Lobby.Member x in m.Members) if (!Settled.ContainsKey(x.JoinKey)) ByKey.TryRemove(x.JoinKey, out _);
        ByPort.TryRemove(m.Port, out _);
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
