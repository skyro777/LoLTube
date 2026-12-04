using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Titan.Data;
using Titan.Util;

namespace Titan.Player;

/// <summary>One entry of mpv's track-list (audio / video / sub), as surfaced for
/// the in-player Audio menu and the "From this stream" subtitle group.</summary>
public sealed record MpvTrack(
    int Id,
    string Type,
    string Title,
    string Lang,
    bool Selected)
{
    public bool IsAudio => Type == "audio";
    public bool IsSub => Type == "sub";

    /// <summary>Human label: language (upper) or title, else the type.</summary>
    public string DisplayLabel()
    {
        var lang = (Lang ?? "").Trim();
        if (lang.Length > 0) return lang.ToUpperInvariant();
        var t = (Title ?? "").Trim();
        return t.Length > 0 ? t : Type;
    }
}

/// <summary>
/// mpv.exe host — spawned as a child process, reparented into a WPF HWND via
/// <c>--wid</c>, controlled over the named-pipe JSON IPC protocol
/// (newline-delimited JSON on a byte stream). Port of the Android ExoPlayer
/// engine surface (contract §3 I-2a). Events are raised on the
/// SynchronizationContext captured at construction (create on the UI thread).
/// </summary>
public sealed class MpvHost : IDisposable
{
    private const string Tag = "Mpv";
    private const int CommandTimeoutMs = 3000;
    private const int AttachTimeoutMs = 5000;
    // v1.3.0: hard cap for the pipe WRITE itself. v1.2.0 did a synchronous
    // pipe.Write on the CALLING thread (often the UI thread) under _sendLock —
    // a Win32 WriteFile with NO timeout. If mpv's IPC reader stalls (GPU/driver
    // init hang, loader dialog), that write blocks forever while holding the
    // lock, and the whole app freezes at "loading playback" with the loading
    // screen up. Writes are now async with this cap; a stall marks the pipe
    // dead instead of freezing the caller.
    private const int WriteTimeoutMs = 2500;

    private readonly SynchronizationContext? _sync = SynchronizationContext.Current;
    // v1.3.0: _sendLock guards ONLY the _pending bookkeeping (never held across
    // I/O). Pipe writes are serialized by _writeGate (SemaphoreSlim, async,
    // timeout-bounded) so no caller — least of all the UI thread — ever blocks
    // inside WriteFile.
    private readonly object _sendLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private Process? _proc;
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private Thread? _readerThread;
    private string _pipeName = "";
    private int _reqId;
    private volatile bool _dead;            // IPC unusable
    private volatile bool _endedPosted;     // Ended raised once
    private volatile bool _eofSignaled;     // eof-reached raised once per file
    private volatile bool _disposing;

    // v1.2.0 diagnostics — the v1.1.0 black screen died SILENTLY (exit code 1,
    // zero output captured) because "--no-terminal" was passed and neither
    // stdout nor stderr was redirected. mpv writes its terminal log INCLUDING
    // fatal option-parser errors to stdout (common/msg.c term_msg_fp), so both
    // streams are now captured into a ring buffer and the tail is logged and
    // surfaced on any spawn-time death. Never again an invisible exit code.
    private readonly Queue<string> _outTail = new();
    private const int TailCap = 400;
    private int _exitCode;
    private bool _exitCodeSet;

    // ── v1.3.1 diagnostics ── The v1.3.0 "mpv exited with code -1 (unspecified
    // mpv failure)" story was wrong twice over: -1 was TITAN'S OWN Kill(), and
    // the real evidence lived in mpv's --log-file (always verbose — its level
    // floor is -v -v and --msg-level cannot lower it) which was never read
    // back. These fields surface the true story on the Failed screen + log.
    private string _diagPath = "";       // mpv --log-file target for this spawn
    private volatile bool _killedByUs;   // KillProcess() was Titan's own doing
    private string _failureKind = "";    // first root-cause line (pre-kill truth)
    private int _readerGen;               // stale-reader generation guard

    public bool IsRunning
    {
        get
        {
            try { return _proc is { HasExited: false }; }
            catch { return false; }
        }
    }

    /// <summary>mpv's own track list snapshot (updated via track-list observation).</summary>
    public IReadOnlyList<MpvTrack> Tracks { get; private set; } = Array.Empty<MpvTrack>();

    public IntPtr AttachedHwnd { get; private set; }

    // ── events (raised on the captured UI SynchronizationContext) ──────────
    public event Action<double>? TimePos;
    public event Action<double>? Duration;
    public event Action<bool>? Paused;
    public event Action? Ended;
    public event Action? InitFailed;
    public event Action<double>? CacheState;
    public event Action<double>? DemuxerTime;
    public event Action<bool>? PausedForCache;
    public event Action<Exception>? ErrorObserved;
    /// <summary>mpv "start-file" — the playlist entry began OPENING (arrives
    /// immediately after the loadfile ACK; before file-loaded). Liveness.</summary>
    public event Action? FileStarted;
    /// <summary>mpv "file-loaded" — the demuxer OPEN completed (playback is
    /// initializing: first frame, A/V init, playback-restart soon after). The
    /// single most important lifecycle event for the controller's arming.</summary>
    public event Action? FileLoaded;
    /// <summary>mpv "end-file" with its reason (eof|stop|quit|redirect|error)
    /// and file_error text (when reason==error). With --idle=yes mpv then goes
    /// idle: ALIVE, IPC-responsive, but 100% silent forever — without this
    /// event the controller can never tell a dead open from a live one (the
    /// v1.3.1 eternal-black-screen wedge).</summary>
    public event Action<string, string>? FileEnded;
    /// <summary>mpv "idle" — idle mode entered (post end-file with --idle=yes).</summary>
    public event Action? IdleEntered;
    /// <summary>mpv "playback-restart" — playback actually (re)started after
    /// a seek/cache-resume — the true "playing now" signal.</summary>
    public event Action? PlaybackRestarted;
    /// <summary>mpv track-list changed (file loaded / track switched) — audio + sub menus.</summary>
    public event Action<IReadOnlyList<MpvTrack>>? TrackListChanged;
    /// <summary>VO + decoder dropped-frame counters (stats panel).</summary>
    public event Action<int, int>? FrameDrop;
    /// <summary>Decoded video size (video-params w/h).</summary>
    public event Action<int, int>? VideoParamsChanged;
    /// <summary>Demuxer-level video bitrate estimate (bps).</summary>
    public event Action<double>? VideoBitrate;

