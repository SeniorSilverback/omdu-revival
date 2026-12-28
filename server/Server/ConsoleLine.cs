// SPDX-License-Identifier: GPL-3.0-or-later
// Part of OMDU Revival. Free software: see LICENSE.txt.

using System;
using System.IO;
using System.Text;

namespace OMDU.Server;

// The line you type into the server window stays at the bottom: anything the server prints goes
// above it, and what you had typed is drawn again underneath (before, a log line landed in the
// middle of a half-typed command and split it).
public static class ConsoleLine
{
    private static readonly object Gate = new();
    private static TextWriter _out;
    private static readonly StringBuilder Typed = new();
    private static bool _active;

    public static void Install()
    {
        if (_out != null) return;
        _out = Console.Out;
        Console.SetOut(new Wrap());
    }

    // The whole line is wiped (not only what we think is on it: a stray prompt left two letters
    // behind, "BanquetHallll"), and the prompt always starts at the line's beginning.
    private static void Clear()
    {
        if (!_active) return;
        int width = 80;
        try { width = Math.Max(10, Console.BufferWidth - 1); } catch { }
        _out.Write("\r" + new string(' ', width) + "\r");
    }

    private static void Redraw()
    {
        if (!_active) return;
        Console.ResetColor();
        _out.Write("\r> " + Typed);
        _out.Flush();
    }

    // One typed line, read key by key so the server's own output can be drawn above it.
    public static string ReadLine()
    {
        lock (Gate) { _active = true; Redraw(); }
        while (true)
        {
            ConsoleKeyInfo k = Console.ReadKey(true);
            lock (Gate)
            {
                if (k.Key == ConsoleKey.Enter)
                {
                    string s = Typed.ToString();
                    Clear();
                    _out.WriteLine("> " + s);
                    Typed.Clear();
                    Redraw();
                    return s;
                }
                if (k.Key == ConsoleKey.Backspace) { if (Typed.Length > 0) { Typed.Length--; _out.Write("\b \b"); } }
                else if (k.Key == ConsoleKey.Escape) { Clear(); Typed.Clear(); Redraw(); }
                else if (!char.IsControl(k.KeyChar)) { Typed.Append(k.KeyChar); _out.Write(k.KeyChar); }
                _out.Flush();
            }
        }
    }

    // Everything printed goes through here: whole lines above the typed line.
    private sealed class Wrap : TextWriter
    {
        private readonly StringBuilder _pending = new();
        public override Encoding Encoding => _out.Encoding;

        public override void Write(char c)
        {
            lock (Gate)
            {
                if (c == '\n')
                {
                    Clear();
                    _out.WriteLine(_pending.ToString().TrimEnd('\r'));
                    _pending.Clear();
                    Redraw();
                }
                else _pending.Append(c);
            }
        }

        public override void Write(string s)
        {
            if (s == null) return;
            lock (Gate) foreach (char c in s) Write(c);
        }

        public override void WriteLine(string s)
        {
            lock (Gate) { Write(s); Write('\n'); }
        }

        public override void Flush() { lock (Gate) _out.Flush(); }
    }
}
