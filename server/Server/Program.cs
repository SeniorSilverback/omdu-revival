// OMDU Dashboard server emulator - entry point.
// Listens for the Dashboard on TCP 2302 and answers the "server status" check on HTTP 8302.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace OMDU.Server;

public static class Program
{
    public const int GamePort = 2302;
    public const int StatusPort = 8302;

    // Where the server accepts Dashboards: 127.0.0.1 = only this PC (default); 0.0.0.0 = also
    // friends (over Tailscale or the local network). Set ListenAddress in config.json.
    private static IPAddress ListenAddress() =>
        IPAddress.TryParse(ServerConfig.Current.ListenAddress, out IPAddress a) ? a : IPAddress.Loopback;

    public static async Task Main(string[] args)
    {
        Console.Title = $"OMDU Dashboard Server {BuildInfo.Version}";
        Log.Init(Path.Combine(AppContext.BaseDirectory, "logs"));
        Log.Info($"OMDU Dashboard server emulator {BuildInfo.Version} starting");
        // Close any match servers still running when this server is closed.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dedicated.StopAll();

        string keyPath = Path.Combine(AppContext.BaseDirectory, "keys", "omdu_server_private.pem");
        if (!File.Exists(keyPath))
        {
            Log.Error($"Private key not found: {keyPath}");
            return;
        }
        Crypto.LoadPrivateKey(File.ReadAllText(keyPath));
        ServerConfig.Load(Path.Combine(AppContext.BaseDirectory, "config.json"));
        PlayerState.Load(Path.Combine(AppContext.BaseDirectory, "player.json"));
        Guilds.Load(Path.Combine(AppContext.BaseDirectory, "guilds.json"));
        Accounts.Load(Path.Combine(AppContext.BaseDirectory, "accounts.json"));
        if (ServerConfig.Current.SkipPrologue) Handlers.SkipPrologue();
        GameData.Load();
        Chaos.Load();
        Progression.Load();
        Progression.InitHeroes();
        Consumables.Load();
        Consumables.Init(freshAccount: PlayerState.Current.StarterPending);
        if (PlayerState.Current.StarterPending)
        {
            Progression.GrantStarterSet();
            PlayerState.Mutate(p => p.StarterPending = false);
        }
        Decks.Load(Path.Combine(AppContext.BaseDirectory, "decks.json"));

        // Open both ports up front, so a blocked port is reported instead of failing silently.
        TcpListener status, listener;
        try { status = new TcpListener(ListenAddress(), StatusPort); status.Start(); }
        catch (Exception e) { Fail($"Could not open the status port {StatusPort}: {e.Message}"); return; }
        try { listener = new TcpListener(ListenAddress(), GamePort); listener.Start(); }
        catch (Exception e) { Fail($"Could not open the game port {GamePort}: {e.Message}"); return; }

        _ = Task.Run(() => RunStatusServer(status));
        Commands.Start();
        Log.Info($"Waiting for the Dashboard on 127.0.0.1:{GamePort} (status page on http://127.0.0.1:{StatusPort}/)");

        while (true)
        {
            TcpClient client = await listener.AcceptTcpClientAsync();
            if (Refused(client) is string why)
            {
                Log.Warn($"Connection from {(client.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address} refused: {why}");
                client.Close();
                continue;
            }
            var conn = new Connection(client);
            lock (Conns) Conns.Add(conn);
            _ = Task.Run(async () => { try { await conn.RunAsync(); } finally { lock (Conns) Conns.Remove(conn); } });
        }
    }

    private static readonly HashSet<Connection> Conns = new();

