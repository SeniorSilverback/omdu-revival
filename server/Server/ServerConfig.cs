using System.Linq;
// Settings the player can edit: config.json next to OMDUServer.dll (created on first run).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace OMDU.Server;

public sealed class ServerConfig
{
    // Shown in the top right of the Dashboard and in lobbies.
    public string PlayerName { get; set; } = "Orc Slayer";
    // Experience for a finished battleground match (Survival/Endless), by result.
    // A match you quit before it ends gives nothing.
    // true = the six Prologue missions (and the Survival tutorial the Dashboard starts right
    // after them) are marked completed when the server starts, so you go straight to the menus.
    public bool SkipPrologue { get; set; } = true;
    // true = achievements you complete also unlock on your real Steam account (the Dashboard does it
    // on login, as with the original servers). Steam unlocks can't be undone from Steam itself, and
    // chat commands such as /level or /giveall count too. Off by default.
    public bool SteamAchievements { get; set; } = false;

    // Dedicated matches: true = this server starts a game server for every match (Survival,
    // Endless, Chaos Trials, weekly challenges; not Sabotage yet) and every player, the party
    // leader included, joins it. Results then come from that game server, not from a player's
    // game. Needs the game installed on this PC and TCP port DedicatedPort (and the ones after
    // it, one per match) open to the players. false = the leader's game hosts the match.
    public bool DedicatedMatches { get; set; } = false;
    // Sabotage on match servers too (with DedicatedMatches): one per team, on DedicatedPort and
    // DedicatedPort + 10 (7777 and 7787). New; false = the leader's game hosts its team as before.
    public bool DedicatedSabotage { get; set; } = false;
    public uint DedicatedPort { get; set; } = 7777;
    public uint MaxDedicatedMatches { get; set; } = 2;
    public uint DedicatedStartSeconds { get; set; } = 120;
    public uint DedicatedMaxMinutes { get; set; } = 120;
    // true = show each match server's log window (for troubleshooting).
    public bool DedicatedShowConsole { get; set; } = false;

    public uint XpPerWin { get; set; } = 400;
    public uint XpPerLoss { get; set; } = 100;

    // Trap tier on the Dashboard (workshop/decks): 1 = beginner ... 7 = max.
    public uint TrapTier { get; set; } = 1;
    // Progression: chests, cards, currencies. Everything here is tunable.
    public ProgressionSettings Progression { get; set; } = new();
    // 127.0.0.1: only this PC can connect. 0.0.0.0: friends can connect too (Tailscale, your
    // network, or the internet with ports forwarded).
    public string ListenAddress { get; set; } = "127.0.0.1";
    // For friends who connect over the internet (ports forwarded on your router, no Tailscale):
    // your public IP address or a DNS name for it. Their games join matches on this PC there.
    // Not needed for Tailscale or your own network. Forward TCP 2302 and 8302, and UDP 7777-7778
    // and 7787-7788 (matches), to this PC.
    public string PublicAddress { get; set; } = "";
    // Logins from other PCs must carry the Steam ticket the Dashboard sends (signed by Steam, for
    // this game and that Steam account), so nobody can log in as someone else. Logins over the
    // internet must also come from the IP the ticket was issued to (LoginIpMatch).
    public bool VerifySteamLogins { get; set; } = true;
    public bool LoginIpMatch { get; set; } = true;
    // true = logins from this PC need no Steam ticket (only for the test client: a tunnel or proxy
    // running on this PC would let anyone in).
    public bool TrustLocalLogins { get; set; } = false;
    // A friend's match results wait this long for the host's game report (which has their stats).
    public uint PartyResultWaitSeconds { get; set; } = 180;
    // Players in one lobby (Survival was played by up to 3).
    public uint MaxPartySize { get; set; } = 3;
    public GuildSettings Guilds { get; set; } = new();
    public ChaosSettings Chaos { get; set; } = new();
    public SabotageSettings Sabotage { get; set; } = new();
    public ChatCommandSettings ChatCommands { get; set; } = new();
    public LimitSettings Limits { get; set; } = new();

