OMDU REVIVAL
============

Brings back Orcs Must Die! Unchained with its full Dashboard (menus, Store, Workshop, loadouts,
heroes, chests, quests, daily rewards, guilds, chat) after the official servers closed on
8 April 2019. A small server plays the part of the old official one. One player runs it (the
host), alone or with friends connecting to it, and the host's PC also hosts the matches: in the
leader's game, or (optional) in a separate match server, as the original servers did.

This package contains only our own code. It changes your own Steam copy of the game, backs up
every game file it touches, and can be undone completely.


CONTENTS
  1. What you need
  2. Install and play alone
  3. Playing with friends
  4. Windows Defender
  5. Where things are saved
  6. Uninstall
  7. Troubleshooting
  8. What works, and known limits
  9. Licence


1. WHAT YOU NEED
----------------

- Windows and Steam.
- Orcs Must Die! Unchained. It is no longer in the Steam store and has no install button, but
  Steam still installs it for free: if Install.bat can't find the game, it opens Steam's install
  window for it (the same as opening steam://install/427270) and waits for the download (6 GB).
- Only on the PC that runs the server (the host): the .NET 10 Runtime (x64),
  https://dotnet.microsoft.com/download/dotnet/10.0 -> ".NET Runtime 10", Windows x64.
- Not together with Project Rechained. If you used it before, run Steam's
  "Verify integrity of game files" for the game first.


2. INSTALL AND PLAY ALONE
-------------------------

1. Extract this folder somewhere you will keep it (for example your Desktop). The server runs
   from this folder, so don't delete it after installing.
2. Run Install.bat.
   - It finds the game in your Steam libraries (any drive), or installs it through Steam, or
     lets you paste the game folder.
   - "How will you play?" -> type 1 (on this PC).
   - "Let friends connect?" -> n if you only play alone (you can run Install.bat again later).
   - The original game files are backed up to OrcsMustDieUnchained\OMDU-Revival-backup.
3. If Windows Defender complains about x3daudio1_7.dll, see section 4.
4. Run Play OMDU.bat. It opens the server window, then starts the game through Steam. Keep the
   server window open while you play.

The first match takes a little longer to start: the launcher unpacks the game's main package
(about 338 MB) once and keeps the original as a backup.


3. PLAYING WITH FRIENDS
-----------------------

One player is the host: their PC runs the server and hosts the matches. Everyone keeps their own
account, progress and loadouts on the host's server. Up to 3 players per match.

The easiest way to connect over the internet is Tailscale (free, https://tailscale.com). It puts
your PCs on a private network, so no router settings are needed.

The host:
  1. Installs Tailscale, signs in, and shares the PC with each friend: in the Tailscale admin
     console, Machines -> your PC -> "..." -> Share, then send the friend the invite link.
     (Or invite the friend to your tailnet.)
  2. Notes the PC's Tailscale address. It starts with 100. (Tailscale icon -> your PC).
  3. Runs Install.bat, types 1 (on this PC), and answers y to "Let friends connect".
  4. Runs Play OMDU.bat. When Windows Firewall asks about dotnet and SpitfireGame.exe, allows
     them (tick both private and public networks).

Each friend:
  1. Installs Tailscale, signs in, and accepts the host's share invite.
  2. Runs Install.bat, types 2 (join a friend), and enters the host's Tailscale address.
     Friends don't need .NET.
  3. Runs Play OMDU.bat while the host's server is running. The first time, the Dashboard asks
     for a name for your account.

On the same home network (LAN), no Tailscale needed:
  - The host runs Install.bat, types 1, answers y to "Let friends connect", and just presses
    Enter at the public IP question (that's only for friends over the internet). The server
    gives each player on your network the address they reached it at by itself.
  - Each friend runs Install.bat, types 2 and enters the host PC's local address (for example
    192.168.1.20; on the host, "ipconfig" in a command prompt shows it as IPv4 Address). The
    installer says "Found your friend's OMDU server" when it can reach it.
  - Windows Firewall on the host must allow dotnet and SpitfireGame.exe. If you clicked the
    prompt away, or Windows has your network set to Public, add allow rules for both or set the
    network to Private.

In the game:
  - Add each other as friends: Friends panel -> add by name.
  - Parties: "Invite to party" in the friends list makes a party of up to 3. When the party
    leader opens a map, the others join that lobby automatically. Party chat works in between.
  - The lobby leader invites friends from the friends list. When everyone is ready, the match
    starts on the host's PC and the friends' games connect to it.
  - Guilds, whispers, party chat and guild chat work between all players on the server.
  - Sabotage: see "Sabotage" below.

Without Tailscale (over the internet, ports forwarded):
  The host forwards these ports on the router to the host's PC: TCP 2302 (Dashboard) and TCP
  8302 (status and match reports), and UDP 7777, 7778, 7787 and 7788 (the matches themselves;
  the game sends match traffic over UDP). In
  server\config.json the host sets "ListenAddress": "0.0.0.0" and "PublicAddress" to the public
  IP address or a DNS name for it (Install.bat asks for it). Friends enter that address or name
  when they run Install.bat. Players on Tailscale or the same home network keep working as before.
  Anyone on the internet can then reach the server, so logins are checked (see section 5). Until
  you need more, it's wise to limit those Windows Firewall rules to your friends' IP addresses
  (the rule's Scope tab).

Match servers (optional, new): with "DedicatedMatches": true in server\config.json, the server
  starts a game server for every Survival, Endless, Chaos Trial and weekly challenge match, and
  every player, the leader included, joins it. Results come from that match server's own log, so
  no player's game can change them, and the match goes on when the leader leaves. It needs the
  game on the host's PC and about 1-2 GB of memory per match; up to 2 run at once
  (MaxDedicatedMatches), on ports 7777 and 7778.
  Sabotage on match servers too: also set "DedicatedSabotage": true. Each team then gets its own
  match server, the second on the first's port + 10 (7777 and 7787; a second Sabotage at the same
  time uses 7778 and 7788), and each team's result comes from its own server. To test alone, fill
  the teams with the "bots" admin command.

Sabotage (in testing):
  Two teams of 1 to 3 play the same map at the same time, each on its own copy of the map, and
  send minions and spells to each other with Sabotage cards. The team that holds out longer
  wins. Both teams' matches run on the host's PC: the host's game hosts the host's team, and a
  second, windowless copy of the game hosts the other team (port 7787).
  - The Sabotage tab opens at account level 5 (achievement "Sabotage 101").
  - Sabotage cards aren't put in a deck: during the match the game deals you a choice from
    every Sabotage card you own ("Choose consumables", with rerolls for coin), as in the
    original. The basic cards are free and never run out; the others are used up when played. You get them from a chest of cards after every Sabotage
    match (more for a win and a longer match) and from the Consumable Chest in the Store
    (6 cards, at least 2 rare or epic), and on days 4, 11, 18 and 25 of the daily login calendar
    (4 cards). Infinite versions of some cards are in the Store; others are achievement rewards.
    The rank achievements whose infinite card isn't in the game's files give 10 of the normal
    card instead (Forest Giants, Lyzander, Gaeadin, Scroll of the Empty Rift; Gnoll Hunters).
  - Create Game on the Sabotage tab, pick a map, invite friends, and pick a team on the team
    page. Launch needs at least one player in each team.
  - A win or loss changes your Sabotage rating (shown as Bronze 5 up to Diamond 1) and gives
    skulls. The Sabotage leaderboard and guild rankings use the rating.
  - Sabotage achievements: wins (with chests), ranks, and playing certain cards often (Tubifore,
    Swiftyhooves, The Bomb, Unstable Rift, Kobold Pups, Mercenary for Hire, Unchained Scroll),
    which gives the infinite version of that card.
  - Sabotage has had very little testing with real players yet.


Which version you have: the game window's title ends in "OMDU Revival <version>", and the
server says its version in the Global chat when you log in (or type /version in any chat).
They should match; if the game's is older, run Install.bat again from the new release.

4. WINDOWS DEFENDER
-------------------

x3daudio1_7.dll (put in the game's Binaries\Win64 folder) changes the game in memory so it can
host matches and send match results to the server. Antivirus programs sometimes flag files that
do that. Our source code is included (source\launcher\omdu_hook.c).

Don't turn Defender off. If it flags the file, allow only this one file:

  1. Check that the file is ours. Open PowerShell in the folder where the file is and run:
         Get-FileHash x3daudio1_7.dll
     The result must be exactly the fingerprint listed below. If it's different, don't allow it.
  2. Windows Security -> Virus & threat protection -> Protection history -> click the entry for
     x3daudio1_7.dll -> Actions -> Allow on device (or Restore).
  3. If it was removed, run Install.bat again to put it back.

SHA-256 fingerprints of the files in this package:
  x3daudio1_7.dll      5a29e04a7ae5980b3bbdd9be337f5c6e85ea27ac5bb7e3136db3db925279f189
  SpitfireOMDU64.exe   9DBEA591A1E6E12EA0B636DBCBE56C15CF67DA6871D97EA65382B9B51D9FB057
  SpitfireOMDU32.exe   8E1BDA745F9BEFF5A9B12CD2A2EC324FA7CC70B8A288DB9DCA9CD0ADABC3568F
(Install.bat copies SpitfireOMDU64.exe to the game as Binaries\Win64\SpitfireOMDU.exe.)


5. WHERE THINGS ARE SAVED
-------------------------

Everything is in the server folder of the host:
  - accounts.json       the accounts (one per Steam account), friends
  - player.json, decks.json    the first account's progress and loadouts
  - players\<number>\   every other account's progress and loadouts
  - guilds.json         guilds, invites and applications
  - config.json         settings: rewards, prices, drop chances, party size, and so on.
                        Created on the first start; the server writes every setting into it.
  - logs\               one log per server start

Back up the server folder to keep your progress.

Updating to a new version without losing progress:
  1. Close the server and the game. (Back up the server folder if you like.)
  2. Extract the new zip over your old OMDU-Revival folder and let it replace the files. The zip
     holds no saves (accounts.json, player.json, decks.json, players\, guilds.json, config.json),
     so yours stay as they are.
  3. Run Install.bat again: it puts the new game hook and launcher into the game.
  4. Start as usual.
If you extracted the new version to a different folder, copy those save files from the old
server folder into the new one before starting; otherwise the new server starts empty.

The server window takes a few commands (type them and press Enter; "help" lists them):
  online                          who is connected (account, IP, lobby)
  kick <name or number>           disconnect a player
  ban <name or number> [reason]   ban an account (disconnected now, refused at login); unban
  banip <ip>   unbanip <ip>       refuse / allow connections from an IP address
  bans                            list banned accounts and IPs
  skipprologue <name or number>   mark the Prologue and Survival tutorial done for a player
  unlockheroes <name or number>   unlock every hero for a player
  resetachievement <id> <name or number>   clear one achievement's progress for a player
  bots <yours> [theirs] [skill]   test: bot players in the next matches, on your team and the
                                  other Sabotage team, at difficulty 0-9: the bots' build coin
                                  x(0.5 + 0.5 x difficulty), so 1 normal, 2 x1.5, 4 x2.5, and
                                  their trap tiers: 0 all first tier, 1 the leader's own tiers
                                  and parts (a middle tier for traps the leader doesn't have),
                                  each step above one tier higher (up to the top). Bots bring
                                  their own trap deck (barricade, brimstone, tar, spikes, arrow
                                  wall, wall blades, ceiling ballista) and the leader's guardians
                                  (default 1, kept until changed; bots 0 = off; experimental)
  autotest <runs> [map]           test: bot-only Sabotage matches back to back (nobody joins; needs
                                  match servers and bots). With a map (e.g. BanquetHall) they start
                                  straight away; without, the next match you start runs them instead.
                                  Results in the server window and server\logs\autotest (autotest stop)
  accounts                        list the accounts on the server
  sabotage reset <account name>   clear that account's Sabotage rating
  sabotage reset all              the same for every account

Chat commands: type these in any chat box in the Dashboard (only you see them and the answer).
Only admins can use them: the accounts in config.json under ChatCommands.Admins, by account
number or name. Account 1, the first one made on the server (normally the host's), is the admin
to start with. Type /help for the list:
  /giveall                        every hero, item, skin and dye, traps at max tier, 99 of each
                                  consumable, and plenty of gold, skulls and gibs
  /giveall heroes|items|skins|vanity|traps|consumables|currency   just that part
  /givevanity <item> [player]     give an avatar, background, badge or title to a player (or
                                  yourself), e.g. /givevanity Streamer Friend One
  /gold <n>  /skulls <n>  /gibs <n>   add currency
  /level <n>                      set your account level
  /sabotage reset                 clear your Sabotage rating
  /reset all                      start your account over, Prologue included
  /reset keepprologue             start over, but keep the Prologue and tutorials done
  /version                        the server's OMDU Revival version (anyone can use it)
  /party <player name>            invite a friend to your party (anyone can use it; the same as the friends list's Invite to Party)
  /name <new name>                rename your own account: 3 to 16 letters, digits, spaces, _ or -
                                  (anyone can use it; restart the Dashboard to see it everywhere)
  /online  /kick  /ban  /unban  /banip  /unbanip  /bans  /skipprologue  /unlockheroes  /bots   the server window's commands above
  /reset achievements             clear all achievements and the counters only they use
                                  (ones for things you still have, like map stars, complete again)
                                  (both ask you to type the command again with "confirm"; they keep
                                  friends, guild and name, and save a backup of your old save as
                                  player.json.before-reset-<date> next to it; restart the Dashboard after)

Logins: every login must carry the Steam login ticket the Dashboard sends, signed by Steam, for
this game and for the Steam account it logs in as, so nobody can log in as someone else (this
includes logins from the host's own PC). Over the internet the ticket must also have been issued
to the IP address the login comes from; if a friend's IP changed, restarting Steam gets a new
ticket ("LoginIpMatch": false turns this part off). Nothing else is answered before a login.

Limits (config.json, "Limits"): a connection that sends junk, floods messages (more than 200 at
once or 20 a second; a Dashboard sends at most about 15), doesn't log in within 60 seconds or
goes silent for 3 minutes is disconnected. At most 5 connections per IP address (none for the
host's own PC) and 200 in all.

Steam achievements: set "SteamAchievements": true in server\config.json (and restart the
server) to unlock achievements you complete on your real Steam account too, as the original
servers did. The Dashboard unlocks them when you log in. Off by default, because Steam can't
undo an unlock, and everything the server counts as done unlocks, including what chat commands
like /level or /giveall gave you. To unlock only what you earn, turn it on after /reset all.
The six chest achievements (24 Karat and the like) were never Steam achievements.


6. UNINSTALL
------------

Run Uninstall.bat. It puts back every original game file and removes the launcher and hook.
Your progress in the server folder is kept. Steam's "Verify integrity of game files" also
restores the game.


7. TROUBLESHOOTING
------------------

- The Dashboard can't connect: the server window must be open (on the host). A friend can check
  the connection by opening http://<host's Tailscale address>:8302/ in a browser.
- A friend can't connect: both PCs must show as connected in Tailscale, the host must have
  answered y to "Let friends connect" (server\config.json: "ListenAddress": "0.0.0.0"), and
  Windows Firewall must allow dotnet on the host.
- The match doesn't start or ends at once: look at the files below and send them to whoever
  helps you.
- "Steam authentication failed" at login: the server log says why. Steam must be running; if your
  IP address changed, restart Steam. If the log says Steam issued the ticket to another address
  than the login comes from, a VPN or an internet provider that shares addresses can cause it:
  the host can set "LoginIpMatch": false in server\config.json. An account the host banned gets
  "Banned".
- The game crashes when loading or joining a match: in Steam, right-click the game -> Properties
  -> Installed Files -> "Verify integrity of game files", then try again (players have found
  missing game files this way). If the game only starts after a few tries, please send the logs
  below from right after a failed start, before trying again.
- Matches end in a disconnect, results go missing, or the server log shows "Access to the path ...
  is denied": the OMDU-Revival folder is probably on a Desktop or Documents folder that OneDrive
  syncs, or that Windows Security's "Controlled folder access" protects. Move the whole folder
  somewhere like C:\Games\OMDU-Revival and run Install.bat from there (Install.bat warns about this).
- To change your name: type /name <new name> in any chat box, or (with the server closed) change
  "Name" in server\accounts.json. "PlayerName" in config.json is only the first account's
  starting name and does nothing later.
- Match servers: the match server's log is
  Documents\My Games\Orcs Must Die Unchained\SpitfireGame\Logs\OMDUMatch_<number>.log, and its
  hook log Binaries\Win64\omdu_hook_server.txt. "DedicatedShowConsole": true shows its window.
- To change your answers (host/join, friend's address), run Install.bat again.

Logs:
  - Server:     server\logs\server-<date>.log
  - Launcher:   OrcsMustDieUnchained\Binaries\omdu_launcher.log
  - Hook:       OrcsMustDieUnchained\Binaries\Win64\omdu_hook.txt
  - Game:       Documents\My Games\Orcs Must Die Unchained\SpitfireGame\Logs\Launch.log
  - Dashboard:  OrcsMustDieUnchained\Dashboard\Bin\SpitfireDashboard_Data\output_log.txt


8. WHAT WORKS, AND KNOWN LIMITS
-------------------------------

Works:
  - Dashboard login, home page, profile, Workshop and loadouts.
  - Survival and Endless matches with your loadout, trap tiers and parts, alone or with friends.
  - Account XP and levels, map stars, best times, hero victories, level-up skulls.
  - Chests from matches, quests and daily logins, opened with the original animations.
  - The Store: heroes, tier chests, skins, vanity chests, Traps and Parts chests, consumables.
  - Trap upgrades, parts and gibs.
  - Daily quests and the daily login calendar.
  - Endless mode with wave stars and milestone rewards; the weekly challenges in rotation.
  - Achievements (124 of the 137 are tracked; the hook counts kills, hits, damage, pickups,
    ability uses and more in each match), title rewards and the post-match stats page.
  - Leaderboards: map (Survival and Endless) and weekly challenge boards rank every account on
    the server, separately for 1, 2 and 3 player matches, with the friends and guild filters and
    Find Me. Scores from before this version count as solo.
  - Profile items (avatars, backgrounds, badges, titles): the Standard and starter ones are
    free; Premium and event ones come from the Grand Vanity Chest (half the time instead of a
    skin or dye); some titles are achievement rewards; community, staff and founder items are
    given by an admin (/givevanity). What you had equipped before stays yours.
  - Consumables: potions and scrolls are bought in packs with skulls and used up in matches.
    New accounts start with 50 Health and 25 Mana Potions.
  - Multiplayer: accounts, friends, parties of up to 3, results for every player.
  - Guilds: found one for 1000 skulls, message of the day, description, invites, applications,
    officers, removing members, handing over leadership.
  - Chat: Global, Guild, Party, whispers, and the lobby chat. Chat isn't saved: only players
    online see it.
  - Chaos Trials: one free key per difficulty you have reached, keys from the Store (with two
    rerolls) and now and then after a won match. Each key is a run of up to 12 tiers on random
    maps with random conditions, and 3 lives. Winning a tier gives Chaos chests and moves the key
    up; the score adds up on the Chaos leaderboard. A party leader can play one of their keys
    with the party: everyone gets the chests, and the key (the leader's) changes once.

Known limits:
  - Sabotage is new and in testing (see section 3). Leaving a Sabotage match counts as a loss.
  - Chaos Keys are not part of the daily login rewards.
  - Achievements now count with the game's own counters. Many hero-specific ones (distances,
    ability counts) haven't been seen in a real match yet: tell us if one doesn't move.
  - Test bots ("bots" command) are for testing: only 8 heroes have bot behaviours in the game
    (Oziel, Zoey, Bionka, Blackpaw, Hogarth, Ivy, Smolder, Maximilian), and they fight well below
    a real player. They build a zigzag maze of barricades where the route narrows (growing it
    once its trap spots are full), traps in the order minions meet them, one guardian, close off
    a second way round from round 2, fight the wave around the maze, and the other team's bots
    send minion cards each round (no spells yet). Made for maps with one way in: on maps with
    several (Banquet Hall) they defend only one. They don't show on the in-game Tab screen.
  - Skin and dye preview videos are gone (they were streamed from the closed servers).
  - Values the original servers decided but we couldn't find (some prices, drop odds, quest
    rewards) are our best guesses. They can be changed in server\config.json.
  - Playing with friends over the internet is new and has had little testing, as are match
    servers (tested alone on one PC so far, Sabotage on match servers with test bots).


9. LICENCE
----------

OMDU Revival is free software under the GNU General Public License v3 (LICENSE.txt): anyone may
use, study, change and share it, as long as what they share stays under the same licence with
its source. It is free to use and always will be.

Credits and other licences: NOTICES.md. For contributors: source\BUILDING.md.
