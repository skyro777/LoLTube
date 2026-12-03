using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Titan.Util;

namespace Titan.Util;

// ─────────────────────────────────────────────────────────────────────────────
// v1.3.0 — THE "DEBUG APP" BUILD-IN: a freeze can never again be invisible.
//
// History: v1.1.0's black screen and v1.2.0's whole-app freeze at "loading
// playback" were both reported as "I couldn't even access the log". The log
// FILE already survives freezes (titan-logwriter is an independent thread that
// keeps flushing while the UI is dead) — what was missing was (a) anyone
// KNOWING that, (b) a detector that writes "UI FROZEN, here is the stack and
// a dump" while it happens, and (c) a self-exit so a wedged app doesn't leave
// the user staring at a dead window.
//
// Design (verified against Microsoft docs + the goldshtn/minidumper pattern):
//   • Heartbeat: a DispatcherTimer at Background priority — it ticks ONLY
//     when the Dispatcher is idle, so it stops beating exactly when the UI
//     thread is busy or blocked.
//   • Watchdog: a DEDICATED thread (not a thread-pool thread — the pool may
//     be starved precisely when the app is sick) compares wall-clock time
//     against the last beat.
//   • On freeze (> FreezeSeconds): log a FATAL line, write a stack-class
//     minidump of the WHOLE process (dbghelp MiniDumpWriteDump — every
//     thread's stack, including the stuck UI thread), attempt a managed
//     snapshot of the UI thread via a Dispatcher probe, and write a
//     FREEZE-REPORT.txt next to the log so the user has one obvious file.
//   • Still frozen after KillSeconds: flush the log and self-terminate — the
//     v1.3.0 threading fixes make a UI-thread block > 2 s impossible by
//     construction, so a 60 s wedge is by definition unrecoverable.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// UI-thread hang detector: heartbeat on the Dispatcher, watchdog on its own
/// thread, automatic minidump + freeze report, and a final self-exit.
/// Create once at startup (App.OnStartup), never dispose.
/// </summary>
public sealed class UiHangWatchdog
{
    private const string Tag = "Watchdog";

    /// <summary>UI considered frozen when the Dispatcher missed this many seconds.</summary>
    private const int FreezeSeconds = 10;

    /// <summary>Hard limit: a UI thread wedged this long is declared unrecoverable.</summary>
    private const int KillSeconds = 60;

    /// <summary>Minidump flavour: stacks + thread/handle info, no full heap
    /// (a full dump of .NET + WebView2 can be hundreds of MB; the stacks are
    /// what pinpoint a freeze).</summary>
    private const MiniDumpType DumpFlags =
        MiniDumpType.MiniDumpWithThreadInfo |
        MiniDumpType.MiniDumpWithHandleData |
        MiniDumpType.MiniDumpWithUnloadedModules |
        MiniDumpType.MiniDumpIgnoreInaccessibleMemory;

    private long _lastBeatMs = Environment.TickCount64;   // Interlocked-accessed (C# forbids volatile long)
    private DispatcherTimer? _beat;
    private readonly Thread _thread = new(WatchLoop)
    {
        IsBackground = true,
        Name = "Titan-hang-watchdog",
    };

    private static UiHangWatchdog? _instance;

    /// <summary>Install the watchdog. Safe to call once, from the UI thread.</summary>
    public static void Install()
    {
        if (_instance != null) return;
        _instance = new UiHangWatchdog();
        _instance.Start();
        AppLog.I(Tag, $"UI hang watchdog armed (freeze >{FreezeSeconds}s → dump + report; >{KillSeconds}s → self-exit)");
    }

    private void Start()
    {
        // Heartbeat ON the UI thread at Background priority: runs only when
        // the Dispatcher is idle → stops beating exactly when the UI is blocked.
        _beat = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _beat.Tick += (_, _) => Interlocked.Exchange(ref _lastBeatMs, Environment.TickCount64);
        _beat.Start();
        _thread.Start();
    }

