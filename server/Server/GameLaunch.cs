// Turns a ready lobby into a local game:
//  * the loadout goes into SpitfireGame\Config\DefaultCharacterData.ini as [RCharacterData_<guid>],
//    the per-player loadout feature built into the game (the URL's ?PlayerGUID= picks the section)
//  * difficulty goes into DefaultGame.ini ([SpitfireGame.RGameReplicationInfo] DefaultOffline*)
//  * the map URL goes into Binaries\omdu_launch.txt for SpitfireOMDU.exe, which swaps it in for
//    the "<ip>:<port>?PlayerGUID=..." address the Dashboard starts the game with
// The ini layout follows what Project Rechained writes (keys, item strings, slot order).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NetworkProtocols;

namespace OMDU.Server;

public static class GameLaunch
{
    private const string PlayerGuid = "OMDU";
    private const string ReplicationSection = "SpitfireGame.RGameReplicationInfo";

    // Deck slot layout of the PvE deck template (RProtoDeckPvE): gear 0-1, guardians 2-3,
    // traps 4-10, traits 11-14, consumables 15-16.
    private const int TraitSlotStart = 11;

    // The install the Dashboard runs from (where SpitfireOMDU.exe and omdu_launch.txt live).
    public static string GameRoot =>
        Path.GetFullPath(Path.Combine(ServerConfig.Current.DashboardDataPath, "..", "..", ".."));

    // The install that runs matches (gets the loadout and is started by SpitfireOMDU.exe).
    public static string MatchRoot =>
        string.IsNullOrWhiteSpace(ServerConfig.Current.MatchGameRoot) ? GameRoot : ServerConfig.Current.MatchGameRoot;

    private static readonly ConcurrentDictionary<int, Session> Running = new();
    // A player's Dashboard logged in again during the match: its results go to the new one.
    public static void Rebind(Session old, Session now)
    {
        if (old == null) return;
        foreach (var kv in Running) if (kv.Value == old) Running[kv.Key] = now;
    }
    // The IP each match's player plays from: only that PC's launcher may report the match.
    private static readonly ConcurrentDictionary<int, System.Net.IPAddress> Reporters = new();
    public static System.Net.IPAddress ReporterOf(int joinKey) => Reporters.TryGetValue(joinKey, out var ip) ? ip : null;

    public static void Expect(int joinKey, Session s, Lobby l, Lobby.Member m, List<Lobby.Member> party = null)
    {
        if (party != null && party.Count > 1 && !Dedicated.For(l))
        {
            Party pt = PartyOf(party);
            if (l.IsSabotage && !pt.Sabotage)
            {
                pt.Sabotage = true;
                foreach (Lobby.Member x in party) pt.MmrBefore[x.JoinKey] = Sabotage.MmrOf(x.Account);
            }
            Parties[joinKey] = pt;
        }
        if (l.IsSabotage) SabotageMatches[joinKey] = (m.Team, OpponentsOf(l, m, party));
        Running[joinKey] = s;
        if (Net.V4(s.Connection.RemoteAddress) is System.Net.IPAddress ip) Reporters[joinKey] = ip;
        Matches[joinKey] = (l.MapId, m.HeroGuid);
        MatchPlayers[joinKey] = Challenges.PartySize(party?.Count(x => x.Account != null) ?? 1);
        if (m.Account != null) MatchAccounts[joinKey] = m.Account;
        if (l.KeystoneId != 0 && (party ?? new List<Lobby.Member> { m }).FirstOrDefault()?.Account is Accounts.Account owner)
        {
            Chaos.Key key = Accounts.With(owner, () => Chaos.Find(l.KeystoneId));
            if (key != null)
                Chaos.Runs[joinKey] = new Chaos.Run
                {
                    OwnerSuid = owner.Suid, KeyId = key.Id, Bucket = key.Bucket, Level = key.Level, IsOwner = m.Account?.Suid == owner.Suid,
                    Attempt = $"{owner.Suid}:{key.Id}:{key.Level}:{key.LivesRemaining}:{l.Id}", Before = Accounts.With(owner, () => Chaos.Packet(key)),
                };
        }
    }

    // Sabotage: the player's team and the other team's average rating at the start (no other
    // team, as when testing alone: the player's own rating, an even match).
    private static readonly ConcurrentDictionary<int, (uint Team, double Opponents)> SabotageMatches = new();
    private static double OpponentsOf(Lobby l, Lobby.Member m, List<Lobby.Member> party)
    {
        var others = (party ?? new List<Lobby.Member> { m }).Where(x => x.Team != m.Team).ToList();
        return others.Count > 0 ? others.Average(x => Sabotage.MmrOf(x.Account)) : Sabotage.MmrOf(m.Account);
    }

    // Map and hero of each launched match, for the results.
    private static readonly ConcurrentDictionary<int, (ulong Map, ulong Hero)> Matches = new();
    // How many players were in each match (the leaderboards keep solo, 2 and 3 player bests apart).
    private static readonly ConcurrentDictionary<int, uint> MatchPlayers = new();
    private static readonly ConcurrentDictionary<int, Accounts.Account> MatchAccounts = new();

    private static readonly ConcurrentDictionary<int, Party> PartyByHost = new();
    private static Party PartyOf(List<Lobby.Member> members) =>
        PartyByHost.GetOrAdd(members[0].JoinKey, _ => new Party { Members = members.ToList() });

    // The players of one party match: the host first. Friends' results wait for the host's report.
    private sealed class Share { public MatchStats Stats; public string Result; public int RiftLeft, RiftStart; public uint Seconds, WaveSeconds; }
    private sealed class Party
    {
        public List<Lobby.Member> Members;
        public bool Sabotage;                                    // two teams; the host's result is its own team's
        public readonly Dictionary<int, double> MmrBefore = new();   // Sabotage: each player's rating at the start
        public readonly ConcurrentDictionary<int, Share> Shares = new();
        public readonly System.Threading.ManualResetEventSlim HostReported = new(false);
    }
    private static readonly ConcurrentDictionary<int, Party> Parties = new();

