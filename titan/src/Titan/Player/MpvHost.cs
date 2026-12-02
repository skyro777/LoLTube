using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Titan.Data;
using Titan.Util;

namespace Titan.Player;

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

    private readonly SynchronizationContext? _sync = SynchronizationContext.Current;
    private readonly object _sendLock = new();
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

    public bool IsRunning
    {
        get
        {
            try { return _proc is { HasExited: false }; }
            catch { return false; }
        }
    }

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

    /// <summary>Property observations registered at startup (contract §3 I-2a).</summary>
    private static readonly (int Id, string Prop)[] Observations =
    {
            (1, "time-pos"), (2, "duration"), (3, "pause"), (4, "eof-reached"),
            (5, "seekable"), (6, "cache-buffering-state"), (7, "demuxer-cache-time"),
            (8, "paused-for-cache"), (9, "volume"), (10, "media-name"),
            (11, "stream-open-filename"),
        };

    /// <summary>Spawn mpv, wait for the pipe, run the hello handshake, observe properties.</summary>
    public bool Attach(IntPtr hwnd)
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

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
                    $"--wid={hwnd}",
                    $"--input-ipc-server=\\\\.\\pipe\\{_pipeName}",
                    "--idle=yes",
                    "--no-border",
                    "--keepaspect=yes",
                    "--hwdec=auto",
                    "--vo=gpu-next",
                    // Render via Direct3D 11 — universally present on Win10/11.
                    // Never ask for Vulkan: some GPU drivers don't ship the Vulkan
                    // runtime (vulkan-1.dll), and mpv.exe links the loader, so a
                    // Vulkan-default launch can die before the IPC pipe exists.
                    "--gpu-api=d3d11",
                    "--force-window=no",
                    "--no-osc",
                    "--no-input-default",
                    "--no-terminal",
                    "--network-timeout=90",
                    "--demuxer-max-bytes=241172480",
                    "--cache=yes",
                    "--cache-secs=120",
                    "--prefetch-playlist=yes",
                    "--no-sub",
                    "--no-audio-display",
                })
        {
            psi.ArgumentList.Add(arg);
        }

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
        }
        catch (Exception ex)
        {
            AppLog.E(Tag, $"failed to spawn mpv: {ex.Message}", ex);
            Post(() => InitFailed?.Invoke());
            return false;
        }

        AppLog.I(Tag, $"mpv spawned (pid {_proc.Id}) on pipe {_pipeName}");

        // Connect the IPC pipe (mpv creates it after process init).
        if (!ConnectPipe(AttachTimeoutMs))
        {
            AppLog.E(Tag, $"IPC pipe connect failed within {AttachTimeoutMs / 1000} s");
            try
            {
                // Distinguish the two classic spawn failures so the log pinpoints
                // the cause next time: a DLL/loader error kills the process (and
                // pops a system dialog) before the pipe is ever created.
                if (_proc is { HasExited: true })
                    AppLog.E(Tag, $"mpv exited during init (code {_proc.ExitCode}) — broken mpv folder or missing DLL dependency (e.g. vulkan-1.dll)");
                else
                    AppLog.E(Tag, "mpv alive but pipe never appeared — blocked by a system error dialog or hung at init");
            }
            catch { }
            KillProcess();
            Post(() => InitFailed?.Invoke());
            return false;
        }

        // Reader thread + hello handshake + observations.
        _readerThread = new Thread(ReadLoop) { IsBackground = true, Name = "titan-mpv-ipc" };
        _readerThread.Start();

        var hello = CommandAsync(CommandTimeoutMs, "get_property", "mpv-version").GetAwaiter().GetResult();
        if (hello == null)
        {
            AppLog.E(Tag, "mpv IPC handshake failed (no version reply)");
            KillProcess();
            Post(() => InitFailed?.Invoke());
            return false;
        }
        AppLog.I(Tag, "mpv IPC ready");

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

    private bool ConnectPipe(int totalTimeoutMs)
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
                p.Connect(150);
                _pipe = p;
                _reader = new StreamReader(p, new UTF8Encoding(false));
                return true;
            }
            catch (TimeoutException) { p.Dispose(); }
            catch (IOException) { p.Dispose(); }              // pipe not there yet
            catch (Exception) { p.Dispose(); }
            Thread.Sleep(100);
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
        MarkDead();
        RaiseEnded();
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
            lock (_sendLock) pipe.Write(payload, 0, payload.Length);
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
            if (_proc is { HasExited: false }) _proc.Kill();
            if (_proc != null) _proc.WaitForExit(1500);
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