    /// <summary>Property observations registered at startup (contract §3 I-2a).
    /// 12–16: track-list / drop counters / video-bitrate / video-params (the
    /// Audio menu, embedded-subtitle group and stats-panel surface).</summary>
    private static readonly (int Id, string Prop)[] Observations =
    {
            (1, "time-pos"), (2, "duration"), (3, "pause"), (4, "eof-reached"),
            (5, "seekable"), (6, "cache-buffering-state"), (7, "demuxer-cache-time"),
            (8, "paused-for-cache"), (9, "volume"), (10, "media-name"),
            (11, "stream-open-filename"),
            (12, "track-list"), (13, "frame-drop-count"), (14, "decoder-frame-drop-count"),
            (15, "video-bitrate"), (16, "video-params"),
        };

    /// <summary>Spawn mpv, wait for the pipe, run the hello handshake, observe
    /// properties. Fully asynchronous: the connect retries and the handshake
    /// never block a thread in a Sleep loop (v1.3.0 — this used to burn the
    /// calling thread for the full 5 s budget). Call from a worker context
    /// (Task.Run) — never the UI thread.</summary>
    public async Task<bool> AttachAsync(IntPtr hwnd)
    {
        if (_proc != null)
        {
            AppLog.W(Tag, "Attach called twice — ignoring (create a new MpvHost per rebuild)");
            return IsRunning;
        }

        var exe = ResolveMpvPath();
        if (exe == null)
        {
            AppLog.E(Tag, $"mpv.exe not found (looked under {{AppContext.BaseDirectory}}/mpv and ./mpv)");
            Post(() => InitFailed?.Invoke());
            return false;
        }

        AttachedHwnd = hwnd;
        _pipeName = "titanmpv-" + Guid.NewGuid().ToString("N");
        _diagPath = "";
        _killedByUs = false;
        _failureKind = "";

        // mpv's own verbose log — belt-and-suspenders next to the stdout ring
        // (works even if a future build stops writing fatal errors to stdout).
        // Stale files (>2 days) are purged on every spawn.
        var diagPath = "";
        try
        {
            var diagDir = Path.Combine(Path.GetTempPath(), "Titan", "mpv-diag");
            Directory.CreateDirectory(diagDir);
            PurgeStaleDiagLogs(diagDir);
            diagPath = Path.Combine(diagDir, $"mpv-{_pipeName}.log");
        }
        catch { /* cosmetic — the stdout ring still covers us */ }
        if (diagPath.Length > 0) AppLog.I(Tag, "mpv diag log: " + diagPath);
        _diagPath = diagPath;   // v1.3.1: read back on any failure (see DiagTailText)

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            // v1.2.0: capture BOTH streams (mpv logs to stdout, OS/loader errors
            // to stderr). Without this a spawn-time death was a bare "code 1".
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[]
        {
                    $"--wid={hwnd}",
                    $"--input-ipc-server=\\\\.\\pipe\\{_pipeName}",
                    "--idle=yes",
                    "--no-border",
                    "--keepaspect=yes",
                    "--hwdec=auto-safe",           // safe interop paths only (auto = driver-buggy copy modes allowed)
                    // v1.4.0: the comma list is a TRY-ORDER — "gpu,gpu-next"
                    // silently ran classic gpu every time (gpu-next only became
                    // a fallback if gpu FAILED at init). Intended order fixed:
                    // gpu-next first (the maintained, resize-robust VO), classic
                    // gpu as the safety net.
                    "--vo=gpu-next,gpu",
                    // Render via Direct3D 11 — universally present on Win10/11.
                    // Never ask for Vulkan: some GPU drivers don't ship the
                    // Vulkan runtime (vulkan-1.dll); with d3d11 pinned the
                    // Vulkan loader is never even touched.
                    "--gpu-api=d3d11",
                    // v1.4.0: VO exists from t=0 and paints the --wid surface even
                    // before the first file opens (force-window=no + idle left a
                    // zero-size/absent VO surface until a video track initialized —
                    // a black HWND whose swapchain was never created). "immediate"
                    // initializes the VO at spawn using our --wid child HWND.
                    "--force-window=immediate",
                    "--no-osc",
                    "--no-config",                  // a user mpv.conf can't sabotage the host
                    // ── THE v1.2.0 ROOT-CAUSE FIX ──────────────────────────────
                    // v1.1.0 passed "--no-input-default", which is NOT an mpv
                    // option (the real one is "--input-default-bindings"); mpv's
                    // CLI parser does EXACT-name matching, an unknown option is a
                    // FATAL error → exit code 1 BEFORE the IPC pipe exists → the
                    // click-play black screen. "--no-terminal" was equally guilty:
                    // it "completely silences any message output" — which is why
                    // the fatal line naming the bad option never reached anyone.
                    "--no-input-default-bindings",
                    // Input ownership: the WPF host owns ALL keyboard/mouse input.
                    "--input-vo-keyboard=no",
                    "--no-input-cursor",
                    "--input-media-keys=no",
                    "--input-builtin-bindings=no",
                    "--input-builtin-dragging=no",
                    "--input-builtin-drag-and-drop=no",
                    "--media-controls=no",           // no Windows SMTC session registration
                    "--cursor-autohide=no",
                    "--no-msg-color",                // clean stdout for the capture ring
                    "--msg-level=all=error",          // quiet in success, errors still print
                    "--network-timeout=90",
                    // 512 MiB forward + 128 MiB back: at 4K (~25 Mbps) the old
                    // 230 MiB cap was only ~76 s of runway — the Deep profile's
                    // 45–120 s targets could never actually land at the player side.
                    "--demuxer-max-bytes=536870912",
                    "--demuxer-max-back-bytes=134217728",
                    // (--demuxer-readahead-secs REMOVED v1.4.0: with --cache=yes
                    // the manual states cache-secs silently max()s it — readahead
                    // 20 vs cache-secs 120 → effective 120; it was dead weight.)
                    "--cache=yes",
                    "--cache-secs=120",
                    // v1.4.0 slow-line smoothing (manual-recommended set):
                    //  - pause-for-cache BEFORE first playback until enough of the
                    //    4K stream is buffered (no start→instant-rebuffer stutter),
                    //    and wait 10 s once buffered before resuming;
                    //  - hysteresis: buffer up to the 120 s limit ONCE, then don't
                    //    re-enter prefetch until 10 s remain (bursty, gentler
                    //    segment pressure on the loopback proxy);
                    //  - graceful demuxer termination (2 s) instead of instantly
                    //    force-closing sockets mid-transfer on re-opens — fewer
                    //    spurious "connection aborted" storms hitting the proxy.
                    "--cache-pause-initial=yes",
                    "--cache-pause-wait=10",
                    "--demuxer-hysteresis-secs=10",
                    "--demuxer-termination-timeout=2",
                    "--sid=no",                      // canonical no-subtitle-autoselect (was --no-sub)
                    "--audio-display=no",            // canonical (was --no-audio-display)
                })
        {
            psi.ArgumentList.Add(arg);
        }
        if (diagPath.Length > 0) psi.ArgumentList.Add($"--log-file={diagPath}");

