using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Titan.Util;

/// <summary>
/// Titan logger (v1.0.1 rebuild).
///
/// What v1.0.0 did wrong: every line went straight into an 800-line ring
/// buffer with no suppression. A WPF HwndHost build retry storm (395
/// identical exception pairs) flooded the in-app view and produced a
/// 3565-line / 384 KB log for one session. This rebuild keeps the Android
/// ring-buffer contract but adds the three things a real logger needs:
///
///  1. Repeated-event coalescing (NLog whenRepeated semantics): identical
///     lines (level+tag+message+exception type+top frames, 10 s window)
///     collapse into ONE live line with a growing "×N" counter; a
///     different line or window expiry closes the run with a summary.
///     Hard cap 500 per run (then a new run starts). The 395-fold storm
///     now costs 2 lines instead of 790.
///  2. File persistence with rotation: %LOCALAPPDATA%\Titan\logs\titan.log,
///     2 MB per file, newest 2 kept (timestamped rotation names), async
///     writer thread + 1 s flush, bounded queue that drops (and counts)
///     instead of blocking, sync FlushNow() on exit / before fatal boxes.
///  3. OBS-style session header (version, OS build, screens, CPU/RAM,
///     runtime, UI scale) so an attached log carries its own context.
/// </summary>
public static class AppLog
{
    private const int MaxLines = 800;          // ring buffer for the in-app view
    private const int RepeatWindowMs = 10_000; // same-key window (NLog default)
    private const int MaxRepeatsPerRun = 500;   // absolute storm cap
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private const int KeepFiles = 2;
    private const int QueueCap = 4096;

    private static readonly object Gate = new();
    private static readonly List<string> Lines = new();

    public static event Action? Changed;

    // ── repeat coalescing state (per-key run tracking, guarded by Gate) ────────
    private sealed class Run
    {
        public string FirstLine = "";
        public string Rendered = ""; // current ring text (FirstLine + ×N)
        public long LastStamp;
        public int Repeats;
    }

    /// <summary>Active runs keyed by dedup key — the v1.0.0 storm interleaved
    /// TWO different messages (MpvPanel error + unhandled UI exception), so a
    /// single "previous line" tracker never fired. Mirrors NLog's whenRepeated
    /// filter cache: per-key, time window, closing summary.</summary>
    private static readonly Dictionary<string, Run> _runs = new();
    private static long _droppedFromQueue;

    // ── async file writer ─────────────────────────────────────────────────────
    private static readonly BlockingCollection<string> FileQueue =
        new(new ConcurrentQueue<string>(), QueueCap);
    private static readonly Thread Writer;
    private static readonly object FileGate = new();
    private static string? _filePath;
    private static StreamWriter? _file;
    private static long _fileBytes;
    private static bool _headerWritten;

    public static string LogsDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan", "logs");