    // Banned IPs, and the limits on connections (per IP; this PC has none).
    private static string Refused(TcpClient c)
    {
        var ip = Net.V4((c.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address);
        if (ip == null) return "no address";
        if (Accounts.IsIpBanned(ip)) return "IP banned";
        var lim = ServerConfig.Current.Limits;
        lock (Conns)
        {
            if (Conns.Count >= lim.MaxConnections) return $"server full ({lim.MaxConnections} connections)";
            if (!System.Net.IPAddress.IsLoopback(ip) && Conns.Count(x => ip.Equals(Net.V4(x.RemoteAddress))) >= lim.MaxConnectionsPerIp)
                return $"more than {lim.MaxConnectionsPerIp} connections from one IP";
        }
        return null;
    }

    // The Dashboard fetches ServerStatusURL and only continues if the body is exactly "ONLINE".
    private static void Fail(string text)
    {
        Log.Error(text);
        Log.Error("Is another program using it, or has Windows reserved it? Check with:");
        Log.Error("  netsh interface ipv4 show excludedportrange protocol=tcp");
        Console.WriteLine("Press Enter to close.");
        Console.ReadLine();
    }

    private static async Task RunStatusServer(TcpListener listener)
    {
        while (true)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(); }
            catch (Exception e) { Log.Error("Status server stopped: " + e.Message); return; }
            _ = Task.Run(() => HandleStatus(c));   // one at a time would let one silent caller block everyone
        }
    }

    private static readonly byte[] StatusBody = Encoding.ASCII.GetBytes("ONLINE");
    private static readonly byte[] StatusHead = Encoding.ASCII.GetBytes(
        $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {StatusBody.Length}\r\nConnection: close\r\n\r\n");

    private static async Task HandleStatus(TcpClient c)
    {
        using (c)
        try
        {
            System.Net.IPAddress from = Net.V4((c.Client.RemoteEndPoint as System.Net.IPEndPoint)?.Address);
            NetworkStream s = c.GetStream();
            // Party reports can be long: read until the end of the request headers (max 64 KB, 5 s).
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
            byte[] buf = new byte[262144];
            int n = 0;
            while (n < buf.Length)
            {
                int got = await s.ReadAsync(buf.AsMemory(n), cts.Token);
                if (got <= 0) break;
                n += got;
                if (Encoding.ASCII.GetString(buf, Math.Max(0, n - got - 3), got + Math.Min(3, n - got)).Contains("\r\n\r\n")) break;
            }
            string request = Encoding.ASCII.GetString(buf, 0, n);
            // SpitfireOMDU.exe reports the end of a match with
            // GET /game-ended?key=<join key>&result=win|loss|unknown, and the end of an offline
            // (prologue/tutorial) game with GET /offline-ended?result=...
            var m = System.Text.RegularExpressions.Regex.Match(request, @"^GET /game-ended\?key=(-?\d+)(?:&result=(\w+))?(?:&rift=(-?\d+)&riftmax=(-?\d+)&secs=(\d+))?(?:&coin=(\d+)&traps=(\d+))?(?:&wavesecs=(\d+))?(?:&stats=([A-Za-z0-9_:.,\-]*))?(?:&players=([A-Za-z0-9_:.,\-~;%]*))?");
            var off = System.Text.RegularExpressions.Regex.Match(request, @"^GET /offline-ended\?result=(\w+)");
            if (m.Success)
            {
                int key = int.Parse(m.Groups[1].Value);
                // Only the PC of the player this match belongs to may report it.
                if (GameLaunch.ReporterOf(key) is System.Net.IPAddress owner && !owner.Equals(from))
                {
                    Log.Warn($"Game {key}: report from {from}, but the player's game runs at {owner}; ignored");
                }
                else
                {
                    string result = m.Groups[2].Success ? m.Groups[2].Value : "unknown";
                    int rift = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : -1;
                    int riftMax = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : -1;
                    uint secs = m.Groups[5].Success ? uint.Parse(m.Groups[5].Value) : 0;
                    uint coin = m.Groups[6].Success ? uint.Parse(m.Groups[6].Value) : 0;
                    uint traps = m.Groups[7].Success ? uint.Parse(m.Groups[7].Value) : 0;
                    uint waveSecs = m.Groups[8].Success ? uint.Parse(m.Groups[8].Value) : 0;
                    var stats = MatchStats.Parse(m.Groups[9].Success ? m.Groups[9].Value : "");
                    string players = m.Groups[10].Success ? m.Groups[10].Value : "";
                    // Dedicated matches: the result comes from the match server; a player's report only
                    // says their game has closed.
                    if (Dedicated.PlayerGameClosed(key)) Log.Info($"Game {key}: the player's game has closed (dedicated match; their report is not used)");
                    else _ = Task.Run(() => GameLaunch.Ended(key, result, rift, riftMax, secs, coin, traps, waveSecs, stats, players));
                }
            }
            else if (off.Success)
            {
                Handlers.SetOfflineResult(from, off.Groups[1].Value);
                Log.Info($"Offline game result from the game log ({from}): {off.Groups[1].Value}");
            }
            await s.WriteAsync(StatusHead, cts.Token);
            await s.WriteAsync(StatusBody, cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Log.Warn("Status server: " + e.Message); }
    }
}