    // "S<account>~Kills:1,...;N<name>~...;" from the host's launcher.
    private static Dictionary<string, MatchStats> ParsePlayers(string players)
    {
        var d = new Dictionary<string, MatchStats>(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in (players ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int t = entry.IndexOf('~');
            if (t <= 1) continue;
            d[Uri.UnescapeDataString(entry[..t])] = MatchStats.Parse(entry[(t + 1)..]);
        }
        return d;
    }

    private static MatchStats StatsFor(Dictionary<string, MatchStats> byPlayer, Lobby.Member m)
    {
        if (m.Account == null) return null;
        if (byPlayer.TryGetValue("S" + m.Account.Suid, out MatchStats s)) return s;
        if (byPlayer.TryGetValue("N" + m.Account.Name, out s)) return s;
        return null;
    }

    // Survival stars, as the game counts them (RGameReplicationInfo.GetSurvivalStarRating):
    // one per rift-point threshold reached (any left, 40%, 75%, 100%) plus one for finishing
    // within par time. The game times par from the first wave; the log only has the total
    // game time, so a run that only just beats par can miss the time star here.
    public static readonly uint[] EndlessStarWaves = { 5, 10, 15, 20, 25 };
    public static uint EndlessStars(uint wavesCleared) => (uint)EndlessStarWaves.Count(w => wavesCleared >= w);

    public static uint SurvivalStars(int riftLeft, int riftStart, uint seconds, ulong parSeconds)
    {
        if (riftLeft <= 0 || riftStart <= 0) return 0;
        double frac = (double)riftLeft / riftStart;
        uint stars = 1;
        foreach (double t in new[] { 0.40, 0.75, 1.0 }) if (frac >= t) stars++;
        if (parSeconds > 0 && seconds <= parSeconds) stars++;
        return stars;
    }

    // ---------------------------------------------------------------- prepare

    // The team size a game server expects (each player's starting coin is the map's coin shared by
    // it), read from DefaultGame.ini when the server starts. Dedicated Sabotage sets it per team.
    public static void SetPlayerCount(int n) =>
        Ini.SetKeys(Path.Combine(MatchRoot, "SpitfireGame", "Config", "DefaultGame.ini"), ReplicationSection,
                    new Dictionary<string, string> { ["PlayerCountOverride"] = n.ToString() });

    // Loadout lines whose items the hook loads at map start (see Prepare).
    private static readonly string[] PreloadKeys = { "PlaceableGuardians=", "Consumables=", "EquippableInventory=" };

    public const int SabotageSecondPort = 7787;

    // Test bots for the next matches (admin command "bots <yours> [theirs]"): bots on the leader's
    // team, and on the other Sabotage team. BotIds are the bot characters written for the last launch
    // (yours first).
    public static int TestBots, TestBotsTheirs;
    // The game's bot skill ([SpitfireGame.RServerManager] BotDifficulty; the game picks its
    // RBotDifficultySettings by it). Unset in the game's own config, so 0; DK's OMDUWorld ran bots at 1.
    public static int BotDifficulty = 1;
    // The game shows a bot's name through its text file: the bot's player name is read as a section
    // of SpitfireGame.int and its MenuName shown (a plain name shows as "?INT?SpitfireGame.<name>.MenuName?").
    // The hero's own pawn section has it: [PawnWeapon_Hogarth.Pawn_Hogarth] MenuName=Hogarth.
    public static readonly Dictionary<string, string> BotNameSections = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Bionka"] = "PawnWeapon_Bionka.Pawn_Bionka", ["Blackpaw"] = "PawnWeapon_Blackpaw.Pawn_blackpaw",
        ["Bloodspike"] = "PawnWeapon_Bloodspike.Pawn_Bloodspike", ["Brass"] = "PawnWeapon_Brass.Pawn_Brass",
        ["Cygnus"] = "PawnWeapon_Cygnus.Pawn_Cygnus", ["Deadeye"] = "PawnWeapon_Deadeye.Pawn_Deadeye",
        ["Dobbin"] = "PawnWeapon_Dobbin.Pawn_Dobbin", ["Hogarth"] = "PawnWeapon_Hogarth.Pawn_Hogarth",
        ["Yi-Lin"] = "PawnWeapon_HookSword.Pawn_Hooksword", ["Ivy"] = "PawnWeapon_Ivy.Pawn_Ivy",
        ["Midnight"] = "PawnWeapon_Midnight.Pawn_midnight", ["Oziel"] = "PawnWeapon_Oziel.Pawn_Oziel",
        ["Smolder"] = "PawnWeapon_Smolder.Pawn_Smolder", ["Gabriella"] = "PawnWeapon_Sorceress.Pawn_Sorceress",
        ["Stinkeye"] = "PawnWeapon_Stinkeye.Pawn_Stinkeye", ["Temper"] = "PawnWeapon_Temper.Pawn_Temper",
        ["Tundra"] = "PawnWeapon_Tundra.Pawn_Tundra", ["Maximilian"] = "PawnWeapon_Warmage.Pawn_Warmage",
        ["Zoey"] = "PawnWeapon_Zoey.Pawn_Zoey",
    };
    public static string BotPlayerName(string hero) => BotNameSections.TryGetValue(hero, out string sec) ? sec : $"Bot {hero}";
    // The hero of a bot's player name, or null if it isn't a bot.
    public static string BotHeroOf(string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var (hero, sec) in BotNameSections) if (string.Equals(sec, name, StringComparison.OrdinalIgnoreCase)) return hero;
        return name.StartsWith("Bot ", StringComparison.Ordinal) ? name.Substring(4) : null;
    }
    // Heroes with bot behaviours in the game (Oziel is "Ancestor", Zoey "Apprentice", Maximilian "Warmage").
    static readonly string[] BotHeroes = { "Oziel", "Zoey", "Bionka", "Blackpaw", "Hogarth", "Ivy", "Smolder", "Maximilian" };
    private static readonly List<string> BotIds = new();

    // Which bots a game server spawns: written to DefaultGame.ini just before that server starts
    // (match servers start one at a time). Returns how many.
    public static int OtherTeamBots(bool leadersTeam) => Math.Min(leadersTeam ? TestBotsTheirs : TestBots, Math.Max(0, BotIds.Count - (leadersTeam ? TestBots : 0)));

    public static int SetServerBots(bool leadersTeam)
    {
        var ids = leadersTeam ? BotIds.Take(TestBots) : BotIds.Skip(TestBots).Take(TestBotsTheirs);
        var lines = ids.Select(id => ".DebugBotPlayerIDs=" + id).ToList();
        Ini.ReplaceSection(Path.Combine(MatchRoot, "SpitfireGame", "Config", "DefaultGame.ini"), "SpitfireGame.RGameState", lines);
        return lines.Count;
    }

    public static string Prepare(Lobby l)
    {
        string config = Path.Combine(MatchRoot, "SpitfireGame", "Config");
        string matchExe = Path.Combine(MatchRoot, "Binaries", "Win64", "SpitfireGame.exe");
        string binaries = Path.Combine(GameRoot, "Binaries");
        if (!Directory.Exists(binaries))
            return $"game folder not found at {GameRoot} (check DashboardDataPath in config.json)";
        if (!Directory.Exists(config) || !File.Exists(matchExe))
            return $"match game not found at {MatchRoot} (check MatchGameRoot in config.json)";

        GameMap map = GameData.FindMap(l.MapId);
        if (map == null) return $"unknown map {l.MapId}";
        List<Lobby.Member> members;
        lock (l.Members) members = l.Members.ToList();
        if (members.Count == 0) return "nobody in the lobby";

        // Difficulty follows the leader's account (the original matched by the party).
        var (enemyLevel, accountLevel, trapTier, _) = GameData.MapDifficulty(l.MapId);
        int matchLevel = Accounts.With(members[0].Account, MatchLevel);
        if (GameData.EndlessLevelRange(l.MapId) is var (lo, hi))
            enemyLevel = Math.Clamp(matchLevel, lo, hi);
        bool endless = map.GameType == eMapGameType.MapGameType_Rift;
        Challenges.Challenge challenge = l.Challenge;
        // Weekly challenges: everything at base tier, no parts (a level playing field).
        int? tierOverride = challenge != null ? 1 : ServerConfig.Current.UseBattlegroundTrapTier ? trapTier : null;
        int tier = tierOverride ?? 0;

        try
        {
            // One loadout per player, in the host's game config. The leader hosts with PlayerGUID=OMDU;
            // everyone else joins with their own join key as PlayerGUID.
            string charData = Path.Combine(config, "DefaultCharacterData.ini");
            Backup(charData);
            var preload = new List<string>();   // every player's item packages, for omdu_preload.txt
            foreach (Lobby.Member m in members)
            {
                string error = Accounts.With(m.Account, () =>
                {
                    if (!GameData.Items.TryGetValue(m.HeroGuid, out GameData.ItemInfo hero) || hero.Kind != GameData.ItemKind.Hero)
                        return $"unknown hero {m.HeroGuid}";
                    Decks.Deck deck = l.DeckOf(m);
                    List<Decks.Card> cards = challenge != null ? Challenges.Cards(challenge) : m.LobbyDeckOverride ?? deck?.Cards ?? new List<Decks.Card>();
                    if (challenge == null)
                    {
                        // Items you don't own (yet) are left out of the match.
                        int dropped = cards.Count(c => !Progression.Owns(c.ItemGuid));
                        if (dropped > 0) Log.Warn($"{Accounts.CurrentName}: {dropped} deck item(s) not owned yet, left out of the match");
                        cards = cards.Where(c => Progression.Owns(c.ItemGuid)).ToList();
                    }
                    else if (!challenge.heroes.Contains(m.HeroGuid))
                        return $"{hero.Name} is not one of this challenge's heroes";
                    List<string> loadout = LoadoutLines(hero, cards, tierOverride, m.SkinGuid, m.DyeId, noParts: challenge != null);
                    string guid = m == members[0] && !Dedicated.For(l) ? PlayerGuid : m.JoinKey.ToString();
                    Ini.ReplaceSection(charData, $"RCharacterData_{guid} RCharacterData", loadout);
                    // Match servers: the leader joins with their join key; their loadout also stays
                    // under OMDU, for anyone who joins without a join key.
                    if (m == members[0] && guid != PlayerGuid) Ini.ReplaceSection(charData, $"RCharacterData_{PlayerGuid} RCharacterData", loadout);
                    foreach (string line in loadout.Where(x => PreloadKeys.Any(k => x.StartsWith(k))))
                    {
                        var g = System.Text.RegularExpressions.Regex.Match(line, "ItemTemplateName=\"([A-Za-z0-9_]+\\.[A-Za-z0-9_]+)\"");
                        if (g.Success && !g.Groups[1].Value.StartsWith("SpitfireGame.") && !preload.Contains(g.Groups[1].Value)) preload.Add(g.Groups[1].Value);
                    }
                    // Traits are in the game's package, but their assets come in Trait_SF (loaded at login).
                    if (loadout.Any(x => x.StartsWith("PassiveUpgrades=") && x.Length > 16) && !preload.Contains("Trait.Trait")) preload.Add("Trait.Trait");
                    Log.Info($"Loadout for {Accounts.CurrentName} ({hero.Name}) as RCharacterData_{guid}:");
                    foreach (string line in loadout.Where(x => !x.StartsWith("Tasks="))) Log.Info("  " + line);
                    Log.Info($"  ({loadout.Count(x => x.StartsWith("Tasks="))} achievement counters)");
                    return null;
                });
                if (error != null) return $"{m.Account?.Name ?? "player"}: {error}";
            }

            // Test bots (the "bots" admin command): the game spawns a bot player for each id in
            // [SpitfireGame.RGameState] DebugBotPlayerIDs when there is no matchmaking server (the
            // developers' own bot test hook), with a character section like a player's. Each bot gets
            // another hero and the leader's deck.
            BotIds.Clear();
            if (TestBots + TestBotsTheirs > 0)
            {
                Lobby.Member lead = members[0];
                Accounts.With(lead.Account, () =>
                {
                    // Only heroes the game has bot behaviours for (their attack and abilities: RBotRB<Hero>... in
                    // the game); a bot on any other hero has nothing to fight with and just stands there.
                    var heroes = GameData.Items.Values.Where(i => i.Kind == GameData.ItemKind.Hero && i.Guid != lead.HeroGuid
                            && BotHeroes.Contains(i.Name, StringComparer.OrdinalIgnoreCase)).OrderBy(_ => Random.Shared.Next()).ToList();
                    if (heroes.Count == 0) heroes = GameData.Items.Values.Where(i => i.Kind == GameData.ItemKind.Hero && i.Guid != lead.HeroGuid).OrderBy(_ => Random.Shared.Next()).ToList();
                    List<Decks.Card> cards = (lead.LobbyDeckOverride ?? l.DeckOf(lead)?.Cards ?? new List<Decks.Card>()).Where(c => Progression.Owns(c.ItemGuid)).ToList();
                    // The bots' own deck (what their building needs, whatever the leader brings), with the
                    // leader's guardians for the one they place.
                    List<Decks.Card> botCards = BotDeck();
                    botCards.AddRange(cards.Where(c => GameData.Items.TryGetValue(c.ItemGuid, out var gi) && gi.Kind == GameData.ItemKind.Guardian));
                    for (int i = 0; i < TestBots + (l.IsSabotage ? TestBotsTheirs : 0) && i < heroes.Count; i++)
                    {
                        string id = $"OMDUBOT{i + 1}";
                        List<string> loadout = LoadoutLines(heroes[i], botCards, tierOverride, 0, 0, tierShift: BotTierShift(BotDifficulty), bot: true);
                        loadout[0] = $"PlayerName={BotPlayerName(heroes[i].Name)}";
                        loadout.RemoveAll(x => x.StartsWith("AccountSUID="));
                        Ini.ReplaceSection(charData, $"RCharacterData_{id} RCharacterData", loadout);
                        foreach (string line in loadout.Where(x => PreloadKeys.Any(k => x.StartsWith(k))))
                        {
                            var g = System.Text.RegularExpressions.Regex.Match(line, "ItemTemplateName=\"([A-Za-z0-9_]+\\.[A-Za-z0-9_]+)\"");
                            if (g.Success && !g.Groups[1].Value.StartsWith("SpitfireGame.") && !preload.Contains(g.Groups[1].Value)) preload.Add(g.Groups[1].Value);
                        }
                        BotIds.Add(id);
                        Log.Info($"Test bot {id}: {heroes[i].Name}" + (BotDifficulty <= 0 ? ", traps at their first tier" : BotDifficulty > 1 ? $", traps {BotDifficulty - 1} tier(s) above the leader's" : ""));
                        // The game doesn't fill a bot's guardian slots from its loadout; the hook does, from this list.
                        if (i == 0)
                        {
                            var guardians = loadout.Where(x => x.StartsWith("PlaceableGuardians="))
                                .Select(x => System.Text.RegularExpressions.Regex.Match(x, "ItemTemplateName=\"([^\"]+)\"")).Where(g => g.Success).Select(g => g.Groups[1].Value).ToList();
                            File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_botguardians.txt"), string.Join("\r\n", guardians) + "\r\n", new UTF8Encoding(false));
                            // The player's own server doesn't take BotDifficulty from the config; the hook sets it.
                            File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_botskill.txt"), BotDifficulty + "\r\n");
                        }
                    }
                    return 0;
                });
            }

            // Items in packages of their own (guardians, potions, gear, weapons): the game loads them
            // when their owner logs in, after joining, so other games are never told to load them.
            // The hook loads them at map start instead, so every player's game gets them when it joins
            // (omdu_preload.txt next to SpitfireGame.exe). Traps and traits are in the game's own package.
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_preload.txt"),
                "# packages to load at map start\r\n" + string.Join("\r\n", preload) + "\r\n", new UTF8Encoding(false));
            if (preload.Count > 0) Log.Info($"Item packages for this match: {string.Join(", ", preload)}");

            // The map's par time for the game's star rating and time bonus (omdu_par.txt; the hook sets
            // it in the game, which otherwise uses a fixed 5 minutes without the original servers).
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_par.txt"), ParFor(l.MapId).ToString(), new UTF8Encoding(false));

            // Chaos Trials: the key's tier and lives for the game, its modifiers for the hook
            // (omdu_chaos.txt next to SpitfireGame.exe; written empty for every other match).
            Chaos.Key chaosKey = l.KeystoneId != 0 ? Accounts.With(members[0].Account, () => Chaos.Find(l.KeystoneId)) : null;
            var (chaosIni, chaosPaths) = Chaos.MatchSettings(chaosKey);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_chaos.txt"),
                chaosPaths.Count > 0 ? string.Join("\r\n", chaosPaths) + "\r\n" : "# not a Chaos match\r\n", new UTF8Encoding(false));
            if (chaosKey != null)
                Log.Info($"Chaos Trial: {Chaos.BucketName(chaosKey.Bucket)} tier {chaosKey.Level}, {chaosKey.LivesRemaining}/{chaosKey.LivesStarting} lives, modifiers: {string.Join(", ", chaosPaths.Select(p => p.Split('.').Last()))}");

            // Sabotage: the leader's game hosts the leader's team, a dedicated server on the same PC the
            // other team (port 7787); the two link up through shared memory named after the lobby. The
            // hook loads every player's cards at map start (omdu_sabotage.txt next to SpitfireGame.exe).
            string secondServer = "";
            int hostTeamCount = members.Count;
            if (l.IsSabotage)
            {
                uint hostTeam = members[0].Team;
                hostTeamCount = members.Count(x => x.Team == hostTeam);
                int otherCount = members.Count - hostTeamCount;
                var allCards = members.SelectMany(m => Accounts.With(m.Account, () =>
                    SabotageCards(m.LobbyDeckOverride ?? l.DeckOf(m)?.Cards ?? new List<Decks.Card>()))).Distinct().ToList();
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_sabotage.txt"),
                    $"OMDUSab{l.Id}\r\n" + string.Join("\r\n", allCards) + "\r\n", new UTF8Encoding(false));
                secondServer = $"server {map.MapName}?PlayerReadyCount={Math.Max(1, otherCount)} -seekfreeloadingpcconsole -port={SabotageSecondPort} -log=SabotageServer.log";
                // Each player's starting coin is the map's coin shared by the team size the server expects, so
                // that is never 0 (an empty test team): the joining test player would start with no coin.
                Log.Info($"Sabotage: {hostTeamCount} vs {otherCount}, link OMDUSab{l.Id}, cards: {string.Join(", ", allCards)}");
            }
            else File.WriteAllText(Path.Combine(Path.GetDirectoryName(matchExe), "omdu_sabotage.txt"), "# not a Sabotage match\r\n", new UTF8Encoding(false));

            string defaultGame = Path.Combine(config, "DefaultGame.ini");
            Backup(defaultGame);
            Ini.ReplaceSection(defaultGame, "SpitfireGame.RGameState", BotIds.Take(TestBots).Select(id => ".DebugBotPlayerIDs=" + id).ToList());   // match servers: per server, see SetServerBots
            Ini.SetKeys(defaultGame, "SpitfireGame.RServerManager", new Dictionary<string, string> { ["BotDifficulty"] = BotDifficulty.ToString() });
            if (chaosIni.Count > 0) Ini.SetKeys(defaultGame, ReplicationSection, chaosIni);
            Ini.SetKeys(defaultGame, ReplicationSection, new Dictionary<string, string>
            {
                ["DefaultOfflineDifficulty"] = endless ? "5" : "1",
                ["DefaultOfflineSuggestedLevel"] = enemyLevel.ToString(),
                ["DefaultOfflinePlayerLevel"] = (challenge != null ? enemyLevel : matchLevel).ToString(),
                // Switches on the challenge's waves in the map scripts (empty for normal matches).
                ["DefaultOfflineWeeklyChallenge"] = challenge?.waveCode ?? "",
                ["PlayerCountOverride"] = hostTeamCount.ToString(),
            });

            string url = ServerConfig.Current.LaunchUrl
                .Replace("{map}", map.MapName)
                .Replace("{guid}", PlayerGuid)
                .Replace("PlayerReadyCount=1", $"PlayerReadyCount={hostTeamCount}");
            // Line 1: the URL to start with. Line 2: which SpitfireGame.exe to start. Line 3 (Sabotage):
            // the arguments for the other team's server, which the launcher starts next to the match.
            // Dedicated match: "join" tells the launcher that 127.0.0.1 is a match server to join.
            File.WriteAllText(Path.Combine(binaries, "omdu_launch.txt"), Dedicated.For(l) ? "join\r\n"
                : url + "\r\n" + matchExe + "\r\n" + secondServer + "\r\n", new UTF8Encoding(false));

            if (challenge != null) Log.Info($"Weekly challenge: {challenge.name} (code {challenge.waveCode}, par {challenge.parSeconds / 60}:{challenge.parSeconds % 60:D2})");
            Log.Info($"Game prepared: {map.MapDisplayName} for {members.Count} player(s), enemy level {enemyLevel}, player level {(challenge != null ? enemyLevel : matchLevel)}, " +
                     (tierOverride.HasValue ? $"all traps tier {tier}" : "traps at their own tiers"));
            Log.Info($"  launch URL: {url}");
            Log.Info($"  game: {matchExe}");
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    private static int MatchLevel() =>
        ServerConfig.Current.MatchPlayerLevel > 0 ? (int)ServerConfig.Current.MatchPlayerLevel : (int)Math.Max(PlayerState.Current.Level, 1);

    // The consumables in slots 0 and 1 of each account's match being prepared (none: nothing is used up).
    private static readonly ConcurrentDictionary<ulong, ulong[]> LastConsumables = new();

    // A player's Sabotage cards: their whole collection, which the game deals from during the match
    // ("Choose consumables", with rerolls). Decks have no Sabotage slots (the deck's last 5 slots are
    // "VIP" consumables, which the Dashboard never shows). Basic and owned infinite cards count 99 (the
    // game counts down in the match) and are never taken off; other cards count how many are owned, and are taken off after the match.
    public static List<(string Template, uint Count)> SabotageCollection()
    {
        static string T(ulong g) => GameData.Items.TryGetValue(g, out var ci) && !string.IsNullOrEmpty(ci.Template) ? ci.Template : null;
        var p = PlayerState.Current;
        var list = new List<(string, uint)>();
        foreach (var c in Consumables.All.Values.Where(c => c.Sabotage).OrderBy(c => c.Guid))
        {
            string t = T(c.Guid);
            if (t == null) continue;
            // (the game counts every card down as it's played: at 1, a basic card was gone after one use
            // and its slot dealt as an empty card for the rest of the match; 99 never runs out)
            if (c.Infinite) { if (Consumables.Owns(c.Guid)) list.Add((t, 99)); continue; }
            if (c.InfiniteVersions.Any(v => p.Owned.ContainsKey(v))) continue;     // the ∞ one is in the list instead
            uint n = Consumables.Count(c.Guid);
            if (n > 0) list.Add((t, Math.Min(n, 99u)));
        }
        return list.GroupBy(x => x.Item1).Select(g => (g.Key, g.Max(x => x.Item2))).ToList();
    }

    // Template names only (the Sabotage card packages to load at map start).
    public static List<string> SabotageCards(List<Decks.Card> cards) => SabotageCollection().Select(x => x.Template).ToList();

    // Bots' traps by the difficulty number ("bots <ours> <theirs> <difficulty>"): 0 every trap at its
    // first tier without parts; 1 (the default) the leader's own tiers and parts, as a player of that
    // account would have them; each step above one more tier, up to the top tier.
    public static int BotTierShift(int difficulty) => difficulty <= 0 ? int.MinValue : difficulty - 1;

    // The bots' deck: the traps their building is made for (the zigzag's barricades; brimstone at the
    // front, tar in front of the wall traps, spikes after; arrow walls and wall blades on the corridor
    // walls; a ceiling ballista over the way), so they never depend on what the leader brings.
    static readonly string[] BotTraps =
    {
        "RItemTrapBarricade", "RItemTrapBrimstone", "RItemTrapTar", "RItemTrapSpikes",
        "RItemTrapArrowWall", "RItemTrapWallBlades", "RItemTrapBallistaCeiling",
    };
    static List<Decks.Card> BotDeck()
    {
        var deck = new List<Decks.Card>();
        foreach (string t in BotTraps)
        {
            var it = GameData.Items.Values.FirstOrDefault(i => i.Kind == GameData.ItemKind.Trap && i.Template == "SpitfireGame." + t);
            if (it != null) deck.Add(new Decks.Card { ItemGuid = it.Guid, Slot = deck.Count });
            else Log.Warn($"Bot deck: no trap {t} in the game data");
        }
        return deck;
    }

    private static List<string> LoadoutLines(GameData.ItemInfo hero, List<Decks.Card> cards, int? trapTier, ulong skin, ulong dye, bool noParts = false, int tierShift = 0, bool bot = false)
    {
        ServerConfig cfg = ServerConfig.Current;
        var bySlot = cards
            .Where(c => GameData.Items.ContainsKey(c.ItemGuid))
            .OrderBy(c => c.Slot)
            .Select(c => (c.Slot, Info: GameData.Items[c.ItemGuid]))
            .ToList();

        var lines = new List<string>
        {
            $"PlayerName={Accounts.CurrentName}",
            $"PawnTemplateName={hero.Template}",
            "Team=1",
            // Shows up in the match as RPlayerReplicationInfo.AccountSUID, so the host's report can
            // say which stats belong to which player of a party.
            $"AccountSUID={Accounts.CurrentSuid}",
            $"GuildName={Guilds.MyName}",
            $"GuildTag={Guilds.MyTag}",
        };
        // Skins and dyes you don't own (picked before they were locked) fall back to the default look.
        if (skin != 0 && !Progression.Owns(skin)) { Log.Info($"Skin {skin} not owned, using the default look"); skin = 0; }
        if (dye != 0 && !Progression.Owns(dye)) { Log.Info($"Dye {dye} not owned, using the default colours"); dye = 0; }
        if (skin != 0 && GameData.SkinClasses.TryGetValue(skin, out string skinClass))
            lines.Add($"PlayerSkinName={skinClass}");
        else if (skin != 0)
            Log.Warn($"No in-game name known for skin {skin}, using the default look");
        if (dye != 0 && GameData.DyeIndex.TryGetValue(dye, out int dyeIdx))
            lines.Add($"HeroicDyeIdx={dyeIdx}");
        lines.AddRange(new[]
        {
            $"EquippableInventory={Item(hero.WeaponTemplate)}",
        });

        // Hotbar: traps and gear (trinkets) in the loadout's own order, 9 slots in all. The Dashboard
        // puts trinkets first, and so did the original game's hotbar.
        var hotbar = bySlot.Where(x => x.Info.Kind is GameData.ItemKind.Trap or GameData.ItemKind.Gear)
            .Take(9).ToList();
        for (int i = 0; i < 9; i++)
        {
            if (i >= hotbar.Count) { lines.Add("EquippableInventory="); continue; }
            GameData.ItemInfo it = hotbar[i].Info;
            if (it.Kind == GameData.ItemKind.Trap)
            {
                bool baseOnly = tierShift == int.MinValue;
                var parts = (noParts || baseOnly ? Enumerable.Empty<ulong>() : PlayerState.SlotsFor(it.Guid).Skip(1))
                    .Select(p => p != 0 && GameData.Items.TryGetValue(p, out var part) ? part.Template : "")
                    .ToList();
                int strength = trapTier.HasValue ? Math.Clamp(trapTier.Value, 1, 7) - 1 : (int)Progression.TrapStrength(it.Guid);
                // a bot's trap the leader doesn't own: its middle tier
                if (bot && !trapTier.HasValue && !Progression.Owns(it.Guid)) strength = (int)Progression.MaxStrength(it.Guid) / 2;
                if (baseOnly) strength = 0;
                else if (tierShift > 0) strength = Math.Min((int)Progression.MaxStrength(it.Guid), strength + tierShift);
                lines.Add($"EquippableInventory={Item(it.Template, strength: strength, parts: parts)}");
            }
            else lines.Add($"EquippableInventory={Item(it.Template)}");
        }

        var guardians = bySlot.Where(x => x.Info.Kind == GameData.ItemKind.Guardian).Take(2).ToList();
        for (int i = 0; i < 2; i++)
            lines.Add("PlaceableGuardians=" + (i < guardians.Count ? Item(guardians[i].Info.Template, useCount: 1) : ""));

        // Consumables: at most the per-match limit, and no more than you have (fixed challenge decks
        // bring their own). Ones you have none of are left out. What is used comes off after the match.
        var consumables = cards.Where(c => GameData.Items.TryGetValue(c.ItemGuid, out var ci) && ci.Kind == GameData.ItemKind.Consumable
                                            && !(Consumables.All.TryGetValue(c.ItemGuid, out var cc) && cc.Sabotage))   // Sabotage cards have their own list
            .OrderBy(c => c.Slot).Take(2)
            .Select(c => (c.ItemGuid, Info: GameData.Items[c.ItemGuid],
                          Uses: noParts ? GameData.Items[c.ItemGuid].UsageLimit : Consumables.UsesForMatch(c.ItemGuid, GameData.Items[c.ItemGuid].UsageLimit)))
            .Where(c => c.Uses > 0).ToList();
        if (noParts) LastConsumables.TryRemove(Accounts.CurrentSuid, out _);
        else LastConsumables[Accounts.CurrentSuid] = Enumerable.Range(0, 2).Select(i => i < consumables.Count ? consumables[i].ItemGuid : 0UL).ToArray();
        for (int i = 0; i < 2; i++)
            lines.Add("Consumables=" + (i < consumables.Count ? Item(consumables[i].Info.Template, useCount: consumables[i].Uses) : ""));
        if (consumables.Count > 0)
            Log.Info("  consumables: " + string.Join(", ", consumables.Select(c => $"{Consumables.Name(c.ItemGuid)} ({c.Uses} uses)")));

        // Sabotage cards (used only in a Sabotage match; the game deals from this list).
        foreach (var (t, n) in SabotageCollection())
            lines.Add($"HeadToHeadConsumableList=(ItemTemplateName=\"{t}\", ItemCount={n}, ItemUseCount=1, VIP=False)");

        // Traits 0-3 by deck slot, then the bonus traits for the green (A), blue (B) and
        // yellow (C) slots when the trait's type matches, then one unused entry.
        var traits = new GameData.ItemInfo[4];
        foreach (var (slot, info) in bySlot.Where(x => x.Info.Kind == GameData.ItemKind.Trait))
        {
            int idx = slot - TraitSlotStart;
            if (idx >= 0 && idx < 4) traits[idx] = info;
            else if (Array.IndexOf(traits, null) is int free && free >= 0) traits[free] = info;
        }
        for (int i = 0; i < 4; i++) lines.Add("PassiveUpgrades=" + (traits[i]?.Template ?? ""));
        char[] slotType = { 'A', 'B', 'C' };
        for (int i = 0; i < 3; i++)
            lines.Add("PassiveUpgrades=" + (traits[i] != null && traits[i].TraitType == slotType[i] ? traits[i].BonusTemplate : ""));
        lines.Add("PassiveUpgrades=");
        // The game's own achievement counters for this hero (see FeatTasks).
        lines.AddRange(FeatTasks.Lines(hero.Template));
        return lines;
    }

    private static string Item(string template, int? strength = null, List<string> parts = null, int? useCount = null)
    {
        var sb = new StringBuilder($"(ItemTemplateName=\"{template}\"");
        if (strength.HasValue) sb.Append($", Strength={strength.Value}");
        if (parts != null && parts.Any(p => p != "")) sb.Append($", ItemTinkerEffects=({string.Join(", ", parts.Where(p => p != "").Select(p => $"\"{p}\""))})");
        if (useCount.HasValue) sb.Append($", ItemUseCount={useCount.Value}");
        return sb.Append(')').ToString();
    }

    private static void Backup(string path)
    {
        string backup = path + ".omdu-original";
        if (!File.Exists(backup) && File.Exists(path))
        {
            File.Copy(path, backup);
            Log.Info($"Backed up {Path.GetFileName(path)} to {Path.GetFileName(backup)}");
        }
    }

    // ---------------------------------------------------------------- game ended

    // Called by the status web server when SpitfireOMDU.exe reports that the game has exited.
    // result is "win", "loss" or "unknown" (game closed before the end), read from the game's log.
    // The other players of a match-server match, per join key, for the stats page (set just before Ended).
    // A map's par time in seconds: a weekly challenge's own, else the Survival map's (0: none).
    public static uint ParFor(ulong mapId)
    {
        if (Challenges.ByMap(mapId) is Challenges.Challenge c && c.parSeconds > 0) return c.parSeconds;
        GameMap map = GameData.FindMap(mapId);
        return map?.GameType == eMapGameType.MapGameType_Survival ? (uint)map.NormalParTime : ServerConfig.Current.Progression.ParSeconds;
    }

    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, List<PostGame.Mate>> MatesFor = new();

    public static void Ended(int joinKey, string result, int riftLeft = -1, int riftStart = -1, uint seconds = 0, uint coin = 0, uint traps = 0, uint waveSeconds = 0, MatchStats stats = null,
                             string players = "")
    {
        // A report for a match this server didn't start (or already settled) changes nothing.
        if (!MatchAccounts.ContainsKey(joinKey) && !Running.ContainsKey(joinKey) && !Matches.ContainsKey(joinKey))
        {
            Log.Warn($"Game {joinKey}: report for a match this server isn't running; ignored");
            return;
        }
        Reporters.TryRemove(joinKey, out _);
        // The result belongs to the account that started this match.
        if (MatchAccounts.TryRemove(joinKey, out Accounts.Account owner)) Accounts.Use(owner);

        // Party matches: the host's game knows everyone's stats. The host's report hands each
        // friend their share; a friend's own report waits for it (their game has no stats).
        if (Parties.TryGetValue(joinKey, out Party party))
        {
            Lobby.Member me = party.Members.FirstOrDefault(m => m.JoinKey == joinKey);
            if (me == party.Members[0])
            {
                Dictionary<string, MatchStats> byPlayer = ParsePlayers(players);
                MatchStats shared = stats;   // the game's values (score, waves, par) plus the host's own
                foreach (Lobby.Member m in party.Members)
                {
                    MatchStats st = StatsFor(byPlayer, m) is MatchStats own ? MatchStats.Overlay(shared, own) : null;
                    if (m == me) { if (st != null) stats = st; continue; }
                    // Sabotage: the other team played on the second server; its result is the opposite.
                    string theirs = party.Sabotage && m.Team != me.Team
                        ? (result == "win" ? "loss" : result == "loss" ? "win" : result) : result;
                    party.Shares[m.JoinKey] = new Share
                    {
                        Stats = st ?? new MatchStats(), Result = theirs, RiftLeft = riftLeft, RiftStart = riftStart,
                        Seconds = seconds, WaveSeconds = waveSeconds,
                    };
                }
                party.HostReported.Set();
                Log.Info($"Party results from the host: {byPlayer.Count} player(s) in the report");
            }
            else
            {
                if (!party.Shares.ContainsKey(joinKey))
                {
                    Log.Info($"Waiting for the host's report for {owner?.Name ?? "a player"} ...");
                    party.HostReported.Wait(TimeSpan.FromSeconds(ServerConfig.Current.PartyResultWaitSeconds));
                }
                if (party.Shares.TryGetValue(joinKey, out Share share))
                {
                    stats = share.Stats;
                    if (result == "unknown") result = share.Result;
                    if (riftLeft < 0) { riftLeft = share.RiftLeft; riftStart = share.RiftStart; }
                    if (seconds == 0) seconds = share.Seconds;
                    if (waveSeconds == 0) waveSeconds = share.WaveSeconds;
                    if (coin == 0 && stats.Has("TotalCoin")) coin = stats.U("TotalCoin");
                    if (traps == 0 && stats.Has("TrapsBuilt")) traps = stats.U("TrapsBuilt");
                    Log.Info($"Using the host's stats for {owner?.Name ?? "a player"}");
                }
                else Log.Warn($"No stats from the host for {owner?.Name ?? "a player"}; results without stats");
            }
            if (owner != null) Accounts.Use(owner);
        }
        var newChests = new List<PlayerState.PendingChest>();
        var questsDone = new List<PlayerState.ActiveQuest>();
        ulong playedMap = 0;
        uint skullsEarned = 0;
        PostGame.Summary summary = null;
        MatesFor.TryRemove(joinKey, out List<PostGame.Mate> mates);
        uint partySize = MatchPlayers.TryRemove(joinKey, out uint np) ? np : 1;
        stats ??= new MatchStats();
        if (stats.Count > 0)
        {
            Log.Info("Match stats from the game: " + stats);
            if (LastConsumables.TryRemove(Accounts.CurrentSuid, out ulong[] used)) Consumables.Consume(used, stats);
            PlayerState.Mutate(p => { foreach (var (k, v) in stats.Values) p.LifetimeStats[k] = p.LifetimeStats.GetValueOrDefault(k) + v; });
        }
        uint levelBefore = PlayerState.Current.Level;
        ulong xpBefore = PlayerState.Current.XP;
        Chaos.Runs.TryRemove(joinKey, out Chaos.Run chaosRun);
        Chaos.Outcome chaos = null;
        bool sabotage = SabotageMatches.TryRemove(joinKey, out var sabotageInfo);
        Sabotage.Outcome sabotageResult = null;
        if (Matches.TryRemove(joinKey, out var match) && result is "win" or "loss" && match.Hero != 0)
        {
            GameMap map = GameData.FindMap(match.Map);
            bool endless = map?.GameType == eMapGameType.MapGameType_Rift;
            bool won = result == "win" && !endless;
            Challenges.Challenge challenge = Challenges.ByMap(match.Map);
            // Weekly challenges are rated against their own par time.
            uint par = challenge?.parSeconds ?? ParFor(match.Map);
            // Like the game's own rating: time from the first wave against its par. Without the
            // original servers the game uses a fixed 5-minute par (RGameState: SetStarRatingInfo).
            // Endless: waves defeated = the wave the game ended in, minus one; stars at 5/10/15/20/25 (wiki).
            uint wavesCleared = endless && stats.Has("WaveCount") ? (uint)Math.Max(0, stats.Get("WaveCount") - 1) : 0;
            uint stars = endless ? EndlessStars(wavesCleared)
                : won ? (waveSeconds > 0
                    ? SurvivalStars(riftLeft, riftStart, waveSeconds, par)
                    : SurvivalStars(riftLeft, riftStart, seconds, map?.NormalParTime ?? 0)) : 0;
            // Chaos Trials and Sabotage don't count for map stars, hero victories or the map's own records.
            bool ownRecords = chaosRun == null && !sabotage;
            if (!ownRecords) stars = 0;
            bool firstHeroWin = ownRecords && won && !PlayerState.Current.MapResults.Any(r => r.Hero == match.Hero && r.Map == match.Map && r.Won);
            uint oldBestStars = PlayerState.Current.MapResults.Where(r => r.Map == match.Map).Select(r => r.Stars).DefaultIfEmpty(0u).Max();
            if (sabotage) { sabotageResult = Sabotage.Settle(won, sabotageInfo.Opponents); Sabotage.RecordCardUses(stats); }
            if (ownRecords) PlayerState.RecordMatch(match.Hero, match.Map, won, stars, seconds, endless ? wavesCleared : null);
            // Server-side achievement stats: a win as a party's leader, and a five-star Master or Rift Lord
            // win without going Unchained (the hook times Unchained as UnchainedSeconds).
            if (stats != null)
            {
                if (won && Accounts.Current != null && OMDU.Server.Party.LeadsParty(Accounts.Current.Suid)) stats.Values["PartyLeaderWin"] = 1;
                if (won && ownRecords && stars >= 5 && GameData.BucketOf(match.Map) >= 3 && stats.Get("UnchainedSeconds") <= 0) stats.Values["FiveStarNoUnchained"] = 1;
            }
            Achievements.RecordMatch(match.Hero, stats);
            playedMap = match.Map;
            Log.Info($"Result recorded: {map?.MapDisplayName ?? match.Map.ToString()} with hero {match.Hero}: " +
                     (endless ? $"Endless, {wavesCleared} waves defeated, {stars} stars" : won ? $"won, {stars} stars, {seconds / 60}:{seconds % 60:D2}" +
                      (waveSeconds > 0 ? $" ({waveSeconds / 60}:{waveSeconds % 60:D2} from the first wave)" : "") : "lost") +
                     $" (rift points {riftLeft}/{riftStart})");

            // Weekly challenges give their rewards at the player's highest tier; Endless and Survival at the map's tier.
            uint bucket = challenge != null ? Progression.HighestTier() : GameData.TierOf(match.Map);
            var perWin = ServerConfig.Current.Progression.SkullsPerWin;
            if (bucket > 0 && perWin.Count >= bucket)
            {
                skullsEarned = won ? perWin[(int)bucket - 1] : perWin[(int)bucket - 1] / 2;
                PlayerState.Mutate(p => p.Skulls += skullsEarned);
                Log.Info($"  +{skullsEarned} skulls (now {PlayerState.Current.Skulls})");
            }
            if (sabotage)
            {
                skullsEarned = Sabotage.SkullsFor(match.Map, won);
                PlayerState.Mutate(p => p.Skulls += skullsEarned);
                Log.Info($"  +{skullsEarned} skulls for Sabotage (now {PlayerState.Current.Skulls})");
            }
            if (endless)
            {
                // First time each star milestone is reached: 1 star 50, 2 stars 100, 4 stars 200 skulls (wiki);
                // the 3- and 5-star chests come below.
                uint milestone = 0;
                foreach (var (ms, sk) in new[] { (1u, 50u), (2u, 100u), (4u, 200u) })
                    if (stars >= ms && oldBestStars < ms) milestone += sk;
                if (milestone > 0)
                {
                    skullsEarned += milestone;
                    PlayerState.Mutate(p => p.Skulls += milestone);
                    Log.Info($"  +{milestone} skulls for new Endless star milestones");
                }
            }
            newChests = chaosRun != null || sabotage ? new List<PlayerState.PendingChest>()
                : Progression.ChestsForResult(match.Hero, match.Map, bucket, won || (endless && stars > 0), stars, firstHeroWin);
            if (sabotage && Sabotage.RewardChest(won, seconds) is PlayerState.PendingChest cardChest) newChests.Add(cardChest);
            foreach (var c in newChests)
                Log.Info($"  chest earned: {Progression.ChestName(c)}");
            questsDone = Quests.Add(new Quests.Progress
            {
                MatchPlayed = true, MatchWon = won, HeroVictory = firstHeroWin,
                Stars = stars, Coin = coin, TrapsPlaced = traps,
                ChallengeWon = won && challenge != null, Stats = stats,
                EndlessWaves = wavesCleared,
            });
            summary = new PostGame.Summary
            {
                Map = match.Map, Hero = match.Hero, Won = won, Endless = endless, Stars = stars,
                Coin = coin, Traps = traps, Seconds = waveSeconds > 0 ? waveSeconds : seconds,
                RiftLeft = riftLeft, RiftStart = riftStart, Skulls = skullsEarned,
                Chests = newChests, Quests = questsDone, Stats = stats,
                ParSeconds = challenge != null ? challenge.parSeconds : 0,
                EndlessWaves = wavesCleared,
            };
            // Sabotage has no score of its own (the game's is the Survival time formula).
            summary.Score = sabotage ? PostGame.ScoreOf(new MatchStats(), won, false, 0, 0)
                : PostGame.ScoreOf(stats, won, endless, waveSeconds > 0 ? waveSeconds : seconds, summary.ParSeconds);
            summary.Sabotage = sabotageResult;
            if (mates != null) summary.Mates = mates;
            if (summary.Score.FromGame)
                Log.Info($"  score {summary.Score.Total:N0} = (kills {summary.Score.Kill:N0} + combos {summary.Score.Combo:N0}) x deaths {summary.Score.Deaths} x " +
                         (endless ? $"waves {summary.Score.Waves}" : $"time {summary.Score.Time} x rift {summary.Score.Rift}"));
            if (chaosRun != null)
            {
                chaos = Chaos.Settle(chaosRun, won, summary.Score.Total);
                newChests.AddRange(chaos.Chests);
                summary.Chaos = chaos;
                foreach (var c in chaos.Chests) Log.Info($"  chest earned: Chaos Trial chest ({Chaos.BucketName(c.Bucket)} tier {c.Stars})");
            }
            if (chaosRun == null && won && Chaos.MaybeDrop(match.Map) is Chaos.Key found)
                summary.FoundKey = found;
            if (chaosRun == null && !sabotage && challenge == null && summary.Score.FromGame && (won || endless))
                Challenges.RecordMapScore(match.Map, summary.Score.Total, stars, endless ? wavesCleared : 0, match.Hero, partySize);
            if (challenge != null)
            {
                // Only wins go on the leaderboard.
                bool best = won && Challenges.RecordScore(match.Map, summary.Score.Total, stars, match.Hero, partySize);
                Log.Info($"  weekly challenge {challenge.name}: {(won ? $"{stars} stars" : "lost")}{(best ? ", new personal best" : "")}");
            }
        }
        if (chaosRun != null && chaos == null)
        {
            Log.Info("Chaos Trial left or not finished: counts as a loss");
            chaos = Chaos.Settle(chaosRun, false, 0, left: true);
        }
        if (sabotage && sabotageResult == null)
        {
            // Left or not finished (no result from the game): a loss for the rating, as for Chaos keys.
            Log.Info("Sabotage match left or not finished: counts as a loss");
            sabotageResult = Sabotage.Settle(false, sabotageInfo.Opponents);
        }
        var cfg = ServerConfig.Current;
        uint gained = result == "win" ? cfg.XpPerWin : result == "loss" ? cfg.XpPerLoss : 0;
        uint before = PlayerState.Current.Level;
        if (result is "win" or "loss")
            PlayerState.Mutate(p =>
            {
                p.Games++;
                if (result == "win") p.Wins++;
                p.XP += gained;
                p.Level = Handlers.LevelForXp(p.XP);
                // Each level up gives skulls (wiki: 250 per level).
                if (p.Level > before) p.Skulls += cfg.Progression.SkullsPerLevelUp * (p.Level - before);
            });
        var ps = PlayerState.Current;
        Log.Info($"Game {joinKey} ended: {result}, +{gained} XP -> level {ps.Level} ({ps.XP} XP), {ps.Games} games / {ps.Wins} wins" +
                 (ps.Level > before ? $"  ** LEVEL UP {before} -> {ps.Level}, +{cfg.Progression.SkullsPerLevelUp * (ps.Level - before)} skulls **" : ""));

        if (summary != null)
        {
            summary.XpBase = result == "win" ? Math.Min(cfg.XpPerLoss, gained) : gained;
            summary.XpWin = gained - summary.XpBase;
            summary.LevelBefore = levelBefore; summary.LevelAfter = ps.Level;
            summary.XpBefore = xpBefore; summary.XpAfter = ps.XP;
        }

        if (!Running.TryRemove(joinKey, out Session s)) return;   // Dashboard not waiting for it
        // Without a results screen to show, close the lobby straight away (game closed early).
        if (summary == null)
            foreach (BotNetMessage m in Lobby.GameEnded(s, leave: true).ToList())
                s.Connection.Send(m).Wait();
        if (gained > 0 || skullsEarned > 0)
            foreach (BotNetMessage m in Handlers.Handle(s, new RequestFullPlayerAccountPush()).OfType<PushPlayerAccount>().ToList())
                s.Connection.Send(Reply.Push(s, m)).Wait();
        s.Connection.Send(Reply.Push(s, PlayerState.HeroStatsPush())).Wait();
        // Consumable counts changed (used up in the match).
        s.Connection.Send(Reply.Push(s, new PushPlayerInventoryUpdate
        {
            Items = GameData.CurrentInventory().Where(i => i.InventoryProtoType == eInventoryProtoType.Consumable).ToList(),
        })).Wait();
        s.Connection.Send(Reply.Push(s, Handlers.BucketProgress())).Wait();
        if (chaosRun != null || summary?.FoundKey != null)
            s.Connection.Send(Reply.Push(s, Chaos.KeysPush())).Wait();
        if (sabotageResult != null)
            s.Connection.Send(Reply.Push(s, Sabotage.MmrPush())).Wait();
        if (newChests.Count > 0)
            s.Connection.Send(Reply.Push(s, Handlers.MessagesPush(newChests))).Wait();
        if (playedMap != 0)
            s.Connection.Send(Reply.Push(s, Handlers.StarsPush(playedMap))).Wait();
        if (Challenges.ByMap(playedMap) is Challenges.Challenge played)
            s.Connection.Send(Reply.Push(s, Challenges.ProgressPush(played))).Wait();
        foreach (BotNetMessage m in Quests.Pushes(s, questsDone).ToList())
            s.Connection.Send(m).Wait();
        foreach (BotNetMessage m in Achievements.Pushes(s).ToList())
            s.Connection.Send(m).Wait();
        if (summary != null)
        {
            // The results screens; their Continue button leaves the lobby.
            s.Connection.Send(Reply.Push(s, PostGame.Results(summary))).Wait();
            s.Connection.Send(Reply.Push(s, PostGame.Awards(summary))).Wait();
            foreach (BotNetMessage m in Lobby.GameEnded(s, leave: false).ToList())
                s.Connection.Send(m).Wait();
            Log.Info("Post-game results sent");
        }
    }
}