    // Protection against a client that floods the server or sends junk. A Dashboard sends about
    // 15 messages a second at most (just after logging in), and a ping every few seconds.
    public sealed class LimitSettings
    {
        public uint MaxPacketKB { get; set; } = 1024;        // one message from a Dashboard
        public uint MaxUnpackedKB { get; set; } = 8192;      // a compressed message unpacked
        public uint MessageBurst { get; set; } = 200;        // messages sent at once ...
        public uint MessagesPerSecond { get; set; } = 20;    // ... and then per second
        public uint MaxBadPackets { get; set; } = 20;        // undecodable messages before disconnecting
        public uint LoginSeconds { get; set; } = 60;         // time to log in after connecting
        public uint IdleSeconds { get; set; } = 180;         // silence before disconnecting
        public uint MaxConnectionsPerIp { get; set; } = 5;   // this PC (127.0.0.1) has no limit
        public uint MaxConnections { get; set; } = 200;
    }

    // Commands typed into chat starting with "/" (/help lists them). Only the accounts listed in
    // Admins may use them: account numbers or names. Account 1 is the first account made on this
    // server, normally the host's own.
    public sealed class ChatCommandSettings
    {
        public bool Enabled { get; set; } = true;
        public List<string> Admins { get; set; } = new() { "1" };
    }

    public sealed class SabotageSettings
    {
        // Testing alone: lets the team page's Launch go ahead with an empty team (the other team's
        // server then waits for players; the "bots" admin command fills it instead).
        public bool AllowEmptyTeam { get; set; } = false;
        // Ranks: 25 of MmrPerRank each, Bronze 5 (from 0) up to Diamond 1. The original servers'
        // numbers aren't known; these are ours. A player starts unranked at StartMmr; each match moves
        // the rating Elo-style against the other team's average (K = how far one even match moves it).
        public double StartMmr { get; set; } = 250;
        public double MmrPerRank { get; set; } = 100;
        public double K { get; set; } = 40;
        public uint[] SkullsPerWin { get; set; } = { 100, 200, 300, 400 };   // by map group (loss: half)
        // Sabotage cards (wiki, Chest): the Consumable Chest in the Store (6 cards, at least 2 rare or
        // epic; the wiki's price is 100) and a chest of cards after every Sabotage match, more for a
        // win and a longer match (the wiki gives no numbers: these are ours).
        public uint ConsumableChestSkulls { get; set; } = 100;
        public uint ConsumableChestCards { get; set; } = 6;
        public uint ConsumableChestRareOrEpic { get; set; } = 2;
        public uint MatchCardsWin { get; set; } = 3;
        public uint MatchCardsLoss { get; set; } = 1;
        public uint MatchCardsPerExtraMinutes { get; set; } = 5;   // +1 card for every this many minutes played
        public uint MatchCardsMax { get; set; } = 6;
        public double[] CardRarityWeights { get; set; } = { 50, 30, 15, 5 };   // common, uncommon, rare, epic
        // The ∞ Sabotage cards sold in the Store (the ∞ Guardian Potion was 1500 gold).
        public uint InfiniteCardSkulls { get; set; } = 1500;
    }

    // Chaos Trials. The rules (budgets, modifier counts, weights, exclusions) come from the game's
    // own data; these are the values the original servers decided that were not recovered.
    public sealed class ChaosSettings
    {
        public bool StarterKeys { get; set; } = true;          // one key per unlocked difficulty, once
        public uint Lives { get; set; } = 3;                    // wiki
        public uint Rerolls { get; set; } = 2;                  // wiki: up to two rerolls after buying a key
        public uint DropChancePercent { get; set; } = 10;       // key found after a won match in another mode (wiki: "occasionally")
        public uint[] ChestSkullsPerTier { get; set; } = { 25, 50, 75, 100 };   // per difficulty, times the tier won
        public uint[] ChestDraws { get; set; } = { 2, 3, 4, 5 };                // items per chest, per difficulty
        public uint[] KeySkulls { get; set; } = { 1500, 2500, 4000, 5000 };     // wiki: Store price per difficulty
        public double[] RerollPriceFractions { get; set; } = { 0.5, 0.75 };     // wiki: 50% then 75% of the key
    }

