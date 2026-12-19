// Finds the Orcs Must Die! Unchained install, and loads the Dashboard's own Assembly-CSharp.dll and
// protobuf-net.dll from it at runtime. The server is built against those two files but does not ship
// them: the message definitions (namespace NetworkProtocols) come from the player's own copy.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;

namespace OMDU.Server;

public static class GameLocator
{
    private const string GameFolder = "OrcsMustDieUnchained";
    private const string DataSubPath = @"Dashboard\Bin\SpitfireDashboard_Data";

    // Hooked up before Main runs, so the first use of a NetworkProtocols type finds the game's DLL.
    [ModuleInitializer]
    internal static void Init()
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            if (name.Name is not ("Assembly-CSharp" or "protobuf-net" or "UnityEngine")) return null;
            string data = DashboardData();
            string file = data == null ? null : Path.Combine(data, "Managed", name.Name + ".dll");
            if (file != null && File.Exists(file)) return ctx.LoadFromAssemblyPath(file);
            // Development builds keep copies next to the server.
            string local = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
            if (File.Exists(local)) return ctx.LoadFromAssemblyPath(local);
            Console.Error.WriteLine($"Could not find {name.Name}.dll from the game. Set DashboardDataPath in config.json " +
                                    "to the game's Dashboard\\Bin\\SpitfireDashboard_Data folder.");
            return null;
        };
    }

    // The configured path if it exists, else whatever we can find.
    public static string DashboardData()
    {
        string configured = ServerConfig.Current?.DashboardDataPath;
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;
        configured = ReadConfiguredPath();
        if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;
        return Find();
    }

    // Before the config is loaded (the loader can run first): peek at config.json.
    private static string ReadConfiguredPath()
    {
        try
        {
            string cfg = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!File.Exists(cfg)) return null;
            var m = Regex.Match(File.ReadAllText(cfg), "\"DashboardDataPath\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : null;
        }
        catch { return null; }
    }

    // Looks in every Steam library for the game. Returns its SpitfireDashboard_Data folder or null.
    public static string Find()
    {
        foreach (string lib in SteamLibraries())
        {
            string data = Path.Combine(lib, "steamapps", "common", GameFolder, DataSubPath);
            if (Directory.Exists(data)) return data;
        }
        return null;
    }

    private static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (hive, key, value) in new[]
            {
                (Microsoft.Win32.Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath"),
            })
            {
                try { if (hive.OpenSubKey(key)?.GetValue(value) is string p && p != "") roots.Add(p.Replace('/', '\\')); }
                catch { }
            }
        }
        roots.Add(@"C:\Program Files (x86)\Steam");
        var libs = new List<string>();
        foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            libs.Add(root);
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s*\"([^\"]+)\""))
                libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
        }
        return libs.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
