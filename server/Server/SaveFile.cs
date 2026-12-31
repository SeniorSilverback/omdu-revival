// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
//
// Writes a save file through a temporary file, so a crash never leaves half a file. OneDrive can
// hold a synced file for a moment, so a refused write is tried again for a few seconds. If Windows
// keeps refusing (OneDrive, or Windows Security's "Controlled folder access" on Desktop and
// Documents), the error is logged with what to do and the server goes on: the data stays in memory
// and the next save that works writes it.
using System;
using System.IO;
using System.Threading;

namespace OMDU.Server;

public static class SaveFile
{
    static DateTime _warned;

    public static bool Write(string path, string text)
    {
        string tmp = path + ".tmp";
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.WriteAllText(tmp, text);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt < 10) { Thread.Sleep(300); continue; }
                Log.Error($"Could not save {path}: {e.Message}");
                if (DateTime.UtcNow - _warned > TimeSpan.FromMinutes(5))
                {
                    _warned = DateTime.UtcNow;
                    Log.Error("Windows refused to let the server save. If the OMDU-Revival folder is on a Desktop or in Documents " +
                              "synced by OneDrive, or protected by Windows Security's Controlled folder access, move the whole " +
                              "folder somewhere like C:\\Games\\OMDU-Revival and run Install.bat again from there.");
                }
                return false;
            }
        }
    }
}