    public sealed class GuildSettings
    {
        public uint CostSkulls { get; set; } = 1000;   // wiki: "a small fee of 1000 skulls"
        public uint MinLevel { get; set; } = 1;        // wiki: all players can create guilds
        public uint MaxMembers { get; set; } = 20;
    }

    public sealed class ProgressionSettings
    {
        // Given to a fresh account (names as in the game's DataMap.xml). Heroes, skins, dyes and
        // consumables are not part of progression yet and stay unlocked.
        public List<string> StarterItems { get; set; } = new()
        {
            "Barricade", "Arrow Wall", "Floor Spikes", "Tar Trap", "Push Trap", "Brimstone",
            "Flame Bracers", "Lion Guardian",
        };
        // The starter deck a new or reset account gets, ready to play: item name -> deck slot
        // (0 weapon, 2 guardian, 4-12 traps, 15-16 consumables). Names as in DataMap.xml.
        public List<StarterCard> StarterDeck { get; set; } = new()
        {
            new("Flame Bracers", 0), new("Lion Guardian", 2), new("Barricade", 4), new("Arrow Wall", 5),
            new("Brimstone", 6), new("Tar Trap", 7), new("Floor Spikes", 8), new("Push Trap", 9),
            new("Potion of Health", 15), new("Potion of Mana", 16),
        };
        public sealed record StarterCard(string Item, int Slot);
        // Heroes: free ones you start with, the rest are bought in the Store with skulls.
        // Prices are the store prices from the OMDU wiki (Dobbin not listed there: 9000).
        public List<string> StarterHeroes { get; set; } = new() { "Maximilian", "Gabriella", "Blackpaw" };
        public Dictionary<string, uint> HeroPricesSkulls { get; set; } = new()
        {
            ["Hogarth"] = 6000, ["Cygnus"] = 6500,
            ["Ivy"] = 9000, ["Smolder"] = 9000, ["Midnight"] = 9000, ["Stinkeye"] = 9000, ["Bloodspike"] = 9000, ["Dobbin"] = 9000,
            ["Zoey"] = 12000, ["Temper"] = 12000, ["Tundra"] = 12000, ["Oziel"] = 12000, ["Bionka"] = 12000,
            ["Yi-Lin"] = 12000, ["Deadeye"] = 12000, ["Brass"] = 12000,
        };
        // Store chests bought with gibs (Premium Shoppe). Traps/Parts chest price is from the wiki;
        // the vanity chests were sold for gold originally, these gib prices are ours.
        public uint GibsTrapsChest { get; set; } = 4000;
        public uint GibsPartsChest { get; set; } = 4000;
        public uint GibsGrandVanityChest { get; set; } = 2500;
        // Grand Vanity Chest: chance of an avatar, background or title instead of a skin or dye.
        public double ProfileVanityChance { get; set; } = 0.5;
        public uint GibsStarterVanityChest { get; set; } = 1500;
        public uint GibsCostumeChest { get; set; } = 3500;
        public uint StartSkulls { get; set; } = 1000;   // Skulls: upgrades (shown as SoftCurrency)
        public uint StartGold { get; set; } = 0;        // Gold: the old premium currency
        public uint StartGibs { get; set; } = 0;        // Gibs: from surplus cards

        // Skulls for a finished Survival match, by difficulty tier (Apprentice..Rift Lord); a loss gives half.
        public List<uint> SkullsPerWin { get; set; } = new() { 300, 450, 600, 750 };

