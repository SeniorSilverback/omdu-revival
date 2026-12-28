// Console + file logging. Every message in and out is written with all its fields, so a log
// from a real run shows exactly what the Dashboard asked for and what it got back.
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkProtocols;

namespace OMDU.Server;

public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter _file;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        MaxDepth = 16,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
    };

    public static void Init(string dir)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"server-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
        _file = new StreamWriter(path) { AutoFlush = true };
        Info($"Logging to {path}");
    }

    public static void Info(string text) => Write("INFO ", text, ConsoleColor.Gray);
    public static void Warn(string text) => Write("WARN ", text, ConsoleColor.Yellow);
    // a line meant to stand out in the server window (e.g. an autotest series finished)
    public static void Notice(string text) => Write("INFO ", text, ConsoleColor.Green);
    public static void Error(string text) => Write("ERROR", text, ConsoleColor.Red);

    public static void Message(string dir, BotNetMessage m) =>
        Write(dir == "IN " ? "<-   " : "  -> ", m.GetType().Name, dir == "IN " ? ConsoleColor.Cyan : ConsoleColor.Green, Dump(m));

    public static void Unhandled(BotNetMessage m) =>
        Write("TODO ", "No handler for " + m.GetType().Name, ConsoleColor.Magenta, Dump(m));

    // Decodes an outgoing message the way the Dashboard will and warns when the result differs
    // from what we meant to send (for example a field type that is silently written as null).
    public static void CheckRoundTrip(BotNetMessage sent, byte[] bytes)
    {
        try
        {
            BotNetMessage back = MessageUtil.Deserialize(bytes);
            string a = Dump(sent), b = back == null ? "(unreadable)" : Dump(back);
            if (a == b) return;
            int i = 0;
            while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
            int from = Math.Max(0, i - 80);
            Warn($"{sent.GetType().Name} will not arrive as sent. Differs at: ...{a.Substring(from, Math.Min(160, a.Length - from))}");
        }
        catch (Exception e) { Warn($"{sent.GetType().Name} could not be decoded again: {e.Message}"); }
    }

    private static string Dump(BotNetMessage m)
    {
        try { return JsonSerializer.Serialize(m, m.GetType(), Json); }
        catch (Exception e) { return "(could not dump: " + e.Message + ")"; }
    }

    private static void Write(string level, string text, ConsoleColor color, string detail = null)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {level} {text}";
        lock (Gate)
        {
            Console.ForegroundColor = color;
            Console.WriteLine(line);
            Console.ResetColor();
            _file?.WriteLine(detail == null ? line : line + "  " + detail);
        }
    }
}
