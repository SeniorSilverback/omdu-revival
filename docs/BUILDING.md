# Building and how it fits together

## Layout

| Folder | What it is |
|---|---|
| `server/Server` | The Dashboard server emulator (C#, .NET 10). Entry point `Program.cs`. |
| `server/TestClient` | A scripted fake Dashboard that logs in, plays a match, opens chests and buys from the Store. Use it to test the server without the game. |
| `launcher/SpitfireOMDU.c` | `SpitfireOMDU.exe`: the patched Dashboard starts it instead of the game. It unpacks `SpitfireGame.upk` once, applies the host patch, starts the match, reads the result from `Launch.log` and reports it to the server. |
| `launcher/omdu_hook.c` | `x3daudio1_7.dll`: lets the game host a match itself (listen server) so it applies your loadout (a C port of trumank's omdu-hook, MIT). It also writes the end-of-match stats and each hero death's consumable counters to `Launch.log`, keeps the Unchained meter's threshold in step, and tells the score bar about the final wave (events the host never got by replication). |
| `launcher/upk_unpack.h` | LZO package unpacker used by the launcher. |
| `tools/ilpatch.cs` | Small tool used to inspect and NOP IL in the Dashboard (used for the "video unavailable" popup). |
| `patches/Assembly-CSharp.patch` | Our changes to the Dashboard's `Assembly-CSharp.dll`, as `offset newbytes` lines plus the SHA-256 of the original and the result. Applied by `installer/tools/install.ps1`. |
| `installer/` | `Install.bat`, `Play OMDU.bat`, `Uninstall.bat` and their PowerShell scripts, as shipped in the release zip. |

## Game files are not included

The server is built against two of the game's own files and loads them from your install at
runtime (`GameLocator.cs`): `Assembly-CSharp.dll` (message definitions, namespace
`NetworkProtocols`) and `protobuf-net.dll`. To build, copy both from
`OrcsMustDieUnchained\Dashboard\Bin\SpitfireDashboard_Data\Managed` into `server/game-ref`, or pass
the folder:

    cd server/Server
    dotnet build -c Release -p:GameManaged="<...>\SpitfireDashboard_Data\Managed"

Use the original (unpatched) `Assembly-CSharp.dll` from the backup if possible.

## Server

Main parts of `server/Server`:

| File | What it does |
|---|---|
| `Program.cs`, `Connection.cs`, `Session.cs` | TCP 2302 (encrypted Dashboard protocol) and HTTP 8302 (status page, `/game-ended`). |
| `Handlers.cs` | Routes every Dashboard request; `LegacyHandlers.cs` answers the rest. |
| `Accounts.cs` | Accounts by Steam ID, nickname creation, who is online, per-account saves (`players/<n>`). |
| `PlayerState.cs`, `Decks.cs` | Progress and loadouts of the active account. |
| `Lobby.cs`, `GameLaunch.cs` | Lobbies and parties, writing each player's loadout into the game's ini, match results. |
| `Social.cs`, `Chat.cs` | Friends, presence, chat rooms. |
| `Guilds.cs`, `GuildMembership.cs` | Guilds, invites, applications, ranks. |
| `Chaos.cs`, `ChaosStore.cs` | Chaos Trials: keys and their rolls (from the game's own rules), playing a key, chests, leaderboard, buying and rerolling keys, keys found after matches. |
| `PostGame.cs`, `MatchStats.cs`, `Progression.cs` | Match rewards, XP and levels, the post-match stats page. |
| `Quests.cs`, `DailyLogin.cs`, `Achievements.cs`, `Challenges.cs`, `Consumables.cs` | Daily quests, login rewards, achievements, weekly challenges and leaderboards, potions and scrolls. |
| `GameData.cs` | Items, maps and other data read from the game itself. |

- .NET 10 SDK. No NuGet packages (`nuget.config` clears the sources on purpose).
- Run from the build folder: `dotnet OMDUServer.dll`. It listens on 127.0.0.1:2302 (Dashboard)
  and http://127.0.0.1:8302 (status page, and `/game-ended` for the launcher).
- Every message sent is serialized, read back and compared (`Log.CheckRoundTrip`). A mismatch is
  logged as an error, which catches wrong award types early.
- `keys/omdu_server_private.pem` is the key pair the patched Dashboard trusts (the public half is
  in the patch). It is not a secret: every install uses the same one.

## Test client

    cd server/TestClient
    dotnet build -c Release -p:GameManaged=...
    set OMDU_GAME_MANAGED=<...>\Managed
    dotnet bin/Release/net10.0/TestClient.dll <patched Assembly-CSharp.dll>

Start the server first. Its log then shows every step (purchases, chests, quests).

With a second argument it plays one side of a multiplayer test; run two at once against one server:
`--friend` (new account), `--party-leader` + `--party-friend`, `--guild-leader` + `--guild-member`,
`--chat-a` + `--chat-b`, `--chaos` (plays a key: win, loss, win), `--chaos-store` (buys and rerolls a key, then wins a
Survival match; set `Chaos.DropChancePercent` to 100 in the test server's config to see a key found).

## Launcher and hook (MinGW-w64)

    x86_64-w64-mingw32-gcc -O2 -municode -mwindows -I. SpitfireOMDU.c -o SpitfireOMDU64.exe -lws2_32 -lshell32
    i686-w64-mingw32-gcc   -O2 -municode -mwindows -I. SpitfireOMDU.c -o SpitfireOMDU32.exe -lws2_32 -lshell32
    x86_64-w64-mingw32-gcc -O2 -shared omdu_hook.c -o x3daudio1_7.dll

The hook checks the game's code at every address before patching, and does nothing on an unknown
build. The addresses are for the final Steam build.

## Logs

- Server: `server\logs\server-<date>.log` (every message in and out).
- Launcher: `OrcsMustDieUnchained\Binaries\omdu_launcher.log`.
- Hook: `OrcsMustDieUnchained\Binaries\Win64\omdu_hook.txt`.
- Game: `Documents\My Games\Orcs Must Die Unchained\SpitfireGame\Logs\Launch.log`.
- Dashboard: `...\Dashboard\Bin\SpitfireDashboard_Data\output_log.txt`.