        try
        {
            _proc = Process.Start(psi);
            if (_proc == null)
            {
                AppLog.E(Tag, "Process.Start returned null");
                Post(() => InitFailed?.Invoke());
                return false;
            }
            _proc.EnableRaisingEvents = true;
            _proc.Exited += OnProcessExited;
            AssignToKillOnExitJob(_proc);
            // Drain both redirected streams asynchronously BEFORE any wait —
            // synchronous sequential reads on two pipes = the classic deadlock.
            _proc.OutputDataReceived += (_, e) => AppendOutputLine(e.Data);
            _proc.ErrorDataReceived += (_, e) => AppendOutputLine(e.Data);
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            AppLog.E(Tag, $"failed to spawn mpv: {ex.Message}", ex);
            Post(() => InitFailed?.Invoke());
            return false;
        }

        AppLog.I(Tag, $"mpv spawned (pid {_proc.Id}) on pipe {_pipeName}");

        // Connect the IPC pipe (mpv creates it after process init).
        if (!await ConnectPipeAsync(AttachTimeoutMs).ConfigureAwait(false))
        {
            _failureKind = "mpv never created its control pipe within 5 s";
            AppLog.E(Tag, $"IPC pipe connect failed within {AttachTimeoutMs / 1000} s");
            try
            {
                // Distinguish the two classic spawn failures so the log pinpoints
                // the cause next time: a DLL/loader error kills the process (and
                // pops a system dialog) before the pipe is ever created.
                if (_proc is { HasExited: true })
                {
                    var code = _proc.ExitCode;
                    // Exit 1 = mpv itself rejected its command line/config (e.g.
                    // an unknown option); 0xC0000135 = a DLL the loader couldn't
                    // find. mpv's own output (captured since v1.2.0) names the
                    // exact offender — this line is what ended the 3-round
                    // blind-debugging era.
                    // v1.3.1: + mpv's internal --log-file tail (always verbose;
                    // the terminal capture is empty while --msg-level=all=error
                    // is in effect and mpv.exe is GUI-subsystem).
                    _failureKind = $"mpv exited during init (code {code}: {DescribeExitCode(code)})";
                    AppLog.E(Tag, $"{_failureKind} — mpv output: {OutputTailText()}" +
                        (DiagTailText().Length > 0 ? $" — mpv internal log tail: {DiagTailText()}" : ""));
                }
                else
                {
                    AppLog.E(Tag, "mpv alive but pipe never appeared — blocked by a system error dialog or hung at init" +
                        (DiagTailText().Length > 0 ? $" — mpv internal log tail: {DiagTailText()}" : ""));
                }
            }
            catch { }
            try { KillProcess(); }
            catch { }
            Post(() => InitFailed?.Invoke());
            return false;
        }