        // Trap cards per chest draw, multiplied by the tier (1-4). Upgrades need e.g. 100 cards
        // (common) / 50 / 15 / 1 (epic) for tier 2, up to 1500 / 350 / 100 / 7 for tier 7.
        // Trap cards per chest draw, as in the original (wiki): a range per rarity (common, uncommon,
        // rare, epic). Higher chest tiers roll in the upper part of the range.
        public uint[] CardsMin { get; set; } = { 30, 15, 5, 1 };
        public uint[] CardsMax { get; set; } = { 100, 55, 20, 4 };
        // Chance weights for a draw. "Other" = parts, gear, guardians and traits.
        public double WeightCommon { get; set; } = 40;
        public double WeightUncommon { get; set; } = 25;
        public double WeightRare { get; set; } = 12;
        public double WeightEpic { get; set; } = 4;
        public double WeightOther { get; set; } = 5;
        // Duplicates: trap cards beyond tier 7, and repeat gear/guardians/traits/parts.
        // Gibs per surplus card of a tier 7 trap (original: common 1, uncommon 2, rare 15, epic 100).
        public uint[] GibsPerSurplusCardByRarity { get; set; } = { 1, 2, 15, 100 };
        public uint GibsPerDuplicate { get; set; } = 50;
        // Skulls for a finished quest: Daily, Easy, Medium, Hard.
        public uint[] QuestSkulls { get; set; } = { 300, 250, 500, 1000 };
        // Daily login rewards: skulls on normal days in week 1, 2, 3 and 4 (every 7th day is a chest).
        public uint[] LoginSkullsPerWeek { get; set; } = { 150, 200, 250, 300 };
        // Days of the login calendar that give a Consumable Chest of Sabotage cards instead of skulls
        // (wiki: 4 cards from a Daily Login; which days isn't known, these are ours).
        public uint[] LoginCardChestDays { get; set; } = { 4, 11, 18, 25 };
        public uint LoginCardChestCards { get; set; } = 4;
        // Tier chests sold for skulls in the Store's Chests tab: Apprentice, War Mage, Master, Rift Lord (0 = not sold).
        public uint[] TierChestSkulls { get; set; } = { 1000, 1500, 2000, 2500 };
        // Price of a single skin in skulls (hero card Skins button and the Skins tab; those only show
        // gold or skull prices); 0 = skins not sold.
        public uint SkinPriceSkulls { get; set; } = 4000;
        public uint[] TierUnlockLevels { get; set; } = { 8, 20, 40 };   // War Mage, Master, Rift Lord (wiki)
        public uint SkullsPerLevelUp { get; set; } = 250;                 // wiki
        // Consumables a new account starts with (item GUID -> count): one pack of Health and Mana Potions.
        public Dictionary<ulong, uint> StarterConsumables { get; set; } = new() { [100962] = 50, [101731] = 25 };
        public uint InfiniteGuardianPotionSkulls { get; set; } = 10000;   // was 1500 gold in the original Store
        // Par time for the time star, counted from the first wave (the game's own value without the original servers).
        public uint ParSeconds { get; set; } = 300;
        // Chance per match chest (Apprentice, War Mage, Master, Rift Lord) of a bonus skin or dye.
        public double[] VanityDropChance { get; set; } = { 0.02, 0.03, 0.04, 0.05 };
        public uint PartCopies { get; set; } = 3;
    }
    public ulong ConsumableCount { get; set; } = 99;

    // The Dashboard's data folder (contains Resources\DataMap.xml). The server reads the
    // game's own item list from here, so nothing from the game has to be copied around.
    // The game's Dashboard\Bin\SpitfireDashboard_Data folder. Empty = found automatically in your
    // Steam libraries (the installer fills it in).
    public string DashboardDataPath { get; set; } = "";

    // Game install that runs the matches. Empty = the install the Dashboard runs from (Steam).
    // Matches need our x3daudio1_7.dll in Binaries\Win64 (a port of trumank's omdu-hook): the
    // game only gives you your loadout's items when it hosts the match as a listen server.
    // SpitfireOMDU.exe unpacks SpitfireGame.upk and applies the host patch itself.
    public string MatchGameRoot { get; set; } = "";

    // How the game is started for a match. {map} = map file, {guid} = loadout section name.
    public string LaunchUrl { get; set; } = "{map}?listen?PlayerReadyCount=1?PlayerGUID={guid} --net_mode=ListenServer";

