# OMDU Revival

Brings back **Orcs Must Die! Unchained** with its full original Dashboard (menus, Store,
Workshop, loadouts, heroes, chests, quests, daily rewards, guilds, chat) after the official
servers closed in April 2019.

A small server plays the part of the old official one. It runs on your own PC, alone or with
friends connecting to it, and the host's game hosts the matches. OMDU Revival patches your own
Steam copy of the game, backs up every file it changes, and can be undone completely.
**This repository contains none of the game's files.**

## Playing

Download `OMDU-Revival.zip` from the [Releases](../../releases) page, extract it and run
`Install.bat`. The full player guide, including playing with friends and Windows Defender, is in
[docs/PLAYER-README.txt](docs/PLAYER-README.txt).

## What works

- Dashboard login, profile, Workshop and loadouts; Survival and Endless matches with your loadout
- Account levels, map stars, hero unlocks, skins, dyes, trap upgrades, parts and gibs
- Chests, daily quests, daily login rewards, achievements, weekly challenges, leaderboards
- The Store, including consumables that are used up in matches
- Multiplayer: accounts, friends, parties of up to 3, guilds, chat
- Chaos Trials (solo): keys with the game's own random maps and conditions, tiers, lives, Chaos
  chests, the Chaos leaderboard, keys from the Store with rerolls, and keys found after matches
- Sabotage (in testing): teams, both teams' servers on the leader's PC, Sabotage cards in the deck,
  results per team, ranks from Bronze 5 to Diamond 1, player and guild leaderboards

Not done yet: Chaos Trials with friends. Sabotage has only been tested on one PC so far.

## Building

See [docs/BUILDING.md](docs/BUILDING.md). In short: the server is C# (.NET 10) in `server/`,
the launcher and game hook are C (MinGW) in `launcher/`, and the installer scripts are in
`installer/`.

## Licence

GNU General Public License v3 (see [LICENSE.txt](LICENSE.txt)). Credits and other licences:
[NOTICES.md](NOTICES.md).

Orcs Must Die! Unchained belongs to Robot Entertainment. This is an unofficial fan project.
