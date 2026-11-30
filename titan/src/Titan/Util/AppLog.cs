using System.Text;

namespace Titan.Util;

/// <summary>
/// In-memory ring-buffer logger (ported from LoLTube util/AppLog.kt).
/// Max 800 lines, thread-safe, powers the in-app Logs screen.
/// </summary>
public static class AppLog
{
    private const int MaxLines = 800;
    private static readonly object Gate = new();
    private static readonly List<string> Lines = new();

    public static event Action? Changed;

    private static string Stamp() => DateTime.Now.ToString("HH:mm:ss.fff");

    public static void I(string tag, string msg) => Add("I", tag, msg, null);
    public static void W(string tag, string msg) => Add("W", tag, msg, null);
    public static void W(string tag, string msg, Exception? ex) => Add("W", tag, msg, ex);
    public static void E(string tag, string msg) => Add("E", tag, msg, null);
    public static void E(string tag, string msg, Exception? ex) => Add("E", tag, msg, ex);

    private static void Add(string level, string tag, string msg, Exception? ex)
    {
        var line = $"[{Stamp()}] [{level}/{tag}] {msg}";
        if (ex != null)
        {
            // Cause chain up to 4 levels + top 6 stack frames.
            var chain = new StringBuilder();
            var c = ex; int depth = 0;
            while (c != null && depth < 4)
            {
                if (depth > 0) chain.Append(" <- ");
                chain.Append(c.GetType().Name).Append(": ").Append(c.Message);
                c = c.InnerException; depth++;
            }
            line += $" | {chain}";
            var s = ex.StackTrace;
            if (!string.IsNullOrEmpty(s)) line += $" | frames: {string.Join(" / ", s.Split('\n').Take(6))}";
        }
        lock (Gate)
        {
            Lines.Add(line);
            if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
        }
        Changed?.Invoke();
    }

    public static string Dump()
    {
        lock (Gate) return string.Join("\n", Lines);
    }

    public static IReadOnlyList<string> Snapshot()
    {
        lock (Gate) return Lines.ToList();
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
        Changed?.Invoke();
    }
}