// Minimal ini editing that keeps the file's encoding (the game's are UTF-16 with a BOM).
public static class Ini
{
    private static (List<string> Lines, Encoding Enc) Read(string path)
    {
        byte[] b = File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();
        Encoding enc = b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE ? new UnicodeEncoding(false, true)
                     : b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? new UTF8Encoding(true)
                     : new UTF8Encoding(false);
        string text = enc.GetString(b).TrimStart('\uFEFF');
        return (text.Replace("\r\n", "\n").Split('\n').ToList(), enc);
    }

    private static void Write(string path, List<string> lines, Encoding enc)
    {
        while (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
        File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n", enc);
    }

    private static bool IsHeader(string l) => l.TrimStart().StartsWith("[") && l.TrimEnd().EndsWith("]");

    public static void ReplaceSection(string path, string section, List<string> body)
    {
        var (lines, enc) = Read(path);
        int start = lines.FindIndex(l => l.Trim() == $"[{section}]");
        if (start >= 0)
        {
            int end = start + 1;
            while (end < lines.Count && !IsHeader(lines[end])) end++;
            lines.RemoveRange(start, end - start);
        }
        else start = lines.Count;
        var block = new List<string> { $"[{section}]" };
        block.AddRange(body);
        block.Add("");
        lines.InsertRange(start, block);
        Write(path, lines, enc);
    }

    public static void SetKeys(string path, string section, Dictionary<string, string> values)
    {
        var (lines, enc) = Read(path);
        int start = lines.FindIndex(l => l.Trim() == $"[{section}]");
        if (start < 0)
        {
            lines.Add("");
            lines.Add($"[{section}]");
            start = lines.Count - 1;
        }
        int end = start + 1;
        while (end < lines.Count && !IsHeader(lines[end])) end++;
        foreach (var (key, value) in values)
        {
            int i = lines.FindIndex(start + 1, end - start - 1, l => l.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
            if (i >= 0) lines[i] = $"{key}={value}";
            else
            {
                int insertAt = end;
                while (insertAt > start + 1 && lines[insertAt - 1].Trim() == "") insertAt--;
                lines.Insert(insertAt, $"{key}={value}");
                end++;
            }
        }
        Write(path, lines, enc);
    }
}
