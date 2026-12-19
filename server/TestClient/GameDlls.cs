// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.
// Loads the game's Assembly-CSharp.dll / protobuf-net.dll (not shipped) from the folder given in
// OMDU_GAME_MANAGED, or from next to the test client.
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

static class GameDlls
{
    [ModuleInitializer]
    internal static void Init() => AssemblyLoadContext.Default.Resolving += (ctx, name) =>
    {
        foreach (string dir in new[] { Environment.GetEnvironmentVariable("OMDU_GAME_MANAGED"), AppContext.BaseDirectory })
        {
            string f = dir == null ? null : Path.Combine(dir, name.Name + ".dll");
            if (f != null && File.Exists(f)) return ctx.LoadFromAssemblyPath(f);
        }
        return null;
    };
}
