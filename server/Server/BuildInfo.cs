// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// The release this server belongs to: in its window title, its log and the /version chat command.
// The hook has the same number (OMDU_VERSION in launcher/omdu_hook.c), shown in the game's window
// title, so players can check both match. Raise both with each release.
namespace OMDU.Server;

public static class BuildInfo
{
    public const string Version = "0.4.13";
}