    static AppLog()
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            PruneOldFiles();
        }
        catch { /* read-only disk etc. — the ring buffer still works */ }
        Writer = new Thread(WriteLoop) { IsBackground = true, Name = "titan-logwriter" };
        Writer.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushNow();
    }

    private static string Stamp() => DateTime.Now.ToString("HH:mm:ss.fff");

    public static void I(string tag, string msg) => Add("I", tag, msg, null);
    public static void W(string tag, string msg) => Add("W", tag, msg, null);
    public static void W(string tag, string msg, Exception? ex) => Add("W", tag, msg, ex);
    public static void E(string tag, string msg) => Add("E", tag, msg, null);
    public static void E(string tag, string msg, Exception? ex) => Add("E", tag, msg, ex);

    private static string FormatEx(Exception? ex)
    {
        if (ex == null) return "";
        var chain = new StringBuilder();
        var c = ex; int depth = 0;
        while (c != null && depth < 4)
        {
            if (depth > 0) chain.Append(" <- ");
            chain.Append(c.GetType().Name).Append(": ").Append(c.Message);
            c = c.InnerException; depth++;
        }
        var frames = ex.StackTrace is { Length: > 0 } s
            ? " | frames: " + string.Join(" / ", s.Split('\n').Take(4))
            : "";
        return $" | {chain}{frames}";
    }

    /// <summary>Dedup key: level+tag+message, plus the exception TYPE and top 2
    /// frames (so the same site with different messages doesn't merge, but the
    /// same exception storming from one site does).</summary>
    private static string KeyOf(string level, string tag, string msg, Exception? ex)
    {
        var k = $"{level}|{tag}|{msg}";
        if (ex != null)
        {
            k += $"|{ex.GetType().FullName}";
            if (ex.StackTrace is { Length: > 0 } s)
                k += "|" + string.Join("§", s.Split('\n').Take(2));
        }
        return k.Length > 1000 ? k[..1000] : k; // NLog-style compare-length cap
    }

    private static void Add(string level, string tag, string msg, Exception? ex)
    {
        var body = FormatEx(ex);
        var line = $"[{Stamp()}] [{level}/{tag}] {msg}{body}";
        var key = KeyOf(level, tag, msg, ex);

        lock (Gate)
        {
            var now = Environment.TickCount64;
            ExpireRuns(now); // close any run whose window elapsed (summary line)

            if (_runs.TryGetValue(key, out var run) && now - run.LastStamp <= RepeatWindowMs)
            {
                run.Repeats++;
                run.LastStamp = now;
                if (run.Repeats <= MaxRepeatsPerRun)
                {
                    // live "×N" on the run's (single) ring line; the FILE gets the
                    // total in the closing summary (append-only stream) plus a
                    // periodic heartbeat so an app death mid-storm still shows it
                    run.Rendered = run.FirstLine + $"  ×{run.Repeats + 1}";
                    ReplaceInRing(run);
                    if (run.Repeats % 50 == 0) EnqueueFile(run.Rendered);
                }
                else
                {
                    // storm cap — close this run, restart counting on a fresh one
                    run.Rendered = run.FirstLine + $"  ×{run.Repeats + 1} (capped; counting restarted)";
                    ReplaceInRing(run);
                    EnqueueFile(run.Rendered);
                    _runs[key] = new Run { FirstLine = line, Rendered = line, LastStamp = now };
                    Lines.Add(line);
                    EnqueueFile(line);
                }
            }
            else
            {
                _runs[key] = new Run { FirstLine = line, Rendered = line, LastStamp = now };
                Lines.Add(line);
                EnqueueFile(line);
            }

            if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
        }

        Changed?.Invoke();
    }

    /// <summary>Close runs whose 10 s window elapsed — emits the
    /// "repeated ×N" summary into ring AND file (NLog whenRepeated semantics).</summary>
    private static void ExpireRuns(long now)
    {
        List<KeyValuePair<string, Run>>? expired = null;
        foreach (var kv in _runs)
        {
            if (now - kv.Value.LastStamp > RepeatWindowMs)
                (expired ??= new List<KeyValuePair<string, Run>>()).Add(kv);
        }
        if (expired is null) return;
        foreach (var kv in expired)
        {
            _runs.Remove(kv.Key);
            var run = kv.Value;
            if (run.Repeats == 0) continue;
            var head = run.FirstLine[..Math.Min(run.FirstLine.Length, 120)];
            var summary = $"{head}…  [repeated ×{run.Repeats + 1} within {RepeatWindowMs / 1000} s]";
            ReplaceInRing(run, summary);
            EnqueueFile(summary);
        }
    }

    /// <summary>Replace a run's rendered line in the ring (in-place ×N update;
    /// the line is matched by the run's unique first-line prefix — any ×N variant
    /// of it counts. If it scrolled out of the ring, re-append it).</summary>
    private static void ReplaceInRing(Run run, string? with = null)
    {
        var text = with ?? run.Rendered;
        run.Rendered = text;
        for (var i = Lines.Count - 1; i >= 0; i--)
        {
            var l = Lines[i];
            if (l == run.FirstLine || l.StartsWith(run.FirstLine, StringComparison.Ordinal))
            {
                Lines[i] = text;
                return;
            }
        }
        // scrolled out (ring trimmed) — re-append so the run stays visible
        Lines.Add(text);
    }

    // ── public API (unchanged surface) ──────────────────────────────────────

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
        lock (Gate)
        {
            Lines.Clear();
            _runs.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>The log file path (for the Logs screen and bug reports).</summary>
    public static string? FilePath => _filePath;

    /// <summary>Queue-dropped line count since process start (never blocks the UI).</summary>
    public static long Dropped => _droppedFromQueue;

    // ── session header ───────────────────────────────────────────────────────

    /// <summary>OBS-style session header — call once at startup AFTER the window
    /// exists (so DPI/scale are real). Written to file + ring buffer.</summary>
    public static void SessionHeader(string extra = "")
    {
        var sb = new StringBuilder();
        sb.Append($"==== Titan {AppVersion} session start {DateTime.Now:yyyy-MM-dd HH:mm:ss} ====");
        try { sb.Append($" | {Environment.OSVersion.VersionString}").Append($" {(Environment.Is64BitProcess ? "x64" : "x86")}"); } catch { }
        try { sb.Append($" | CLR {Environment.Version}"); } catch { }
        try { sb.Append($" | CPU threads {Environment.ProcessorCount}, RAM {UiScale.TotalRamMb()} MB"); } catch { }
        try { sb.Append($" | screens {UiScale.ScreenInfoText()}"); } catch { }
        try { sb.Append($" | UI scale {Math.Round(UiScale.Current * 100)}%"); } catch { }
        if (extra.Length > 0) sb.Append(" | ").Append(extra);
        var line = sb.ToString();
        lock (Gate)
        {
            Lines.Add(line);
        }
        EnqueueFile(line, forceHeader: true);
        Changed?.Invoke();
    }

    public static string AppVersion
    {
        get
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                return v is null ? "?" : v.ToString(3);
            }
            catch { return "?"; }
        }
    }

    // ── file writer ─────────────────────────────────────────────────────────

    private static void EnqueueFile(string line, bool forceHeader = false)
    {
        if (forceHeader) _headerWritten = false; // re-emit on rotation/new session
        if (!FileQueue.TryAdd(line))
            Interlocked.Increment(ref _droppedFromQueue); // bounded: drop, never block
    }

    private static void WriteLoop()
    {
        while (!FileQueue.IsCompleted)
        {
            try
            {
                if (FileQueue.TryTake(out var line, 1000))
                    WriteLines(line);
                else
                    FlushFile(); // idle tick — keep the file warm for attachment
            }
            catch (ObjectDisposedException) { return; }
            catch (IOException) { /* disk hiccup — retry next tick */ }
            catch { /* never let the logger kill the app */ }
        }
    }

    private static void WriteLines(string line)
    {
        lock (FileGate)
        {
            try
            {
                EnsureFile(header: !_headerWritten);
                _headerWritten = true;
                _file?.WriteLine(line);
                _fileBytes += Encoding.UTF8.GetByteCount(line) + 2;
                if (_fileBytes >= MaxFileBytes) Rotate();
            }
            catch { /* read-only disk etc. */ }
        }
    }

    private static void EnsureFile(bool header)
    {
        if (_file != null) return;
        var path = Path.Combine(LogsDir, "titan.log");
        _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = false,
        };
        _filePath = path;
        _fileBytes = new FileInfo(path).Length;
        if (header)
        {
            var banner = $"==== Titan {AppVersion} log (rotated) {DateTime.Now:yyyy-MM-dd HH:mm:ss} — app version {AppVersion}, process {Environment.ProcessId} ====";
            _file.WriteLine(banner);
            _fileBytes += Encoding.UTF8.GetByteCount(banner) + 2;
        }
    }

    private static void Rotate()
    {
        try { _file?.Flush(); } catch { }
        try { _file?.Dispose(); } catch { }
        _file = null;
        // ms-precision timestamped rotation name (two rotations inside one
        // second must not collide) — no rename-chain of old files
        var rotated = Path.Combine(LogsDir, $"titan-{DateTime.Now:yyyyMMdd-HHmmssfff}.log");
        try
        {
            if (File.Exists(_filePath)) File.Move(_filePath!, rotated);
        }
        catch { }
        _headerWritten = false; // fresh file gets a fresh banner
        PruneOldFiles();
    }

    private static void FlushFile()
    {
        lock (FileGate)
        {
            try { _file?.Flush(); } catch { }
        }
    }

    private static void PruneOldFiles()
    {
        try
        {
            var olds = new DirectoryInfo(LogsDir)
                .EnumerateFiles("titan-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(KeepFiles)
                .ToList();
            foreach (var f in olds) f.Delete();
        }
        catch { }
    }

    /// <summary>Synchronous flush (App exit, before a fatal MessageBox). Idempotent.</summary>
    public static void FlushNow()
    {
        try
        {
            lock (FileGate)
            {
                _file?.Flush();
            }
            while (FileQueue.TryTake(out var line))
                WriteLines(line);
            lock (FileGate) { try { _file?.Flush(); } catch { } }
        }
        catch { }
    }
}
