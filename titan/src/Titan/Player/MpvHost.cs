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
                    // classic gpu VO first: the most battle-tested --wid embedding
                    // path; gpu-next (newer, heavier init) as the fallback.
                    "--vo=gpu,gpu-next",
                    // Render via Direct3D 11 — universally present on Win10/11.
                    // Never ask for Vulkan: some GPU drivers don't ship the
                    // Vulkan runtime (vulkan-1.dll); with d3d11 pinned the
                    // Vulkan loader is never even touched.
                    "--gpu-api=d3d11",
                    "--force-window=no",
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
                    "--demuxer-readahead-secs=20",
                    "--cache=yes",
                    "--cache-secs=120",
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
                    AppLog.E(Tag, $"mpv exited during init (code {code}: {DescribeExitCode(code)}) — mpv output: {OutputTailText()}");
                }
                else
                    AppLog.E(Tag, "mpv alive but pipe never appeared — blocked by a system error dialog or hung at init");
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

        var hello = await CommandAsync(CommandTimeoutMs, "get_property", "mpv-version").ConfigureAwait(false);
        if (hello == null)
        {
            AppLog.E(Tag, "mpv IPC handshake failed (no version reply)");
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

        foreach (var (id, prop) in Observations)
        {
            _ = CommandAsync(CommandTimeoutMs, "observe_property", id, prop);
        }
        return true;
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
                p = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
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
        var reader = _reader;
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
            MarkDead();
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
                break;
            case "shutdown":
                RaiseEnded();
                break;
        }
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
            var code = _exitCodeSet ? $"{_exitCode} ({DescribeExitCode(_exitCode)})" : "unknown";
            AppLog.E(Tag, $"mpv process exited unexpectedly (code {code}) — mpv output: {OutputTailText()}");
        }
        MarkDead();
        RaiseEnded();
    }

    // ── v1.2.0 spawn diagnostics (the invisible exit-code-1 era ends here) ──

    /// <summary>True when a dead process handle is still held: Attach refuses a
    /// second call while _proc is non-null, so a Retry after a spawn-time death
    /// must Respawn first (previously Retry dead-looped through the watchdog).</summary>
    public bool NeedsRespawn => _proc != null && !IsRunning;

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
    /// translated exit code + the tail of mpv's own output (which contains the
    /// literal fatal line, e.g. the offending option name). Shown on the Failed
    /// screen so the user sees WHY playback died, not just that it did.</summary>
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
        var tail = OutputTailText();
        var sb = new StringBuilder();
        if (_exitCodeSet)
            sb.Append("mpv exited with code ").Append(_exitCode)
              .Append(" (").Append(DescribeExitCode(_exitCode)).Append(')');
        else
            sb.Append("mpv never created its control pipe within the timeout");
        if (tail.Length > 0) sb.Append(" — mpv output: ").Append(tail);
        return sb.ToString();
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
                var write = pipe.WriteAsync(payload, 0, payload.Length);
                var completedWrite = await Task.WhenAny(write, Task.Delay(WriteTimeoutMs)).ConfigureAwait(false);
                if (completedWrite != write)
                {
                    AppLog.E(Tag, $"IPC write stalled >{WriteTimeoutMs} ms (mpv not draining the pipe) — marking IPC dead: {Describe(args)}");
                    MarkDead();
                    Post(() => ErrorObserved?.Invoke(new TimeoutException("mpv IPC write stalled")));
                    return null;
                }
                await write.ConfigureAwait(false); // surface write faults
            }
            finally
            {
                _writeGate.Release();
            }
        }
        catch (Exception ex)
        {
            lock (_sendLock) _pending.Remove(id);
            AppLog.E(Tag, $"IPC write failed: {ex.Message}", ex);
            MarkDead();
            Post(() => ErrorObserved?.Invoke(ex));
            return null;
        }

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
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
        var args = new List<object?> { "loadfile", url, "replace" };
        if (startAtSec > 0)
        {
            args.Add($"start=+{startAtSec.ToString("0.###", CultureInfo.InvariantCulture)}");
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
            // v1.3.0: Kill only — NO WaitForExit. TerminateProcess returns
            // immediately; the old _proc.WaitForExit(1500) ran on the CALLING
            // thread (UI thread via the recovery ladder's Respawn) — a 1.5 s
            // hard freeze per rebuild attempt. Reaping is guaranteed by the
            // kill-on-close job object; the Exited handler records the code
            // whenever the async callbacks still fire.
            if (_proc is { HasExited: false }) _proc.Kill();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposing) return;
        _disposing = true;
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