    // Trap tier in matches: false = each trap's own tier (what you upgraded it to),
    // true = the battleground's tier (Apprentice 1 ... Rift Lord 7), like Project Rechained.
    public bool UseBattlegroundTrapTier { get; set; } = false;
    // Weekly challenges change every Tuesday at 17:00. Put a challenge's name here (e.g. "One and Done")
    // to play that one instead; leave empty for the weekly rotation.
    public string WeeklyChallenge { get; set; } = "";

    // Player level inside matches. 0 = your account level. Any other value is used as-is.
    public uint MatchPlayerLevel { get; set; } = 0;

    // Bumped when a default changes, so existing config.json files get the new value once.
    public int ConfigVersion { get; set; } = 0;

    public static ServerConfig Current { get; private set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Load(string path)
    {
        if (File.Exists(path))
        {
            Current = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), Json) ?? new ServerConfig();
            Log.Info($"Settings loaded from {path}");
        }
        else
        {
            Current = new ServerConfig();
            Log.Info($"No settings file yet, created {path} with defaults");
        }
        if (Current.ConfigVersion < 2)
        {
            // Level 100 / Tier 7 left every hotbar slot locked; match Rechained's values instead.
            Current.UseBattlegroundTrapTier = true;
            Current.MatchPlayerLevel = 0;
            Current.ConfigVersion = 2;
        }
        if (Current.ConfigVersion < 3)
        {
            // Start as a beginner: level 1 and tier 1 traps everywhere.
            Current.TrapTier = 1;
            Current.ConfigVersion = 3;
        }
        Current.TrapTier = Math.Clamp(Current.TrapTier, 1, 7);
        if (Current.ConfigVersion < 5)
        {
            // Items from the loadout are only applied in listen-server mode (via the hook).
            var d = new ServerConfig();
            Current.MatchGameRoot = d.MatchGameRoot;
            Current.LaunchUrl = d.LaunchUrl;
            Current.ConfigVersion = 5;
        }
        if (Current.ConfigVersion < 6)
        {
            // Progression: matches use your own trap tiers and your account level.
            Current.UseBattlegroundTrapTier = false;
            Current.MatchPlayerLevel = 0;
            Current.ConfigVersion = 6;
        }
        if (Current.ConfigVersion < 7)
        {
            // Our own hook and unpacker: matches run from the Steam install, no Rechained copy.
            Current.MatchGameRoot = "";
            Current.ConfigVersion = 7;
        }
        if (Current.ConfigVersion < 8)
        {
            // Match skulls raised to the original pace (unless already changed by hand).
            if (Current.Progression.SkullsPerWin.SequenceEqual(new uint[] { 100, 150, 200, 250 }))
                Current.Progression.SkullsPerWin = new ServerConfig().Progression.SkullsPerWin;
            Current.ConfigVersion = 8;
        }
        if (Current.ConfigVersion < 9)
        {
            // Bonus skins/dyes from chests were too common: lower them (unless changed by hand).
            if (Current.Progression.VanityDropChance.SequenceEqual(new[] { 0.05, 0.08, 0.12, 0.15 }))
                Current.Progression.VanityDropChance = new ServerConfig().Progression.VanityDropChance;
            Current.ConfigVersion = 9;
        }
        if (Current.ConfigVersion < 10)
        {
            // Traps were only about half of chest draws: other items weigh less now (unless changed by hand).
            if (Current.Progression.WeightOther == 10) Current.Progression.WeightOther = new ServerConfig().Progression.WeightOther;
            Current.ConfigVersion = 10;
        }
        if (string.IsNullOrWhiteSpace(Current.DashboardDataPath) || !Directory.Exists(Current.DashboardDataPath))
        {
            string found = GameLocator.Find();
            if (found != null)
            {
                Log.Info($"Game found at {found}");
                Current.DashboardDataPath = found;
            }
            else Log.Error("Orcs Must Die! Unchained was not found in your Steam libraries. Set DashboardDataPath in config.json.");
        }
        // Write it back so new settings show up in the file for the player to edit.
        File.WriteAllText(path, JsonSerializer.Serialize(Current, Json));
    }
}
