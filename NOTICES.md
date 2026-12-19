# Credits and licences

OMDU Revival is licensed under the GNU General Public License v3 or later (`LICENSE.txt`).
The parts below keep their own notices.

**Orcs Must Die! Unchained** belongs to Robot Entertainment. This package contains none of the
game's files: it patches your own copy, and the server reads the game's own data from your install.
You need a Steam copy of the game to use it.

## omdu-hook (MIT)

`x3daudio1_7.dll` (`source/launcher/omdu_hook.c`) is a C port of omdu-hook by Truman Kilen,
https://github.com/trumank/omdu-hook

    Copyright (c) 2024 Truman Kilen

    Permission is hereby granted, free of charge, to any person obtaining a copy of this software
    and associated documentation files (the "Software"), to deal in the Software without
    restriction, including without limitation the rights to use, copy, modify, merge, publish,
    distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the
    Software is furnished to do so, subject to the following conditions:

    The above copyright notice and this permission notice shall be included in all copies or
    substantial portions of the Software.

    THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING
    BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
    NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM,
    DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
    OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

## Project Rechained data (GPLv3)

`server/Data/battlegrounds.json` (map line-up, starting coin, trap caps, waves) and
`server/Data/skins.json` (skin class names) come from Project Rechained
(TimeMaster18/OMDU-SinglePlayer), licensed under the GNU GPL v3, the same licence as this project.

## DK's OMDUWorld (GPLv3)

The Chaos Trials work in `launcher/omdu_hook.c` follows findings from DK's OMDUWorld project,
licensed under the GNU GPL v3: replaying the host hero's early "pawn spawned" event once the
modifiers are set, and letting trap price changes run on the host. Their Chaos research also
guides the server's key rules.

The Sabotage work (in progress) follows their findings too: calling the game's own head-to-head
start-up (RSingletonManager.InitHeadToHead), the addresses for the dedicated server loop that the
retail game is missing, and the format of the Sabotage card lists. The 15 Sabotage maps and their
four groups (`server/Server/GameData.cs`) are as their project recovered them.

## OMDUC_EMU_CSharp (Unlicense)

`source/server/Server/LegacyHandlers.cs` is ported from pnill/OMDUC_EMU_CSharp, released into
the public domain (Unlicense).

## Information sources

The Orcs Must Die! Unchained wiki (orcsmustdieunchained.fandom.com) for chest contents, prices and
card amounts.