        // Reader thread + hello handshake + observations.
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "titan-mpv-ipc" };
        _readerThread.Start();

        // v1.3.1: the hello is now a RETRY loop with a 12 s budget. mpv's cold
        // start (Defender scanning the 123 MB exe on first run, first-ever
        // shader/state-cache miss) can legitimately outlive the old single-shot
        // 3 s reply window — v1.3.0 then KILLED a HEALTHY mpv mid-init and blamed
        // it ("exited with code -1" — our own Kill()). Each round re-sends the
        // version probe; a write-still-stalls case exits via _dead immediately.
        JsonElement? hello = null;
        var helloDeadline = DateTime.UtcNow.AddSeconds(12);
        while (DateTime.UtcNow < helloDeadline && !_dead && IsRunning)
        {
            hello = await CommandAsync(2500, "get_property", "mpv-version").ConfigureAwait(false);
            if (hello != null) break;
            if (_dead || !IsRunning) break;   // transport death — fail fast below
            AppLog.W(Tag, "hello unanswered — mpv still initializing (cold start); retrying");
            try { await Task.Delay(500).ConfigureAwait(false); }
            catch { break; }
        }
        if (hello == null)
        {
            if (_failureKind.Length == 0)
                _failureKind = $"mpv IPC handshake failed — no reply to the version probe within 12 s (cold-start init?)";
            var diagNow = DiagTailText();
            AppLog.E(Tag, "mpv IPC handshake failed (no version reply)" +
                (diagNow.Length > 0 ? " — mpv internal log tail: " + diagNow : ""));
            try { KillProcess(); } catch { }
            Post(() => InitFailed?.Invoke());
            return false;
        }
        var helloVersion = "";
        try
        {
            if (hello.Value.TryGetProperty("data", out var hv) && hv.ValueKind == JsonValueKind.String)
                helloVersion = hv.GetString() ?? "";
        }
        catch { }
        AppLog.I(Tag, helloVersion.Length > 0
            ? $"mpv IPC ready — {helloVersion}"
            : "mpv IPC ready");

        // v1.4.0 — VERIFIED observation registration, run in the BACKGROUND so
        // the attach returns immediately (review: inline, the worst case was
        // 16 obs × 2 attempts × 3 s = 96 s — a wedged pipe would blow the
        // controller's 15 s attach bound and flash a false Failed screen).
        // The old fire-and-forget `_ = CommandAsync(...)` never checked replies:
        // any observe that timed out was lost FOREVER (no retry, no error) — a
        // "deaf" half-observed player that would then wedge the controller.
        // mpv.net checks the synchronous return of every observe call for
        // exactly this reason. Each registration is now awaited, retried once,
        // and logged loudly if mpv did not confirm it. mpv pushes the current
        // value of every property at registration time, so registering during
        // an in-flight open is safe (values arrive with the next event pass).
        _ = RegisterObservationsAsync();
        return true;
    }

    private async Task RegisterObservationsAsync()
    {
        try
        {
            var unconfirmed = 0;
            foreach (var (id, prop) in Observations)
            {
                var ok = false;
                for (var attempt = 0; attempt < 2 && !ok && !_dead && IsRunning; attempt++)
                {
                    var reply = await CommandAsync(CommandTimeoutMs, "observe_property", id, prop).ConfigureAwait(false);
                    ok = reply != null;   // reply text is logged by CommandAsync on failure
                }
                if (!ok)
                {
                    unconfirmed++;
                    AppLog.E(Tag, $"observe_property '{prop}' (id {id}) NOT confirmed — property events may never arrive");
                }
            }
            if (unconfirmed > 0)
                AppLog.E(Tag, $"{unconfirmed} of {Observations.Length} observations unconfirmed — the player may be partially deaf (watchdog may act on missing events)");
        }
        catch (Exception ex)
        {
            // fire-and-forget task — never leak an unobserved exception
            AppLog.E(Tag, "observation registration failed: " + ex.Message);
        }
    }

    /// <summary>mpv.exe path: {AppContext.BaseDirectory}/mpv/mpv.exe, then ./mpv/mpv.exe.</summary>
    private static string? ResolveMpvPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "mpv", "mpv.exe"),
            Path.Combine("mpv", "mpv.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    // ── Win32 kill-on-close job (orphaned-mpv protection) ─────────────────────
    // mpv.exe runs --idle=yes; if Titan dies ungracefully (crash, kill), mpv
    // would keep decoding — and playing audio — forever. A Job Object with
    // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE ties the child's lifetime to ours:
    // the OS kills mpv the moment our process handle table closes.

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;
    private static IntPtr _killJob;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, IntPtr lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, int cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    private static void AssignToKillOnExitJob(Process proc)
    {
        try
        {
            if (_killJob == IntPtr.Zero)
            {
                _killJob = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
                if (_killJob == IntPtr.Zero)
                {
                    AppLog.W(Tag, "job object creation failed — orphaned-mpv guard off");
                    return;
                }
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                    },
                };
                if (!SetInformationJobObject(_killJob, JobObjectExtendedLimitInformationClass, ref info,
                        Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                    AppLog.W(Tag, "job object config failed — orphaned-mpv guard off");
            }
            if (!AssignProcessToJobObject(_killJob, proc.Handle))
                AppLog.W(Tag, "assign mpv to job failed — orphaned-mpv guard off for this spawn");
        }
        catch (Exception ex)
        {
            AppLog.W(Tag, "job-object setup failed: " + ex.Message);
        }
    }

    /// <summary>Reset the host so a fresh <see cref="AttachAsync"/> can spawn a
    /// brand-new mpv process. Used by the controller's full rebuild after mpv
    /// died mid-playback (Attach refuses a second call while the dead _proc is
    /// still held — this clears it, plus the one-shot IPC state).
    /// </summary>
    public void Respawn()
    {
        _readerGen++;               // v1.3.1: the old reader's delayed MarkDead must not poison the fresh session
        KillProcess();
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
        _pipe = null;
        _reader = null;
        _dead = false;
        _endedPosted = false;
        _eofSignaled = false;
        _exitCodeSet = false;
        _killedByUs = false;
        _failureKind = "";
        _diagPath = "";
        lock (_outTail) _outTail.Clear();
        AppLog.I(Tag, "mpv host reset for respawn");
    }

    // ── track-list + stats observation (Audio menu / embedded subs / Stats) ──

    /// <summary>Parse a track-list JSON array into the snapshot + event.</summary>
    private void HandleTrackList(JsonElement data)
    {
        try
        {
            var list = new List<MpvTrack>();
            foreach (var t in data.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                var id = t.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt32() : 0;
                var type = t.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String ? typeEl.GetString() ?? "" : "";
                if (id <= 0 || (type != "audio" && type != "sub" && type != "video")) continue;
                var title = t.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String ? titleEl.GetString() ?? "" : "";
                var lang = t.TryGetProperty("lang", out var langEl) && langEl.ValueKind == JsonValueKind.String ? langEl.GetString() ?? "" : "";
                var selected = t.TryGetProperty("selected", out var selEl)
                    && selEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    && selEl.GetBoolean();
                list.Add(new MpvTrack(id, type, title, lang, selected));
            }
            Tracks = list;
            TrackListChanged?.Invoke(list);
        }
        catch (Exception ex)
        {
            AppLog.W(Tag, "track-list parse failed: " + ex.Message);
        }
    }

    private int _voDrops; // observation 13's value while 14 arrives

    private async Task<bool> ConnectPipeAsync(int totalTimeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(totalTimeoutMs);
        while (DateTime.UtcNow < deadline && !_disposing)
        {
            NamedPipeClientStream p;
            try
            {
                // Byte-stream mode (mpv speaks newline-delimited JSON, not messages).
                // v1.3.1 — THE transport fix: PipeOptions.Asynchronous gives the
                // handle FILE_FLAG_OVERLAPPED. On the previous SYNCHRONOUS handle
                // every "async" call degenerated into a thread-pool-queued BLOCKING
                // WriteFile (dotnet/runtime #31390 — by-design, "critical to not
                // mismatch for pipes"): while the reader thread held a blocking
                // ReadFile on the same non-overlapped handle, the first 40-byte
                // hello write parked forever — the deterministic "IPC write
                // stalled >2500 ms / no version reply" signature on Win11 while
                // mpv itself was perfectly healthy. Overlapped writes complete
                // into the kernel pipe buffer (4096 B) independently of any
                // thread, and token timeouts become real CancelIoEx.
                p = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            }
            catch (Exception ex)
            {
                AppLog.E(Tag, $"pipe ctor failed: {ex.Message}", ex);
                return false;
            }
            try
            {
                // v1.3.0: async connect + async backoff — the v1.2.0 Connect(150)
                // + Thread.Sleep(100) loop burned the calling thread for the whole
                // 5 s budget; when that caller was the UI thread (FullRebuildAsync
                // recovery path) the app visibly froze at "loading playback".
                await p.ConnectAsync(150).ConfigureAwait(false);
                _pipe = p;
                _reader = new StreamReader(p, new UTF8Encoding(false));
                return true;
            }
            catch (TimeoutException) { p.Dispose(); }
            catch (IOException) { p.Dispose(); }              // pipe not there yet
            catch (Exception) { p.Dispose(); }
            await Task.Delay(100).ConfigureAwait(false);
        }
        return false;
    }

    // ── reader loop ──────────────────────────────────────────────────────────

    private void ReadLoop()
    {
        var gen = _readerGen;   // v1.3.1: generation guard — a stale reader (its pipe
        var reader = _reader;   // disposed by Respawn) must NOT MarkDead the fresh session
        if (reader == null) return;
        try
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                HandleLine(line);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }                 // pipe closed by mpv/Dispose
        catch (Exception ex)
        {
            AppLog.E(Tag, $"IPC reader crashed: {ex.Message}", ex);
            Post(() => ErrorObserved?.Invoke(ex));
        }
        finally
        {
            if (gen == _readerGen) MarkDead();
            // else: stale reader from a previous session — exit silently
        }
    }

    private void HandleLine(string line)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return; // tolerate stray lines
        }

        if (root.TryGetProperty("event", out var evEl) && evEl.ValueKind == JsonValueKind.String)
        {
            HandleEvent(evEl.GetString() ?? "", root);
            return;
        }
        if (root.TryGetProperty("request_id", out var ridEl) && ridEl.ValueKind == JsonValueKind.Number)
        {
            var rid = ridEl.GetInt32();
            TaskCompletionSource<JsonElement>? tcs = null;
            lock (_sendLock)
            {
                if (_pending.TryGetValue(rid, out tcs)) _pending.Remove(rid);
            }
            tcs?.TrySetResult(root);
        }
    }

    private void HandleEvent(string ev, JsonElement root)
    {
        switch (ev)
        {
            case "property-change":
                if (!root.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) return;
                var hasData = root.TryGetProperty("data", out var data);
                switch (idEl.GetInt32())
                {
                    case 1: // time-pos
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => TimePos?.Invoke(data.GetDouble()));
                        break;
                    case 2: // duration
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => Duration?.Invoke(data.GetDouble()));
                        break;
                    case 3: // pause
                        if (hasData && (data.ValueKind == JsonValueKind.True || data.ValueKind == JsonValueKind.False))
                            Post(() => Paused?.Invoke(data.GetBoolean()));
                        break;
                    case 4: // eof-reached
                        if (hasData && data.ValueKind == JsonValueKind.True && !_eofSignaled)
                        {
                            _eofSignaled = true;
                            Post(() => Ended?.Invoke());
                        }
                        break;
                    case 6: // cache-buffering-state
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => CacheState?.Invoke(data.GetDouble()));
                        break;
                    case 7: // demuxer-cache-time
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => DemuxerTime?.Invoke(data.GetDouble()));
                        break;
                    case 8: // paused-for-cache
                        if (hasData && (data.ValueKind == JsonValueKind.True || data.ValueKind == JsonValueKind.False))
                            Post(() => PausedForCache?.Invoke(data.GetBoolean()));
                        break;
                    case 12: // track-list (full array on every change)
                        if (hasData && data.ValueKind == JsonValueKind.Array)
                            Post(() => HandleTrackList(data));
                        break;
                    case 13: // frame-drop-count (VO drops — kept until 14 lands so the pair reports together)
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            _voDrops = data.GetInt32();
                        break;
                    case 14: // decoder-frame-drop-count
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => FrameDrop?.Invoke(_voDrops, data.GetInt32()));
                        break;
                    case 15: // video-bitrate (demuxer packet-level estimate, bps)
                        if (hasData && data.ValueKind == JsonValueKind.Number)
                            Post(() => VideoBitrate?.Invoke(data.GetDouble()));
                        break;
                    case 16: // video-params { w, h, … }
                        if (hasData && data.ValueKind == JsonValueKind.Object)
                            Post(() =>
                            {
                                try
                                {
                                    var w = data.TryGetProperty("w", out var we) && we.ValueKind == JsonValueKind.Number ? we.GetInt32() : 0;
                                    var h = data.TryGetProperty("h", out var he) && he.ValueKind == JsonValueKind.Number ? he.GetInt32() : 0;
                                    if (w > 0 && h > 0) VideoParamsChanged?.Invoke(w, h);
                                }
                                catch { /* cosmetic stat — never fatal */ }
                            });
                        break;
                    // 5 seekable / 9 volume / 10 media-name / 11 stream-open-filename: observed
                    // for mpv-side consistency; no dedicated event in the contract API.
                }
                break;
            case "file-loaded":
                _eofSignaled = false;
                // v1.4.0: this is THE demuxer-open-complete signal — surface it
                // (the controller arms its watchdogs and polls duration from
                // here). Previously it was swallowed, so "open still in
                // progress" vs "open failed and mpv went idle" were both just
                // silence to the controller.
                Post(() => FileLoaded?.Invoke());
                break;
            case "start-file":
                Post(() => FileStarted?.Invoke());
                break;
            case "end-file":
            {
                // {"event":"end-file","reason":"eof|stop|quit|redirect|error",
                //  "file_error":"..." (reason==error only)}
                var reason = Str(root, "reason");
                var fileError = Str(root, "file_error");
                Post(() => FileEnded?.Invoke(reason, fileError));
                break;
            }
            case "idle":
                Post(() => IdleEntered?.Invoke());
                break;
            case "playback-restart":
                Post(() => PlaybackRestarted?.Invoke());
                break;
            case "shutdown":
                RaiseEnded();
                break;
        }
    }

    private static string Str(JsonElement root, string name)
    {
        try
        {
            if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
        }
        catch { }
        return "";
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        // Parameterless WaitForExit once from the Exited handler (the
        // MS-documented pattern) flushes the async Output/Error callbacks so
        // the final lines are not lost when the process dies fast.
        try { _proc?.WaitForExit(); } catch { }
        try
        {
            if (_proc is { } p) { _exitCode = p.ExitCode; _exitCodeSet = true; }
        }
        catch { }
        if (!_disposing && !_endedPosted)
        {
            // v1.3.1: stop misattributing OUR OWN Kill() to mpv. The v1.3.0 line
            // "mpv process exited unexpectedly (code -1 (unspecified mpv
            // failure))" fired for every handshake failure — -1 is exactly what
            // .NET's Process.Kill() writes. The truth: what failure preceded the
            // kill, and what mpv's own verbose log-file says about it.
            if (_killedByUs)
            {
                AppLog.E(Tag, $"mpv terminated by Titan — {_failureKind}" +
                    (OutputTailText().Length > 0 ? $" — mpv output: {OutputTailText()}" : "") +
                    (DiagTailText().Length > 0 ? $" — mpv internal log tail: {DiagTailText()}" : ""));
            }
            else
            {
                var code = _exitCodeSet ? $"{_exitCode} ({DescribeExitCode(_exitCode)})" : "unknown";
                AppLog.E(Tag, $"mpv process exited unexpectedly (code {code}) — mpv output: {OutputTailText()}" +
                    (DiagTailText().Length > 0 ? $" — mpv internal log tail: {DiagTailText()}" : ""));
            }
        }
        MarkDead();
        RaiseEnded();
    }

    // ── v1.2.0 spawn diagnostics (the invisible exit-code-1 era ends here) ──

    /// <summary>True when a dead process handle is still held: Attach refuses a
    /// second call while _proc is non-null, so a Retry after a spawn-time death
    /// must Respawn first (previously Retry dead-looped through the watchdog).</summary>
    public bool NeedsRespawn => _proc != null && !IsRunning;

    /// <summary>v1.3.1: the IPC layer is DEAD even though the mpv PROCESS may
    /// still be alive (write stall / broken pipe / reader gone). The v1.3.0
    /// recovery ladder never respawned in this state — Retry short-circuited
    /// on IsRunning and the wedge guard spun forever against a zombie host.</summary>
    public bool IsIpcDead => _dead;

    private void AppendOutputLine(string? line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (_outTail)
        {
            _outTail.Enqueue(line);
            while (_outTail.Count > TailCap) _outTail.Dequeue();
        }
    }

    /// <summary>Last N lines of mpv's own output (stdout + stderr interleaved).</summary>
    private string OutputTailText(int maxLines = 12)
    {
        lock (_outTail)
        {
            if (_outTail.Count == 0) return "";
            var skip = Math.Max(0, _outTail.Count - maxLines);
            return string.Join(" | ", _outTail.Skip(skip));
        }
    }

    private static string DescribeExitCode(int code) => code switch
    {
        1 => "mpv rejected its command line/config (bad or unknown option)",
        2 => "mpv could not play the given file",
        unchecked((int)0xC0000135) => "a required DLL was not found (loader)",
        unchecked((int)0xC0000142) => "DLL initialization failed",
        _ => "unspecified mpv failure",
    };

    /// <summary>Human-readable one-liner for the last spawn/init failure:
    /// the FIRST root cause (pre-kill truth), the translated exit code when the
    /// death was mpv's own, and the tails of BOTH mpv outputs — its terminal
    /// capture and its internal --log-file (which is always verbose). Shown on
    /// the Failed screen so the user sees WHY playback died, not just that it did.</summary>
    public string FailureSummary()
    {
        try
        {
            if (!_exitCodeSet && _proc is { HasExited: true })
            {
                _exitCode = _proc.ExitCode;
                _exitCodeSet = true;
            }
        }
        catch { }
        var sb = new StringBuilder();
        if (_failureKind.Length > 0)
            sb.Append(_failureKind);
        else if (_exitCodeSet)
            sb.Append("mpv exited with code ").Append(_exitCode)
              .Append(" (").Append(DescribeExitCode(_exitCode)).Append(')');
        else
            sb.Append("mpv never created its control pipe within the timeout");
        if (_killedByUs)
            sb.Append(" — mpv was terminated by Titan after the failure above (the -1 exit code was Titan's own Kill, not an mpv crash)");
        var tail = OutputTailText();
        if (tail.Length > 0) sb.Append(" — mpv output: ").Append(tail);
        var diag = DiagTailText();
        if (diag.Length > 0) sb.Append(" — mpv internal log (tail): ").Append(diag);
        return sb.ToString();
    }

    /// <summary>Last lines of mpv's own --log-file for this spawn. mpv's log
    /// file is ALWAYS verbose (its level floor is -v -v; --msg-level cannot
    /// lower it), so this is the ground truth for spawn/init deaths — the
    /// terminal capture stays empty in the exactly-failure-class-because of
    /// --msg-level=all=error (and mpv.exe being GUI-subsystem).
    /// v1.4.0: made public — the controller now tails this on live-wedge
    /// diagnostics (a silent-but-alive mpv's internal log names the stall).
    /// Thread-safe: reads a per-spawn immutable file path.</summary>
    public string DiagTailText(int maxLines = 15)
    {
        if (_diagPath.Length == 0) return "";
        try
        {
            if (!File.Exists(_diagPath)) return "";
            var lines = File.ReadAllLines(_diagPath);
            var start = Math.Max(0, lines.Length - maxLines);
            var joined = string.Join(" | ", lines[start..].Where(l => l.Trim().Length > 0));
            return joined.Length > 1200 ? joined[..1197] + "…" : joined;
        }
        catch { return ""; }
    }

    private static void PurgeStaleDiagLogs(string dir)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-2);
            foreach (var f in Directory.EnumerateFiles(dir, "*.log"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    private void RaiseEnded()
    {
        if (_endedPosted || _disposing) return;
        _endedPosted = true;
        Post(() => Ended?.Invoke());
    }

    private void MarkDead()
    {
        _dead = true;
        lock (_sendLock)
        {
            foreach (var tcs in _pending.Values)
                tcs.TrySetException(new InvalidOperationException("mpv IPC closed"));
            _pending.Clear();
        }
    }

    // ── commands ─────────────────────────────────────────────────────────────

    /// <summary>Send a command line and await its response (or timeout).</summary>
    private async Task<JsonElement?> CommandAsync(int timeoutMs, params object?[] args)
    {
        var pipe = _pipe;
        if (pipe == null || _dead) return null;

        var id = Interlocked.Increment(ref _reqId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sendLock)
        {
            if (_dead) return null;
            _pending[id] = tcs;
        }

        var payload = BuildCommandLine(id, args);
        try
        {
            // v1.3.0 — THE freeze fix. v1.2.0 executed this write synchronously
            // on the CALLING thread under _sendLock; every command prologue
            // (loadfile, set_property, seek…) from a UI-thread continuation
            // performed an unbounded blocking WriteFile. If mpv's IPC thread
            // stalls (GPU init, driver hang, loader dialog) the UI thread froze
            // FOREVER holding the lock — the entire-app freeze at "loading
            // playback". Now: async write, timeout-bounded, on a semaphore; a
            // stalled write marks the pipe dead and every caller gets a clean
            // failure instead of a frozen window.
            var entered = await _writeGate.WaitAsync(TimeSpan.FromMilliseconds(WriteTimeoutMs)).ConfigureAwait(false);
            if (!entered)
            {
                AppLog.W(Tag, $"IPC write gate contention — dropping {Describe(args)}");
                lock (_sendLock) _pending.Remove(id);
                return null;
            }
            try
            {
                // v1.3.1 — real overlapped I/O + real cancellation. The pipe is
                // now created with PipeOptions.Asynchronous (FILE_FLAG_OVERLAPPED):
                // WriteAsync issues an overlapped WriteFile that completes into the
                // kernel pipe buffer independently of any thread, and the write
                // timeout below cancels via CancelIoEx. (The v1.3.0 WhenAny race
                // on the old SYNCHRONOUS handle degenerated into a pool-queued
                // blocking WriteFile with no overlapped structure and no
                // cancellation — dotnet/runtime #31390; each abandoned write
                // leaked a parked thread-pool thread on top.)
                using var writeCts = new CancellationTokenSource(WriteTimeoutMs);
                try
                {
                    await pipe.WriteAsync(payload, 0, payload.Length, writeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _failureKind = $"IPC write stalled >{WriteTimeoutMs} ms (mpv not draining the pipe)";
                    AppLog.E(Tag, $"{_failureKind} — marking IPC dead: {Describe(args)}");
                    MarkDead();
                    Post(() => ErrorObserved?.Invoke(new TimeoutException("mpv IPC write stalled")));
                    return null;
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex)
        {
            lock (_sendLock) _pending.Remove(id);
            if (_failureKind.Length == 0) _failureKind = $"IPC write fault: {ex.GetType().Name} {ex.Message}";
            AppLog.E(Tag, $"IPC write failed: {ex.Message}", ex);
            MarkDead();
            Post(() => ErrorObserved?.Invoke(ex));
            return null;
        }

        // v1.3.1: the Delay is token-backed so the timer releases as soon as
        // the reply wins — the old WhenAny leaked one live timer per command.
        Task completed;
        using (var replyCts = new CancellationTokenSource(timeoutMs))
        {
            completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.InfiniteTimeSpan, replyCts.Token)).ConfigureAwait(false);
        }
        if (completed != tcs.Task)
        {
            lock (_sendLock) _pending.Remove(id);
            AppLog.W(Tag, $"IPC timeout ({timeoutMs} ms): {Describe(args)}");
            return null;
        }
        JsonElement root;
        try { root = tcs.Task.Result; }
        catch (Exception ex)            // IPC closed / cancelled
        {
            AppLog.W(Tag, $"IPC failed: {Describe(args)} ({ex.GetType().Name})");
            return null;
        }
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
        {
            var errText = err.GetString();
            if (errText != null && errText != "success")
            {
                AppLog.W(Tag, $"mpv returned error '{errText}': {Describe(args)}");
                return null;
            }
        }
        return root;
    }

    private static byte[] BuildCommandLine(int id, object?[] args)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WritePropertyName("command");
            w.WriteStartArray();
            foreach (var arg in args)
            {
                switch (arg)
                {
                    case null: w.WriteNullValue(); break;
                    case bool b: w.WriteBooleanValue(b); break;
                    case int i: w.WriteNumberValue(i); break;
                    case long l: w.WriteNumberValue(l); break;
                    case double d: w.WriteNumberValue(d); break;
                    case string s: w.WriteStringValue(s); break;
                    case JsonElement je: je.WriteTo(w); break;
                    default: JsonSerializer.Serialize(w, arg); break;
                }
            }
            w.WriteEndArray();
            w.WriteNumber("request_id", id);
            w.WriteEndObject();
        }
        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static string Describe(object?[] args) =>
        string.Join(",", args.Select(a => a switch
        {
            null => "null",
            string s => s.Length > 60 ? s[..60] + "…" : s,
            _ => a.ToString() ?? "?"
        }));

    // ── public API (contract §3 I-2a) ───────────────────────────────────────

    /// <summary>Load a URL, optionally starting at a position (0 = from the beginning).</summary>
    public async Task<bool> LoadAsync(string url, double startAtSec)
    {
        // v1.4.1 — THE reconnect killer, fixed. mpv ≥ 0.38 changed the command
        // signature to: loadfile <url> [<flags> [<index> [<options>]]]. v1.4.0
        // sent ["loadfile", url, "replace", "start=+0.083"] — the 4th element
        // landed in the INTEGER <index> slot, mpv replied
        // {"error":"invalid parameter"} for EVERY load that carried a position
        // (mpv#14077): all watchdog reconnects, every resume-from-progress, every
        // provider switch at position. Correct wire (options values must be
        // STRINGS): ["loadfile", url, "replace", -1, {"start":"+0.083"}].
        var args = new List<object?> { "loadfile", url, "replace", -1 };
        if (startAtSec > 0)
        {
            args.Add(new Dictionary<string, string>
            {
                ["start"] = "+" + startAtSec.ToString("0.###", CultureInfo.InvariantCulture),
            });
        }
        var ok = await CommandAsync(CommandTimeoutMs, args.ToArray()).ConfigureAwait(false);
        if (ok != null)
        {
            _eofSignaled = false;
            AppLog.I(Tag, $"loadfile ok (start=+{startAtSec:0.###}s)");
            return true;
        }
        return false;
    }

    public Task SetPaused(bool paused) => SetPropertyAsync("pause", paused);

    public async Task SeekTo(double sec, bool relative = false)
    {
        await CommandAsync(CommandTimeoutMs, "seek", sec, relative ? "relative" : "absolute")
            .ConfigureAwait(false);
    }

    public Task SetVolume(int pct) => SetPropertyAsync("volume", pct);

    public Task SetSpeed(double speed) => SetPropertyAsync("speed", speed);

    /// <summary>
    /// Aspect mapping (Android parity): Fit/Auto = keepaspect + panscan 0,
    /// Fill = keepaspect off, Zoom = panscan 1; manual stretch &gt;100 applies
    /// video-zoom = (pct/100 − 1) × 0.5 (clamped ≥ 0) and resets panscan.
    /// </summary>
    public async Task SetAspect(AspectMode mode, int stretchX, int stretchY)
    {
        switch (mode)
        {
            case AspectMode.Fill:
                await SetPropertyAsync("keepaspect", false).ConfigureAwait(false);
                await SetPropertyAsync("panscan", 0).ConfigureAwait(false);
                break;
            case AspectMode.Zoom:
                await SetPropertyAsync("keepaspect", true).ConfigureAwait(false);
                await SetPropertyAsync("panscan", 1).ConfigureAwait(false);
                break;
            case AspectMode.Auto:
            case AspectMode.Fit:
            default:
                await SetPropertyAsync("keepaspect", true).ConfigureAwait(false);
                await SetPropertyAsync("panscan", 0).ConfigureAwait(false);
                break;
        }

        // Always make sure the video is scaled by the normal scaler.
        await SetPropertyAsync("video-unscaled", "no").ConfigureAwait(false);

        var pct = Math.Max(stretchX, stretchY);
        if (pct > 100)
        {
            var zoom = (pct / 100.0 - 1.0) * 0.5;
            if (zoom < 0) zoom = 0;
            await SetPropertyAsync("video-zoom", Math.Round(zoom, 4)).ConfigureAwait(false);
            await SetPropertyAsync("panscan", 0).ConfigureAwait(false);
        }
        else
        {
            await SetPropertyAsync("video-zoom", 0).ConfigureAwait(false);
        }
    }

    public async Task SetPropertyAsync(string name, object? value)
    {
        await CommandAsync(CommandTimeoutMs, "set_property", name, value).ConfigureAwait(false);
    }

    /// <summary>Get a property's value as a plain string (numbers/bools raw, strings unquoted).</summary>
    public async Task<string?> GetPropertyAsync(string name)
    {
        var root = await CommandAsync(CommandTimeoutMs, "get_property", name).ConfigureAwait(false);
        if (root == null) return null;
        if (!root.Value.TryGetProperty("data", out var data)) return null;
        return data.ValueKind switch
        {
            JsonValueKind.String => data.GetString(),
            JsonValueKind.Null => null,
            _ => data.GetRawText(),
        };
    }

    public void Stop() => _ = StopAsync();

    public async Task StopAsync()
    {
        await CommandAsync(CommandTimeoutMs, "stop").ConfigureAwait(false);
    }

    // ── lifetime ─────────────────────────────────────────────────────────────

    private void KillProcess()
    {
        try { _pipe?.Dispose(); } catch { }
        try
        {
            // v1.3.1: Kill only — NO WaitForExit. TerminateProcess returns
            // immediately; the old _proc.WaitForExit(1500) ran on the CALLING
            // thread (UI thread via the recovery ladder's Respawn) — a 1.5 s
            // hard freeze per rebuild attempt. Reaping is guaranteed by the
            // kill-on-close job object; the Exited handler records the code
            // whenever the async callbacks still fire.
            // _killedByUs: the Exited handler must never report OUR OWN Kill()
            // (exit code -1) as "mpv crashed with an unspecified failure".
            if (_proc is { HasExited: false }) { _killedByUs = true; _proc.Kill(); }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;
        _readerGen++;
        KillProcess();
        try { _reader?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _proc?.Dispose(); } catch { }
        try { _writeGate.Dispose(); } catch { }
        _dead = true;
    }

    /// <summary>Raise an action on the captured UI context (or the thread pool).</summary>
    private void Post(Action action)
    {
        try
        {
            var sc = _sync;
            if (sc != null)
                sc.Post(_ =>
                {
                    try { action(); }
                    catch (Exception ex) { ErrorObserved?.Invoke(ex); }
                }, null);
            else
                Task.Run(() =>
                {
                    try { action(); }
                    catch (Exception ex) { ErrorObserved?.Invoke(ex); }
                });
        }
        catch { /* never let event dispatching kill the IPC thread */ }
    }

}