    private static void WatchLoop()
    {
        var loggedOnce = false;          // "UI FROZEN" line written
        var dumped = false;              // minidump written
        var killLogged = false;         // pre-termination line written
        var frozenSinceMs = 0L;

        while (true)
        {
            Thread.Sleep(1000);
            var nowMs = Environment.TickCount64;
            var lastBeat = _instance == null ? nowMs : Interlocked.Read(ref _instance._lastBeatMs);
            var silentForMs = nowMs - lastBeat;

            if (silentForMs < FreezeSeconds * 1000)
            {
                if (loggedOnce)
                {
                    AppLog.I(Tag, $"UI recovered (was frozen {(nowMs - frozenSinceMs) / 1000.0:0}s)");
                    loggedOnce = false;
                    dumped = false;
                    killLogged = false;
                }
                continue;
            }

            if (!loggedOnce)
            {
                frozenSinceMs = nowMs - silentForMs;
                loggedOnce = true;
                AppLog.E(Tag,
                    $"UI FROZEN — no Dispatcher heartbeat for {silentForMs / 1000.0:0}s " +
                    $"(stuck since ~{Environment.TickCount64 - silentForMs}) — capturing diagnostics");
            }

            if (!dumped)
            {
                dumped = true;
                var dir = AppLog.LogsDir;
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var dumpPath = Path.Combine(dir, $"titan-hang-{stamp}.dmp");
                try
                {
                    Directory.CreateDirectory(dir);
                    if (MiniDumper.TryWrite(dumpPath, DumpFlags))
                    {
                        AppLog.E(Tag, "minidump written (ALL thread stacks incl. the stuck UI thread): " + dumpPath);
                        WriteFreezeReport(dir, dumpPath, silentForMs);
                    }
                    else
                    {
                        AppLog.E(Tag, "minidump could not be written — UI stack snapshot only");
                        WriteFreezeReport(dir, "", silentForMs);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.E(Tag, "hang diagnostics failed: " + ex.Message, ex);
                }

                // Managed snapshot of the (probably blocked) UI thread: post at
                // Send priority with a deadline — if the Dispatcher pumps at all we
                // get the stack; if not, the timeout proves it is fully wedged.
                var uiStack = ProbeUiStack();
                AppLog.E(Tag, "UI thread stack snapshot: " + uiStack);
            }

            if (silentForMs >= KillSeconds * 1000 && !killLogged)
            {
                killLogged = true;
                AppLog.E(Tag,
                    $"UI frozen for {silentForMs / 1000.0:0}s (> {KillSeconds}s) — unrecoverable; " +
                    "self-terminating so Titan can be restarted cleanly. The log + dump + FREEZE-REPORT.txt " +
                    $"are saved under {AppLog.LogsDir}");
                AppLog.FlushNow();
                Environment.Exit(3);   // distinct exit code: "terminated by hang watchdog"
            }
        }
    }

    /// <summary>Best-effort managed stack of the UI thread via a Dispatcher probe.</summary>
    private static string ProbeUiStack()
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null) return "(no Dispatcher)";
            var op = dispatcher.BeginInvoke(
                new Func<string>(() => Environment.StackTrace),
                DispatcherPriority.Send);
            var status = op?.Wait(TimeSpan.FromSeconds(3)) ?? DispatcherOperationStatus.Aborted;
            if (status == DispatcherOperationStatus.Completed)
            {
                var s = op!.Result as string ?? "";
                // first 12 frames are enough to name the blocking call
                var lines = s.Split('\n');
                return string.Join(" | ", lines.Take(14));
            }
            return "(no response to a Send-priority probe within 3 s — Dispatcher fully blocked)";
        }
        catch (Exception ex)
        {
            return "(stack probe failed: " + ex.GetType().Name + ")";
        }
    }

    /// <summary>The one file a user (or we) should look at after a freeze: names
    /// the log, the dump and the app version in plain text.</summary>
    private static void WriteFreezeReport(string dir, string dumpPath, long silentForMs)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("TITAN FREEZE REPORT");
            sb.AppendLine("==================");
            sb.AppendLine($"Time            : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"App version     : Titan {AppLog.AppVersion}");
            sb.AppendLine($"OS              : {Environment.OSVersion}");
            sb.AppendLine($"Frozen for      : {silentForMs / 1000.0:0} s (UI thread not pumping)");
            sb.AppendLine();
            sb.AppendLine($"Full log        : {Path.Combine(dir, "titan.log")}");
            if (dumpPath.Length > 0)
                sb.AppendLine($"Thread dump     : {dumpPath}  (open in WinDbg/VS — the UI thread's frame names the blocking call)");
            sb.AppendLine("mpv diag logs   : %TEMP%\\Titan\\mpv-diag\\mpv-*.log");
            sb.AppendLine();
            sb.AppendLine("What to do: send the folder %LOCALAPPDATA%\\Titan\\logs (this report, " +
                         "titan.log, the .dmp) back for analysis. If Titan self-terminated, " +
                         "just restart it — the freeze is captured above.");
            File.WriteAllText(Path.Combine(dir, "FREEZE-REPORT.txt"), sb.ToString());
            AppLog.E(Tag, "freeze report written: " + Path.Combine(dir, "FREEZE-REPORT.txt"));
        }
        catch (Exception ex)
        {
            AppLog.E(Tag, "freeze report write failed: " + ex.Message);
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// MiniDumpWriteDump (dbghelp.dll) — the same P/Invoke used by goldshtn/minidumper.
// dbghelp is not thread-safe across concurrent callers; this app only ever
// dumps from the single watchdog thread.
// ─────────────────────────────────────────────────────────────────────────────

public enum MiniDumpType : uint
{
    MiniDumpNormal = 0x00000000,
    MiniDumpWithFullMemory = 0x00000002,
    MiniDumpWithHandleData = 0x00000004,
    MiniDumpWithUnloadedModules = 0x00000020,
    MiniDumpWithThreadInfo = 0x00001000,
    MiniDumpIgnoreInaccessibleMemory = 0x00020000,
}

public static class MiniDumper
{
    [DllImport("dbghelp.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess, uint processId, IntPtr hFile, MiniDumpType dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    /// <summary>Write a dump of the CURRENT process; returns false (never throws).</summary>
    public static bool TryWrite(string path, MiniDumpType type)
    {
        FileStream? fs = null;
        try
        {
            using var self = Process.GetCurrentProcess();
            fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            var ok = MiniDumpWriteDump(self.Handle, (uint)self.Id, fs.SafeFileHandle.DangerousGetHandle(),
                type, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (!ok)
                AppLog.W("Watchdog", $"MiniDumpWriteDump failed (win32 error {Marshal.GetLastWin32Error()})");
            return ok;
        }
        catch (Exception ex)
        {
            AppLog.W("Watchdog", "dump write failed: " + ex.Message);
            return false;
        }
        finally
        {
            try { fs?.Dispose(); } catch { }
        }
    }
}
