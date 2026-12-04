using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Titan.Data;
using Titan.Util;

namespace Titan.Player;

/// <summary>
/// THE BUFFER ENGINE — Windows port of the Android playback pipeline
/// (PlaybackCache.kt + SafeDataSource.kt + PlayerEngine.kt + ManifestCapInterceptor +
/// MappleStreamInterceptor), realised as a local HTTP proxy on 127.0.0.1 that mpv
/// talks to. Architecture (v0.8 lesson, contract §0):
///
///  1. an up-to-800 MB LRU disk cache that every byte the player reads flows
///     through (replays/seek-backs become local disk reads) — NO parallel
///     prefetch workers: a SINGLE adaptive read-ahead loader per stream with a
///     RAM window sized by the profile table (contract §5);
///  2. master-playlist policy rewriting (MAX = only the top variant / the 4K
///     lock; CAP_1080/CAP_720 drop variants above 1088/736; AUTO passes through);
///  3. mapple /client-stream JSON fragment-proxy follow;
///  4. SafeDataSource semantics: a network read failure is retried once on a
///     fresh connection, then surfaced as 502 (controller recovery ladder);
///  5. cache read errors bypass the cache and refetch (ignore-on-error).
/// </summary>
public sealed class StreamProxy : IDisposable
{
    private const string Tag = "Proxy";

    // ── contract §5 constants (VERBATIM) ─────────────────────────────────────
    private const long MinDiskBytes = 250L * 1024 * 1024;        // 250 MB
    private const long MaxDiskBytes = 800L * 1024 * 1024;        // 800 MB
    private const long FallbackDiskBytes = 400L * 1024 * 1024;  // probe failure
    private const double DiskShare = 0.35;                       // 35% of free disk

    /// <summary>RAM/read-ahead profile table (minSec, maxSec, playSec, rebufferSec, backSec).</summary>
    private static readonly Dictionary<BufferProfile, (int MinSec, int MaxSec, int PlaySec, int RebufSec, int BackSec)> ProfileTable = new()
    {
        [BufferProfile.Deep] = (45, 120, 5, 12, 30),
        [BufferProfile.Smooth] = (30, 90, 5, 10, 30),
        [BufferProfile.Balanced] = (20, 60, 3, 5, 10),
        [BufferProfile.Low] = (10, 30, 2, 3, 5),
    };

    // quality ceilings (§2.9): AUTO/MAX 2160 (pass-through), CAP_1080 1088, CAP_720 736
    private const int Cap1080 = 1088;
    private const int Cap720 = 736;

    // v1.4.0 — client-side liveness meter. The old throughput numbers only
    // measured ORIGIN bytes; the controller had no way to know mpv was still
    // actively downloading during mpv's silent open window. These count the
    // bytes actually WRITTEN to the player (the true liveness signal).
    private long _clientBytesTotal;
    private long _lastClientByteMs;          // Environment.TickCount64 of the last client byte

    private const int FetchChunkBytes = 1024 * 1024;   // read-ahead fetch unit (v1.4.1: 256 KB→1 MB — on high-RTT links a 256 KB range per round-trip caps the whole pipeline at 256KB/RTT ≈ 2-8 Mbps)
    private const int FetchLanes = 3;                    // v1.4.1: parallel consecutive ranges per fetch (3 connections ≈ 3× single-stream throughput; Android deliberately raised OkHttp to 16 conns/host for exactly this)
    private const int ServeChunkBytes = 128 * 1024;     // client write unit (64–256 KB)
    private const int MaxConcurrentConnections = 8;     // mpv makes 1–3
    private const int BandwidthWindowMs = 5000;         // throughput window
    private const int BandwidthEventMinMs = 15000;      // raise 1×/15 s
    private const int ManifestMaxBytes = 8 * 1024 * 1024;
    private const int JsonFollowMaxBytes = 512 * 1024;
    private const int MaxClientStreamHops = 3;
    private const long BootstrapReadAhead = 4L << 20;   // until throughput is measured
    private const long MaxRamBackBuffer = 64L << 20;
    private const long RamFloor = 90L << 20;
    private const int IdleStoreCloseMs = 5 * 60 * 1000;
    private const int HeaderReadTimeoutMs = 180 * 1000;
    private const int MaxHeaderBytes = 32 * 1024;

    // v1.4.1 — CROSS-SEGMENT PREFETCH (the read-ahead the Deep profile always
    // promised but never had). Per-segment stores meant the 45–120 s targets
    // only ever materialized INSIDE the current segment: nothing fetched
    // segment N+1 until mpv asked for it, so the pipeline ran at exactly one
    // connection while the profile table implied minutes of runway. When a
    // MEDIA playlist is served, the next few segment URLs are warmed in the
    // background (bounded count below; each warm store fetches via the ranged
    // worker with the parallel lanes above, bounded by the disk-cache budget).
    private const int WarmSegmentCount = 4;
    private int _warmRunning;
    private string _lastSegmentUrl = "";                // the segment mpv is CURRENTLY served from

    // ── state ───────────────────────────────────────────────────────────────
    private readonly SynchronizationContext? _sync = SynchronizationContext.Current;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _connGuard = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly object _stateLock = new();
    private readonly Dictionary<string, StreamEntry> _entries = new();   // token → entry
    private readonly Queue<string> _tokenOrder = new();                  // FIFO prune order
    private readonly Dictionary<string, MediaStore> _stores = new();      // cacheKey → live store
    private readonly DiskCache _cache;
    private readonly ThroughputMeter _meter = new();
    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _port;
    private QualityMode _policy = QualityMode.Auto;
    private volatile BufferProfile _profile = BufferProfile.Deep;
    private string _currentUrl = "";
    private double _lastMeasuredBps;
    private DateTime _lastBwRaiseUtc = DateTime.MinValue;
    private bool _disposed;

    // ── public surface ──────────────────────────────────────────────────────
    public int Port => _port;
    public string CurrentUrl { get { lock (_stateLock) return _currentUrl; } }
    public long CacheBytesUsed => _cache.BytesUsed;
    public double LastMeasuredBps => _lastMeasuredBps;

    // v1.4.0 — client-side liveness meter. The old throughput numbers only
    // measured ORIGIN bytes; the controller had no way to know mpv was still
    // actively downloading during mpv's silent open window. These count the
    // bytes actually WRITTEN to the player (the true liveness signal).
    /// <summary>Total bytes actually written to the player (client side).</summary>
    public long ClientBytesTotal => Volatile.Read(ref _clientBytesTotal);

    /// <summary>True if bytes were served to the player within the last
    /// windowMs — mpv is actively downloading (alive), even while its IPC
    /// channel is silent (the initial-open window).</summary>
    public bool ClientBytesServedWithinMs(long windowMs)
    {
        var last = Volatile.Read(ref _lastClientByteMs);
        return last > 0 && Environment.TickCount64 - last <= windowMs;
    }

    private void OnClientBytes(int n)
    {
        if (n <= 0) return;
        Interlocked.Add(ref _clientBytesTotal, n);
        Volatile.Write(ref _lastClientByteMs, Environment.TickCount64);
    }

    /// <summary>Measured throughput (bps). Raised at most once per 15 s — the warm-start persistence hook.</summary>
    public event Action<double>? BandwidthMeasured;

    public StreamProxy()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Titan", "cache", "media_cache");
        _cache = new DiskCache(dir);
    }

    // ── lifecycle ────────────────────────────────────────────────────────────

    /// <summary>Bind the loopback listener on an ephemeral port and start serving.</summary>
    public void Start()
    {
        if (_listener != null) return;
        lock (_stateLock)
        {
            if (_listener != null) return;
            var listener = new TcpListener(IPAddress.Loopback, 0);   // 127.0.0.1 ONLY
            listener.Start(16);
            _listener = listener;
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        AppLog.I(Tag, $"buffer engine listening on 127.0.0.1:{_port} (profile {_profile})");
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        TcpListener? listener;
        lock (_stateLock)
        {
            listener = _listener;
            _listener = null;
        }
        try { listener?.Stop(); } catch { }
        StopStream();
    }

    /// <summary>Drop the current stream (entries + live stores); the disk cache stays.</summary>
    public void StopStream()
    {
        List<MediaStore> toClose;
        lock (_stateLock)
        {
            _entries.Clear();
            _tokenOrder.Clear();
            _currentUrl = "";
            toClose = _stores.Values.ToList();
            _stores.Clear();
        }
        foreach (var s in toClose) CloseStore(s);
        _cache.SaveIfDirty();
    }

    /// <summary>Storage janitor — release and delete the whole media cache (never while playing).</summary>
    public void WipeCache()
    {
        StopStream();
        _cache.Wipe();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Stop(); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _connGuard.Dispose(); } catch { }
        // v1.3.0: no _acceptTask.Wait(2 s) — Dispose runs on the UI thread at
        // teardown (controller Shutdown → here); blocking waits here froze the
        // app at back-out/exit. The accept loop terminates on its own (listener
        // stopped + token cancelled) and self-logs anything it hits.
        _cache.SaveIfDirty();
        _cts.Dispose();
    }

    // ── stream registration ─────────────────────────────────────────────────

    /// <summary>Map a remote URL (+ its playback headers) to a local proxy URL.</summary>
    public string MapUrl(string remoteUrl, IReadOnlyDictionary<string, string> headers)
    {
        if (_port == 0) Start();
        return RegisterEntry(remoteUrl, new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase), setAsCurrent: true);
    }

    private string RegisterEntry(string remoteUrl, Dictionary<string, string> headers, bool setAsCurrent)
    {
        var token = Guid.NewGuid().ToString("N");
        lock (_stateLock)
        {
            _entries[token] = new StreamEntry
            {
                RemoteUrl = remoteUrl,
                Headers = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
            };
            _tokenOrder.Enqueue(token);
            if (setAsCurrent) _currentUrl = remoteUrl;
            while (_entries.Count > 8192 && _tokenOrder.Count > 0)
            {
                // FIFO prune of the oldest tokens (long-play guard; recent ones stay)
                for (var i = 0; i < 2048 && _tokenOrder.Count > 0; i++)
                {
                    var old = _tokenOrder.Dequeue();
                    _entries.Remove(old);
                }
            }
        }
        return $"http://127.0.0.1:{_port}/s/{token}";
    }

    /// <summary>Manifest policy: MAX=lock-serve-top-only, CAP_*=drop above 1088/736, AUTO=pass-through.</summary>
    public void SetPolicy(QualityMode mode)
    {
        lock (_stateLock)
        {
            _policy = mode;
            foreach (var e in _entries.Values) e.ManifestBytes = null; // re-resolve on next fetch
        }
        AppLog.I(Tag, $"quality policy -> {mode}");
    }

    /// <summary>v1.4.1 — warm-start ABR seed: the persisted last-session
    /// bandwidth (×0.8) now actually FEEDS the read-ahead target math until
    /// live measurement replaces it (it used to be a log line only — the
    /// first minutes read ahead at the 4 MB bootstrap floor).</summary>
    public void SeedBandwidthEstimate(long initialBps)
    {
        if (initialBps <= 0) return;
        _warmStartBps = initialBps;
        AppLog.I(Tag, $"bandwidth estimate seeded: {initialBps / 1e6:F1} Mbps (warm start)");
    }

    private long _warmStartBps;

    /// <summary>Read-ahead targets (RAM window seconds) per the profile table.</summary>
    public void SetProfile(BufferProfile p)
    {
        _profile = p;
        WakeAllStores();
        AppLog.I(Tag, $"buffer profile -> {p} ({ProfileTable[p].MinSec}-{ProfileTable[p].MaxSec} s targets)");
    }

    // ── accept / connection loop ────────────────────────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener == null) return;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }        // listener stopped
            catch (SocketException) { continue; }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            await _connGuard.WaitAsync(ct).ConfigureAwait(false);
            using (client)
            {
                var stream = client.GetStream();
                var keepAlive = true;
                while (keepAlive && !ct.IsCancellationRequested)
                {
                    // Fresh linked CTS PER REQUEST: the head-read idle timeout must
                    // never carry over (a reused CTS that keeps its timer armed can
                    // cancel the connection MID-BODY on a connection that is
                    // actively serving a long stream — mpv sees a reset and the
                    // watchdog treats it as a rebuffer).
                    RequestHead? head;
                    using (var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        headCts.CancelAfter(HeaderReadTimeoutMs);
                        try
                        {
                            head = await ReadRequestHeadAsync(stream, headCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { break; }
                    }
                    var version = head?.Version ?? "HTTP/1.1";
                    string? connHeader = null;
                    if (head != null && head.Headers.TryGetValue("Connection", out var c)) connHeader = c;
                    keepAlive = head == null
                        ? false
                        : (version.Equals("HTTP/1.1", StringComparison.OrdinalIgnoreCase)
                           ? !string.Equals(connHeader, "close", StringComparison.OrdinalIgnoreCase)
                           : string.Equals(connHeader, "keep-alive", StringComparison.OrdinalIgnoreCase));
                    if (head == null) break;

                    var isHead = head.Method == "HEAD";
                    if (head.Method != "GET" && !isHead)
                    {
                        await RespondSimpleAsync(stream, 404, "Not Found", "text/plain", "not found", false, ct).ConfigureAwait(false);
                        break;
                    }

                    var token = ParseToken(head.Path);
                    StreamEntry? entry = token == null ? null : LookupEntry(token);
                    if (entry == null)
                    {
                        await RespondSimpleAsync(stream, 404, "Not Found", "text/plain", "not found", keepAlive, ct).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        await ServeEntryAsync(stream, entry, head, isHead, keepAlive, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }   // proxy shutting down
                    catch (UpstreamException ex)
                    {
                        // SafeDataSource port: retried once inside the fetch layer; now give up.
                        AppLog.W(Tag, $"upstream failed for /s/{token}: {ex.Message}");
                        try
                        {
                            await RespondSimpleAsync(stream, 502, "Bad Gateway", "text/plain", "proxy upstream unavailable", false, ct).ConfigureAwait(false);
                        }
                        catch { /* v1.4.0: client already gone — never fail twice on a dead socket */ }
                        break;
                    }
                    catch (Exception ex)
                    {
                        // v1.4.0: an abort mid-serve is overwhelmingly the CLIENT
                        // closing (mpv superseding a segment request, or our own
                        // StopStream teardown) — log once at W and never write a
                        // 502 into the dead socket (that second write is what
                        // produced the v1.3.1 "connection handler crashed" storm).
                        AppLog.W(Tag, $"serve aborted for /s/{token}: {ex.Message}");
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.W(Tag, $"connection handler crashed: {ex.Message}");
        }
        finally
        {
            try { client.Dispose(); } catch { }
            try { _connGuard.Release(); } catch { }
        }
    }

    /// <summary>Serve one request: resolve the entry (manifest / media) and stream the bytes.</summary>
    private async Task ServeEntryAsync(NetworkStream stream, StreamEntry entry, RequestHead head, bool isHead, bool keepAlive, CancellationToken ct)
    {
        if (entry.ManifestBytes != null)
        {
            await ServeBodyAsync(stream, entry.ManifestBytes, entry.ManifestContentType, isHead, keepAlive, ct).ConfigureAwait(false);
            return;
        }
        if (entry.Store != null)
        {
            await ServeMediaAsync(stream, entry, head, isHead, keepAlive, ct).ConfigureAwait(false);
            return;
        }

        // not yet resolved: manifest / client-stream / binary classification
        PruneStores();
        var fast = TryGetStore(entry.RemoteUrl, entry.Headers);
        if (fast != null)
        {
            entry.Store = fast;
            await ServeMediaAsync(stream, entry, head, isHead, keepAlive, ct).ConfigureAwait(false);
            return;
        }
        await ResolveEntryAsync(entry, ct).ConfigureAwait(false);
        if (entry.ManifestBytes != null)
        {
            await ServeBodyAsync(stream, entry.ManifestBytes, entry.ManifestContentType, isHead, keepAlive, ct).ConfigureAwait(false);
        }
        else if (entry.Store != null)
        {
            await ServeMediaAsync(stream, entry, head, isHead, keepAlive, ct).ConfigureAwait(false);
        }
        else
        {
            await RespondSimpleAsync(stream, 502, "Bad Gateway", "text/plain", "unresolvable stream", false, ct).ConfigureAwait(false);
        }
    }

    // ── media serving (Range support; 200/206) ─────────────────────────────

    private async Task ServeMediaAsync(NetworkStream stream, StreamEntry entry, RequestHead head, bool isHead, bool keepAlive, CancellationToken ct)
    {
        var store = entry.Store!;
        // v1.4.1 — track which segment mpv is being served from: the media
        // playlist prefetch (TryWarmNextSegments) warms the NEXT segments after
        // this one.
        if (!entry.RemoteUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            _lastSegmentUrl = entry.RemoteUrl;
        if (store.Length < 0 && !store.Eof)
        {
            // v1.4.0: was 60 s — for a chunked (unknown-length) origin this was
            // a DEAD GATE that froze the response head for a full minute while
            // the player helplessly waited, then 502'd. Short budget now; if the
            // length is still unknown we serve close-delimited below.
            await store.EnsureLengthAsync(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
        }
        var length = store.Length;

        // v1.4.0 — unknown-length upstream (no Content-Length, not EOF):
        // serve CLOSE-DELIMITED (no Content-Length, Connection: close) and pump
        // bytes as they arrive instead of failing. lavf/mpv reads until close.
        if (length < 0 && !store.Eof)
        {
            await WriteHeadAsync(stream, 200, "OK", -1, store.ContentTypeOrDefault, null, false, ct).ConfigureAwait(false);
            if (isHead) return;
            long sent = 0;
            var starvedMs = 0;
            while (!ct.IsCancellationRequested)
            {
                byte[] data;
                try { data = await store.ReadAtAsync(sent, ServeChunkBytes, ct).ConfigureAwait(false); }
                catch (UpstreamException ex)
                {
                    // mid-body upstream failure — the response head was already
                    // sent; a bare close (mpv retries) is the only valid option,
                    // never a 502 appended INTO the body stream.
                    AppLog.W(Tag, $"unknown-length serve upstream error mid-body: {ex.Message}");
                    return;
                }
                if (data.Length == 0)
                {
                    if (store.Eof || starvedMs > 30_000) break;   // upstream done / starved → close body
                    starvedMs += 150;
                    try { await Task.Delay(150, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }
                starvedMs = 0;
                await stream.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
                OnClientBytes(data.Length);
                sent += data.Length;
            }
            return;
        }

        if (length < 0)
        {
            // EOF reached with no length ever known — an empty body is the honest answer
            await RespondSimpleAsync(stream, 200, "OK", store.ContentTypeOrDefault, "", keepAlive, ct).ConfigureAwait(false);
            return;
        }
        var rangeHeader = head.Headers.TryGetValue("Range", out var rh) ? rh : null;
        var range = rangeHeader != null ? ParseRange(rangeHeader, length) : null;

        long start = 0, end = length >= 0 ? length - 1 : -1;
        int code = 200;
        string? contentRange = null;
        if (range != null && length >= 0)
        {
            start = range.Value.Start;
            end = Math.Min(range.Value.End, length - 1);
            code = 206;
            contentRange = $"bytes {start}-{end}/{length}";
        }
        var count = length >= 0 ? Math.Max(0, end - start + 1) : 0;
        if (count <= 0)
        {
            await RespondSimpleAsync(stream, 200, "OK", store.ContentTypeOrDefault, "", keepAlive, ct).ConfigureAwait(false);
            return;
        }

        await WriteHeadAsync(stream, code, code == 206 ? "Partial Content" : "OK",
            count, store.ContentTypeOrDefault, contentRange, keepAlive, ct).ConfigureAwait(false);
        if (isHead) return;

        long written = 0;
        while (written < count && !ct.IsCancellationRequested)
        {
            var n = (int)Math.Min(ServeChunkBytes, count - written);
            byte[] data;
            try { data = await store.ReadAtAsync(start + written, n, ct).ConfigureAwait(false); }
            catch (UpstreamException ex)
            {
                // v1.4.0: mid-body upstream failure — the head is already sent;
                // bare-close (client retries) instead of a 502 into the body.
                AppLog.W(Tag, $"ranged serve upstream error mid-body: {ex.Message}");
                return;
            }
            if (data.Length == 0) break;
            await stream.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
            OnClientBytes(data.Length);          // v1.4.0: player-side liveness meter
            written += data.Length;
            if (data.Length < n) break;   // short upstream read (EOF) — stop there
        }
    }

    private async Task ServeBodyAsync(NetworkStream stream, byte[] body, string contentType, bool isHead, bool keepAlive, CancellationToken ct)
    {
        await WriteHeadAsync(stream, 200, "OK", body.Length, contentType, null, keepAlive, ct).ConfigureAwait(false);
        if (!isHead && body.Length > 0)
        {
            // manifests are small; still write in bounded chunks
            var off = 0;
            while (off < body.Length)
            {
                var n = Math.Min(ServeChunkBytes, body.Length - off);
                await stream.WriteAsync(body, off, n, ct).ConfigureAwait(false);
                OnClientBytes(n);
                off += n;
            }
        }
    }

    private async Task RespondSimpleAsync(NetworkStream stream, int code, string reason, string contentType, string text, bool keepAlive, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(text);
        await WriteHeadAsync(stream, code, reason, body.Length, contentType, null, keepAlive, ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
    }

    private static async Task WriteHeadAsync(NetworkStream stream, int code, string reason, long contentLength,
        string contentType, string? contentRange, bool keepAlive, CancellationToken ct)
    {
        // v1.4.0: contentLength < 0 → CLOSE-DELIMITED response (omit
        // Content-Length, Connection: close) — used for unknown-length upstreams.
        var sb = new StringBuilder(160);
        sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        if (contentLength >= 0) sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
        if (contentRange != null) sb.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        if (contentLength >= 0) sb.Append("Accept-Ranges: bytes\r\n");
        var ka = contentLength >= 0 && keepAlive;
        sb.Append("Connection: ").Append(ka ? "keep-alive" : "close").Append("\r\n\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(head, 0, head.Length, ct).ConfigureAwait(false);
    }

    // ── HTTP request parsing ─────────────────────────────────────────────────

    private static async Task<RequestHead?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        var acc = new MemoryStream();
        while (acc.Length < MaxHeaderBytes)
        {
            var n = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
            if (n == 0) return null;
            acc.Write(buf, 0, n);
            var text = Encoding.ASCII.GetString(acc.GetBuffer(), 0, (int)acc.Length);
            if (text.Contains("\r\n\r\n")) return ParseRequestHead(text);
        }
        return null;
    }

    private static RequestHead? ParseRequestHead(string headText)
    {
        var end = headText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var headPart = end >= 0 ? headText[..end] : headText;
        var lines = headPart.Split("\r\n");
        if (lines.Length == 0) return null;
        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 3) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var idx = lines[i].IndexOf(':');
            if (idx <= 0) continue;
            var name = lines[i][..idx].Trim();
            var value = lines[i][(idx + 1)..].Trim();
            if (name.Length > 0) headers[name] = value;
        }
        return new RequestHead
        {
            Method = reqParts[0].ToUpperInvariant(),
            Path = reqParts[1],
            Version = reqParts[2],
            Headers = headers,
        };
    }

    private static string? ParseToken(string path)
    {
        var p = path;
        var q = p.IndexOf('?');
        if (q >= 0) p = p[..q];
        if (!p.StartsWith("/s/", StringComparison.Ordinal)) return null;
        var token = p[3..];
        return token.Length == 32 && Guid.TryParseExact(token, "N", out _) ? token : null;
    }

    private static (long Start, long End)? ParseRange(string rangeHeader, long length)
    {
        var s = rangeHeader.Trim();
        if (!s.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return null;
        var spec = s[6..].Trim();
        var comma = spec.IndexOf(',');
        if (comma >= 0) spec = spec[..comma].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0) return null;
        var a = spec[..dash].Trim();
        var b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            if (b.Length == 0 || length < 0) return null;
            if (!long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            var start = Math.Max(0, length - n);
            return (start, length - 1);
        }
        if (!long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var start2)) return null;
        long end;
        if (b.Length == 0) end = length >= 0 ? length - 1 : long.MaxValue;
        else if (!long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out end)) return null;
        if (length >= 0 && end > length - 1) end = length - 1;
        if (end < start2) return null;
        return (start2, end);
    }

    // ── entry resolution: m3u8 / mapple client-stream JSON / binary media ───

    private async Task ResolveEntryAsync(StreamEntry entry, CancellationToken ct)
    {
        var url = entry.RemoteUrl;
        var headers = new Dictionary<string, string>(entry.Headers, StringComparer.OrdinalIgnoreCase);
        // (cloned: client-stream JSON overlays must not leak into sibling entries)
        for (var hop = 0; hop <= MaxClientStreamHops; hop++)
        {
            var resp = await FetchRemoteAsync(url, headers, "bytes=0-", ct).ConfigureAwait(false);
            var contentType = resp.ContentType;

            if (IsClientStreamProxyUrl(url) && contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var text = await ReadBoundedStringAsync(resp, JsonFollowMaxBytes, ct).ConfigureAwait(false);
                resp.Dispose();
                var follow = TryParseClientStreamRedirect(text);
                if (follow != null && follow.Value.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    // MappleStreamInterceptor port: rebuild onto the real URL with the returned headers.
                    AppLog.I(Tag, $"client-stream follow -> {Truncate(follow.Value.Url, 120)}");
                    foreach (var (k, v) in follow.Value.Headers)
                    {
                        if (ShouldSkipHeader(k)) continue;
                        headers[k] = v;
                    }
                    url = follow.Value.Url;
                    continue;
                }
                // not a redirect payload — pass the JSON through (Kotlin behaviour)
                entry.ManifestBytes = Encoding.UTF8.GetBytes(text);
                entry.ManifestContentType = contentType.Length > 0 ? contentType : "application/json";
                return;
            }

            // peek enough bytes to classify m3u8 vs binary
            var peek = new byte[1024];
            var peekLen = await ReadAtMostAsync(resp.Body, peek, peek.Length, ct).ConfigureAwait(false);
            var headText = Encoding.UTF8.GetString(peek, 0, peekLen);
            var trimmed = headText.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                var rest = new List<byte>();
                var remaining = ManifestMaxBytes - peekLen;
                var buf = new byte[16 * 1024];
                while (remaining > 0)
                {
                    var want = Math.Min(buf.Length, remaining);
                    var n = await ReadAtMostAsync(resp.Body, buf, want, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    rest.AddRange(new ArraySegment<byte>(buf, 0, n));
                    remaining -= n;
                }
                var baseUri = resp.Message.RequestMessage?.RequestUri?.ToString() ?? url;
                resp.Dispose();
                var bodyBytes = new byte[peekLen + rest.Count];
                Buffer.BlockCopy(peek, 0, bodyBytes, 0, peekLen);
                if (rest.Count > 0) rest.CopyTo(bodyBytes, peekLen);
                var body = Encoding.UTF8.GetString(bodyBytes);
                entry.ManifestBytes = Encoding.UTF8.GetBytes(RewriteManifest(body, baseUri, headers));
                entry.ManifestContentType = "application/vnd.apple.mpegurl";
                AppLog.I(Tag, $"manifest rewritten ({entry.ManifestBytes.Length} B, policy {_policy})");
                // v1.4.1 — MEDIA playlist → cross-segment prefetch. The rewrite
                // above already registered each segment's proxy token; warm the
                // next few segments' stores in the background so read-ahead
                // finally spans segments (see WarmNextSegments).
                if (!body.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal) &&
                    body.Contains("#EXTINF", StringComparison.Ordinal))
                {
                    var segments = ExtractMediaSegmentUrls(body, baseUri);
                    if (segments.Count > 0)
                    {
                        var warmed = TryWarmNextSegments(segments, headers);
                        if (warmed > 0) AppLog.I(Tag, $"segment prefetch armed — warming next {warmed} segment(s) ahead of the player");
                    }
                }
                return;
            }

            // binary media — hand the live response to the store as its first fetch
            entry.Store = GetOrCreateStore(url, headers, contentType, resp, peek, peekLen);
            return;
        }
        throw new UpstreamException("too many client-stream hops");
    }

    private static bool IsClientStreamProxyUrl(string url)
    {
        try
        {
            var u = new Uri(url);
            return u.Host.Equals("mapple.fun", StringComparison.OrdinalIgnoreCase)
                && u.AbsolutePath.StartsWith("/client-stream", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static (string Url, Dictionary<string, string> Headers)? TryParseClientStreamRedirect(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String) return null;
            var url = urlEl.GetString();
            if (string.IsNullOrEmpty(url)) return null;
            var headers = new Dictionary<string, string>();
            if (root.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in hEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        headers[prop.Name] = prop.Value.GetString() ?? "";
                    }
                }
            }
            return (url, headers);
        }
        catch (JsonException) { return null; }
        catch { return null; }
    }

    // ── manifest rewriting: quality policy + URI proxying ───────────────────

    /// <summary>v1.4.1 — segment URIs of a MEDIA playlist in play order
    /// (absolute, resolved against the playlist's own URL).</summary>
    private static List<string> ExtractMediaSegmentUrls(string body, string baseUrl)
    {
        var urls = new List<string>();
        try
        {
            var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var baseUri = new Uri(baseUrl, UriKind.Absolute);
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                if (t.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) continue; // nested playlists: warm only when served
                try { urls.Add(new Uri(baseUri, t).AbsoluteUri); }
                catch { }
            }
        }
        catch { }
        return urls;
    }

    /// <summary>v1.4.1 — warm the NEXT few segment stores (the ones after the
    /// segment mpv is currently being served from; the playlist's head when
    /// none was served yet). Each missing store is created WITHOUT a live feed —
    /// its ranged read-ahead worker (1 MB × 3 parallel lanes) fills RAM + the
    /// disk LRU while mpv still plays the current segment. Skips when the
    /// segment is already cached, when a warm batch is already running, or when
    /// the list doesn't contain the current segment (a seek far away — the
    /// seek's own demand fetch handles that).</summary>
    private int TryWarmNextSegments(List<string> segmentUrls, Dictionary<string, string> headers)
    {
        var startIdx = 0;
        var current = _lastSegmentUrl;
        if (!string.IsNullOrEmpty(current))
        {
            var idx = segmentUrls.FindIndex(u => u.Equals(current, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return 0;      // not this playlist's forward path
            startIdx = idx + 1;
        }
        var toWarm = new List<string>();
        for (var i = startIdx; i < segmentUrls.Count && toWarm.Count < WarmSegmentCount; i++)
        {
            toWarm.Add(segmentUrls[i]);
        }
        if (toWarm.Count == 0) return 0;
        if (Interlocked.CompareExchange(ref _warmRunning, 1, 0) != 0) return 0;   // one warm batch at a time
        var ct = _cts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var url in toWarm)
                {
                    if (ct.IsCancellationRequested) return;
                    try
                    {
                        var key = CacheKeyFor(url, headers);
                        MediaStore? existing;
                        lock (_stateLock) _stores.TryGetValue(key, out existing);
                        if (existing != null) { existing.LastUsedUtc = DateTime.UtcNow; existing.Wake(); continue; }
                        if (_cache.CachedBytes(key) > 0) continue;   // already on disk
                        var store = new MediaStore(this, url, new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase),
                            "", null!, null, 0);
                        lock (_stateLock) _stores[key] = store;
                    }
                    catch (Exception ex)
                    {
                        AppLog.W(Tag, $"segment warm failed: {ex.Message}");
                    }
                }
            }
            finally { Interlocked.Exchange(ref _warmRunning, 0); }
        }, ct);
        return toWarm.Count;
    }

    private string RewriteManifest(string body, string baseUrl, Dictionary<string, string> headers)
    {
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var isMaster = body.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);
        if (isMaster) lines = ApplyMasterPolicy(lines);
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var t = raw.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith('#'))
            {
                if (HasUriAttribute(t))
                {
                    lines[i] = RewriteUriAttribute(raw, baseUrl, headers);
                }
            }
            else
            {
                lines[i] = RewritePlainUriLine(raw, baseUrl, headers);
            }
        }
        return string.Join("\n", lines) + "\n";
    }

    private static bool HasUriAttribute(string tagLine) =>
        tagLine.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-SESSION-DATA:", StringComparison.OrdinalIgnoreCase) ||
        tagLine.StartsWith("#EXT-X-CONTENT-STEERING:", StringComparison.OrdinalIgnoreCase);

    /// <summary>MAX = keep ONLY the top-resolution variant (4K lock); CAP_* = drop above cap (never all).</summary>
    private string[] ApplyMasterPolicy(string[] lines)
    {
        // gather variant units: STREAM-INF line (+ its URI line) and I-FRAME-STREAM-INF lines
        var units = new List<VariantUnit>();
        var i = 0;
        while (i < lines.Length)
        {
            var t = lines[i].Trim();
            if (t.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                var unit = new VariantUnit { InfIndex = i, UriIndex = -1, IsIFrame = false };
                ParseVariantAttrs(t, unit);
                var j = i + 1;
                while (j < lines.Length)
                {
                    var l2 = lines[j].Trim();
                    if (l2.Length > 0 && !l2.StartsWith('#')) { unit.UriIndex = j; break; }
                    j++;
                }
                units.Add(unit);
                i = Math.Max(j, i + 1);
            }
            else if (t.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                var unit = new VariantUnit { InfIndex = i, UriIndex = -1, IsIFrame = true };
                ParseVariantAttrs(t, unit);
                units.Add(unit);
                i++;
            }
            else
            {
                i++;
            }
        }
        if (units.Count == 0) return lines;

        HashSet<int> keep;
        switch (_policy)
        {
            case QualityMode.Max:
            {
                // the 4K lock: pin the top video rendition. v1.4.1: ALSO keep the
                // best ≤1088 variant as a SAFETY RUNG — a single-variant master
                // left the rebuffer valve nothing to step down to: a capped
                // re-serve re-filtered a manifest that no longer contained ANY
                // lower variant, so mpv re-opened the same 4K stream forever
                // (the "4K lock ignores bandwidth" field report). mpv still picks
                // the top variant by default (--hls-bitrate=max default); the rung
                // only exists for the re-serve after the valve trips → the reload
                // genuinely lands on a sustainable rendition.
                var video = units.Where(u => !u.IsIFrame).ToList();
                var ordered = video.OrderByDescending(u => u.Height).ThenByDescending(u => u.Bandwidth).ToList();
                var top = ordered.Count > 0
                    ? ordered[0]
                    : units.OrderByDescending(u => u.Height).ThenByDescending(u => u.Bandwidth).First();
                keep = new HashSet<int> { top.InfIndex };
                if (top.UriIndex >= 0) keep.Add(top.UriIndex);
                var safety = ordered.FirstOrDefault(u =>
                    (u.Height ?? 0) > 0 && u.Height <= Cap1080 && u.InfIndex != top.InfIndex);
                if (safety != null)
                {
                    keep.Add(safety.InfIndex);
                    if (safety.UriIndex >= 0) keep.Add(safety.UriIndex);
                }
                foreach (var u in units)
                {
                    if (u.IsIFrame && u.Height == top.Height)
                    {
                        keep.Add(u.InfIndex);   // keep the matching i-frame rendition of the pinned variant
                    }
                }
                break;
            }
            case QualityMode.Cap1080:
            case QualityMode.Cap720:
            {
                var cap = _policy == QualityMode.Cap1080 ? Cap1080 : Cap720;
                var keepUnits = units.Where(u => u.Height == null || u.Height <= cap).ToList();
                if (keepUnits.Count == 0)
                {
                    // never all — keep the lowest variant
                    keepUnits = new List<VariantUnit> { units.OrderBy(u => u.Height ?? 0).ThenBy(u => u.Bandwidth).First() };
                }
                keep = new HashSet<int>();
                foreach (var u in keepUnits)
                {
                    keep.Add(u.InfIndex);
                    if (u.UriIndex >= 0) keep.Add(u.UriIndex);
                }
                break;
            }
            default:  // Auto — pass through verbatim
                return lines;
        }

        // drop the STREAM-INF + URI lines of every non-kept unit; all other lines pass through
        var drop = new HashSet<int>();
        foreach (var u in units)
        {
            if (keep.Contains(u.InfIndex)) continue;
            drop.Add(u.InfIndex);
            if (u.UriIndex >= 0) drop.Add(u.UriIndex);
        }
        if (drop.Count > 0)
        {
            var keptVariants = units.Count(u => keep.Contains(u.InfIndex));
            AppLog.I(Tag, $"master playlist policy {_policy}: dropped {units.Count - keptVariants} variant(s), kept {keptVariants}");
        }
        return lines.Where((line, idx) => !drop.Contains(idx)).ToArray();
    }

    private sealed class VariantUnit
    {
        public int InfIndex = -1;
        public int UriIndex = -1;
        public bool IsIFrame;
        public int? Height;
        public long Bandwidth;
    }

    private static void ParseVariantAttrs(string attrLine, VariantUnit unit)
    {
        var res = Regex.Match(attrLine, @"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase);
        if (res.Success)
        {
            if (int.TryParse(res.Groups[2].Value, out var h)) unit.Height = h;
        }
        var bw = Regex.Match(attrLine, @"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase);
        if (bw.Success && long.TryParse(bw.Groups[1].Value, out var b)) unit.Bandwidth = b;
    }

    private string RewriteUriAttribute(string raw, string baseUrl, Dictionary<string, string> headers)
    {
        return Regex.Replace(raw, "URI=\"([^\"]*)\"",
            m =>
            {
                var mapped = MapUri(m.Groups[1].Value, baseUrl, headers);
                return $"URI=\"{mapped}\"";
            }, RegexOptions.IgnoreCase);
    }

    private string RewritePlainUriLine(string raw, string baseUrl, Dictionary<string, string> headers)
    {
        var t = raw.Trim();
        var wasQuoted = t.Length >= 2 && t.StartsWith('"') && t.EndsWith('"');
        var uri = wasQuoted ? t[1..^1] : t;
        var mapped = MapUri(uri, baseUrl, headers);
        return wasQuoted ? $"\"{mapped}\"" : mapped;
    }

    private string MapUri(string uri, string baseUrl, Dictionary<string, string> headers)
    {
        try
        {
            Uri abs;
            if (Uri.TryCreate(uri, UriKind.Absolute, out var a) &&
                (a.Scheme == Uri.UriSchemeHttp || a.Scheme == Uri.UriSchemeHttps))
            {
                abs = a;
            }
            else
            {
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var b)) return uri;
                abs = new Uri(b, uri);
            }
            return RegisterEntry(abs.ToString(), headers, setAsCurrent: false);
        }
        catch
        {
            return uri;   // data:/blob:/malformed URIs pass through untouched
        }
    }

    // ── remote fetching (SafeDataSource §2.7 semantics) ──────────────────────

    private sealed class UpstreamResponse : IDisposable
    {
        public HttpResponseMessage Message = null!;
        public Stream Body = null!;
        public long StartOffset;     // first byte of Body
        public long TotalLength = -1;
        public string ContentType = "";
        /// <summary>v1.4.1 — 416 Range Not Satisfiable: the requested range is
        /// past the resource's end. Not an error for our reader — it IS EOF.</summary>
        public bool NoData;

        public void Dispose()
        {
            try { Body.Dispose(); } catch { }
            try { Message.Dispose(); } catch { }
        }
    }

    private sealed class UpstreamException : Exception
    {
        public UpstreamException(string message) : base(message) { }
    }

    /// <summary>Fetch through the playback client. Network failure → retry ONCE with a fresh connection → throw.</summary>
    private async Task<UpstreamResponse> FetchRemoteAsync(string url, Dictionary<string, string> headers, string? rangeHeader, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var fresh = attempt > 0;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                foreach (var (k, v) in headers)
                {
                    if (ShouldSkipHeader(k)) continue;
                    req.Headers.TryAddWithoutValidation(k, v);
                }
                // never let the CDN gzip the media/manifest (byte cache must hold raw bytes)
                req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                if (rangeHeader != null)
                {
                    req.Headers.TryAddWithoutValidation("Range", rangeHeader);
                }
                if (fresh)
                {
                    req.Headers.TryAddWithoutValidation("Connection", "close");
                }
                var msg = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (msg.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // v1.4.1 — 416 Range Not Satisfiable: the requested range starts
                    // at/after the resource's end. For a sequential reader that IS
                    // end-of-file, not a failure — the v1.4.1 self-test showed the
                    // parallel lanes overshooting small HLS segments' EOFs produced
                    // a 416 storm that killed the read-ahead loaders and poisoned
                    // the open. Return a NoData marker the range path converts to
                    // an empty buffer (EOF semantics).
                    msg.Dispose();
                    return new UpstreamResponse
                    {
                        Message = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable),
                        Body = new MemoryStream(),
                        NoData = true,
                        StartOffset = -1,
                    };
                }
                if (!msg.IsSuccessStatusCode)
                {
                    var code = (int)msg.StatusCode;
                    var reason = msg.ReasonPhrase ?? "";
                    msg.Dispose();
                    throw new UpstreamException($"HTTP {code} {reason} from {HostOf(url)}");
                }
                var resp = new UpstreamResponse { Message = msg };
                var ctHeader = msg.Content.Headers.ContentType?.MediaType ?? "";
                resp.ContentType = ctHeader;
                resp.Body = await msg.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                // Content-Range / Content-Length → length + start offset
                var crHeader = msg.Content.Headers.ContentRange?.ToString();
                if (msg.StatusCode == HttpStatusCode.PartialContent && crHeader != null)
                {
                    var m = Regex.Match(crHeader, @"bytes (\d+)-(\d+)/(\d+|\*)");
                    if (m.Success)
                    {
                        resp.StartOffset = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                        if (m.Groups[3].Value != "*")
                        {
                            resp.TotalLength = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                        }
                    }
                }
                else
                {
                    resp.StartOffset = 0;
                    if (msg.Content.Headers.ContentLength is long cl)
                    {
                        resp.TotalLength = cl;
                    }
                }
                return resp;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                                      ex is HttpRequestException or IOException or TaskCanceledException or TimeoutException)
            {
                last = ex;
                AppLog.W(Tag, $"fetch failed (attempt {attempt + 1}, {ex.GetType().Name}: {Truncate(ex.Message, 100)}) — retrying on a fresh connection");
            }
        }
        throw new UpstreamException($"network read failed after retry: {Truncate(last?.Message ?? "?", 120)}");
    }

    /// <summary>Read an exact byte range through the fetch layer (returns possibly-short data at EOF).</summary>
    private async Task<byte[]> FetchRangeAsync(string url, Dictionary<string, string> headers, long offset, int count, CancellationToken ct)
    {
        var resp = await FetchRemoteAsync(url, headers, $"bytes={offset}-{offset + count - 1}", ct).ConfigureAwait(false);
        if (resp.NoData)
        {
            // 416 — the range is past the resource end: EOF, not an error.
            resp.Dispose();
            return Array.Empty<byte>();
        }
        // v1.4.0 review guard: an origin that IGNORES Range (200 from byte 0
        // instead of 206 at the requested offset) would silently store data at
        // the WRONG offset — the served bytes would be garbage relative to the
        // store's indexing. Detect it loudly instead.
        if (offset > 0 && resp.StartOffset != offset)
        {
            resp.Dispose();
            throw new UpstreamException($"origin ignored the Range request (start {resp.StartOffset} != {offset})");
        }
        try
        {
            var buf = new byte[count];
            var n = await ReadAtMostAsync(resp.Body, buf, count, ct).ConfigureAwait(false);
            if (n == count) return buf;
            if (n < count)
            {
                var outBuf = new byte[n];
                Buffer.BlockCopy(buf, 0, outBuf, 0, n);
                return outBuf;
            }
            return buf;
        }
        finally
        {
            resp.Dispose();
        }
    }

    private static bool ShouldSkipHeader(string name)
    {
        var n = name.ToLowerInvariant();
        return n is "host" or "range" or "connection" or "content-length" or "accept-encoding" or "transfer-encoding";
    }

    private static string HostOf(string url)
    {
        try { return new Uri(url).Host; }
        catch { return url; }
    }

    private static async Task<int> ReadAtMostAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var n = await s.ReadAsync(buf, total, count - total, ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    /// <summary>v1.4.1 — observe faulted lane tasks we never awaited (an
    /// unobserved AggregateException would otherwise hit TaskScheduler at
    /// finalization noise time).</summary>
    private static void ObserveLaneFaults(Task<byte[]>[] tasks)
    {
        foreach (var t in tasks)
        {
            _ = t.ContinueWith(x => { _ = x.Exception; },
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private static async Task<string> ReadBoundedStringAsync(UpstreamResponse resp, int maxBytes, CancellationToken ct)
    {
        var buf = new byte[Math.Min(maxBytes, 64 * 1024)];
        var ms = new MemoryStream();
        while (ms.Length < maxBytes)
        {
            var want = (int)Math.Min(buf.Length, maxBytes - ms.Length);
            var n = await ReadAtMostAsync(resp.Body, buf, want, ct).ConfigureAwait(false);
            if (n == 0) break;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // ── bandwidth measurement ────────────────────────────────────────────────

    private void OnBytesTransferred(long bytes)
    {
        if (bytes <= 0) return;
        _meter.Add(bytes);
        var bps = _meter.Bps();
        if (bps > 0)
        {
            _lastMeasuredBps = bps;
            var now = DateTime.UtcNow;
            if ((now - _lastBwRaiseUtc).TotalMilliseconds >= BandwidthEventMinMs)
            {
                _lastBwRaiseUtc = now;
                Post(() => BandwidthMeasured?.Invoke(bps));
            }
        }
    }

    private void Post(Action action)
    {
        var sc = _sync;
        if (sc != null)
        {
            try { sc.Post(_ => action(), null); return; } catch { }
        }
        Task.Run(action);
    }

    // ── profile math (contract §5 + PlayerEngine.targetBufferBytes port) ─────

    private long WindowCapBytes()
    {
        // baseline 230 MB when maxMs ≥ 90 s else 90 MB; cap = half the process
        // working-set budget, never below 90 MB (Media3 default ~131 MB truncated
        // the 4K buffer — that's why this exists).
        var maxMs = ProfileTable[_profile].MaxSec * 1000L;
        var baseline = maxMs >= 90_000 ? 230L << 20 : 90L << 20;
        long ramCap;
        try { ramCap = (long)(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 2.0); }
        catch { ramCap = 96L << 20; }
        return Math.Min(baseline, Math.Max(ramCap, RamFloor));
    }

    private long ReadAheadTargetBytes()
    {
        var (minSec, maxSec, _, _, _) = ProfileTable[_profile];
        var bps = _meter.Bps();
        if (bps <= 0 && _warmStartBps > 0) bps = _warmStartBps;   // v1.4.1 warm-start seed
        if (bps <= 0) return Math.Min(BootstrapReadAhead, WindowCapBytes());
        var target = (long)(bps / 8.0 * maxSec);
        var floor = (long)(bps / 8.0 * minSec);
        if (target < floor) target = floor;
        var cap = WindowCapBytes();
        if (target > cap) target = cap;
        return target;
    }

    private long RamBackBufferBytes()
    {
        var (_, _, _, _, backSec) = ProfileTable[_profile];
        var bps = _meter.Bps();
        if (bps <= 0) return 4L << 20;
        return Math.Min((long)(bps / 8.0 * backSec), MaxRamBackBuffer);
    }

    // ── store registry ──────────────────────────────────────────────────────

    private StreamEntry? LookupEntry(string token)
    {
        lock (_stateLock) return _entries.TryGetValue(token, out var e) ? e : null;
    }

    private MediaStore? TryGetStore(string url, Dictionary<string, string> headers)
    {
        var key = CacheKeyFor(url, headers);
        lock (_stateLock)
        {
            if (_stores.TryGetValue(key, out var s))
            {
                s.LastUsedUtc = DateTime.UtcNow;
                return s;
            }
        }
        return null;
    }

    private MediaStore GetOrCreateStore(string url, Dictionary<string, string> headers, string contentType,
        UpstreamResponse feed, byte[] feedPrefix, int prefixLen)
    {
        var key = CacheKeyFor(url, headers);
        lock (_stateLock)
        {
            if (_stores.TryGetValue(key, out var existing))
            {
                feed.Dispose();   // the live response isn't needed — cached store serves
                existing.LastUsedUtc = DateTime.UtcNow;
                return existing;
            }
        }
        var store = new MediaStore(this, url, headers, contentType, feed, feedPrefix, prefixLen,
            feed.StartOffset, feed.TotalLength);
        lock (_stateLock) _stores[key] = store;
        return store;
    }

    private void CloseStore(MediaStore store)
    {
        try { store.DisposeInternal(); }
        catch (Exception ex) { AppLog.W(Tag, $"store close error: {ex.Message}"); }
    }

    private void WakeAllStores()
    {
        List<MediaStore> stores;
        lock (_stateLock) stores = _stores.Values.ToList();
        foreach (var s in stores) s.Wake();
    }

    private void PruneStores()
    {
        List<MediaStore> toClose;
        lock (_stateLock)
        {
            var idleCut = DateTime.UtcNow.AddMilliseconds(-IdleStoreCloseMs);
            var closing = _stores.Where(kv => kv.Value.LastUsedUtc < idleCut)
                                 .Select(kv => (kv.Key, kv.Value)).ToList();
            var excess = _stores.Count - closing.Count - 32;
            if (excess > 0)
            {
                foreach (var kv in _stores.OrderBy(kv => kv.Value.LastUsedUtc).Take(excess))
                {
                    if (closing.All(c => c.Key != kv.Key)) closing.Add((kv.Key, kv.Value));
                }
            }
            foreach (var (key, _) in closing) _stores.Remove(key);
            toClose = closing.Select(c => c.Value).ToList();
        }
        foreach (var s in toClose) CloseStore(s);
    }

    private static string CacheKeyFor(string url, Dictionary<string, string> headers)
    {
        // SHA-256 of the remote URL + the headers that change what the CDN returns
        var matters = new List<string>();
        foreach (var (k, v) in headers)
        {
            var n = k.ToLowerInvariant();
            if (n is "referer" or "origin" or "user-agent" or "cookie" or "authorization")
            {
                matters.Add($"{n}: {v}");
            }
        }
        matters.Sort(StringComparer.Ordinal);
        var seed = url + "\n" + string.Join("\n", matters);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static HttpClient Http => Titan.Data.Net.PlaybackClient;

    // ── helpers/types ───────────────────────────────────────────────────────

    private sealed class RequestHead
    {
        public string Method = "";
        public string Path = "";
        public string Version = "HTTP/1.1";
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class StreamEntry
    {
        public string RemoteUrl = "";
        public Dictionary<string, string> Headers = new();
        public byte[]? ManifestBytes;             // rewritten manifest (policy applied, URIs proxied)
        public string ManifestContentType = "application/vnd.apple.mpegurl";
        public MediaStore? Store;
    }

    private sealed class ThroughputMeter
    {
        private readonly object _gate = new();
        private readonly Queue<(DateTimeOffset T, long Bytes)> _samples = new();

        public void Add(long bytes)
        {
            lock (_gate)
            {
                _samples.Enqueue((DateTimeOffset.UtcNow, bytes));
                var cutoff = DateTimeOffset.UtcNow.AddMilliseconds(-BandwidthWindowMs);
                while (_samples.Count > 0 && _samples.Peek().T < cutoff) _samples.Dequeue();
            }
        }

        public double Bps()
        {
            lock (_gate)
            {
                if (_samples.Count == 0) return 0;
                long total = 0;
                foreach (var s in _samples) total += s.Bytes;
                var first = _samples.Peek().T;
                var last = _samples.Last().T;
                var span = Math.Max(0.5, (last - first).TotalSeconds);
                if (total < 64 * 1024) return 0;   // not enough evidence yet
                return total * 8.0 / span;
            }
        }
    }

    // ── disk cache (PlaybackCache.kt port) ──────────────────────────────────

    private sealed class DiskCache
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, CacheEntry> _index = new();
        private readonly HashSet<string> _pinned = new();
        private readonly string _dir;
        private long _budget;
        private bool _dirty;

        private sealed class CacheEntry
        {
            public string File = "";
            public long Bytes;
            public DateTime LastAccess = DateTime.UtcNow;
        }

        public DiskCache(string dir)
        {
            _dir = dir;
            try
            {
                Directory.CreateDirectory(dir);
                _budget = ProbeBudget(dir);
                LoadIndex();
                DeleteOrphans();
                AppLog.I(Tag, $"media cache at {dir} (budget {BudgetMb} MB, {_index.Count} entries)");
            }
            catch (Exception ex)
            {
                AppLog.E(Tag, $"cache init failed: {ex.Message}", ex);
                _budget = FallbackDiskBytes;
            }
        }

        private long BudgetMb => _budget / (1024 * 1024);

        private static long ProbeBudget(string dir)
        {
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (string.IsNullOrEmpty(root)) return FallbackDiskBytes;
                var free = new DriveInfo(root).AvailableFreeSpace;
                var byFree = (long)(free * DiskShare);
                return Math.Max(MinDiskBytes, Math.Min(MaxDiskBytes, byFree));
            }
            catch
            {
                return FallbackDiskBytes;
            }
        }

        public long BytesUsed
        {
            get
            {
                lock (_gate)
                {
                    long sum = 0;
                    foreach (var e in _index.Values) sum += e.Bytes;
                    return sum;
                }
            }
        }

        public string FilePath(string key) => Path.Combine(_dir, key[..32] + ".bin");

        public long CachedBytes(string key)
        {
            lock (_gate)
            {
                if (_index.TryGetValue(key, out var e)) return e.Bytes;
                return 0;
            }
        }

        public void Touch(string key)
        {
            lock (_gate)
            {
                if (_index.TryGetValue(key, out var e)) e.LastAccess = DateTime.UtcNow;
            }
        }

        public void Pin(string key) { lock (_gate) _pinned.Add(key); }
        public void Unpin(string key) { lock (_gate) _pinned.Remove(key); }

        /// <summary>Write-through byte accounting for a cache key (partial segments are fine).</summary>
        public void NoteBytes(string key, long bytes)
        {
            lock (_gate)
            {
                if (!_index.TryGetValue(key, out var e))
                {
                    e = new CacheEntry { File = FilePath(key) };
                    _index[key] = e;
                }
                if (bytes > e.Bytes)
                {
                    e.Bytes = bytes;
                    _dirty = true;
                }
            }
        }

        /// <summary>LRU eviction down to budget; skips keys with live stores.</summary>
        public void EvictIfNeeded()
        {
            lock (_gate)
            {
                var used = 0L;
                foreach (var e in _index.Values) used += e.Bytes;
                if (used <= _budget) return;
                var victims = _index.Where(kv => !_pinned.Contains(kv.Key))
                                    .OrderBy(kv => kv.Value.LastAccess)
                                    .ToList();
                foreach (var kv in victims)
                {
                    if (used <= _budget) break;
                    try { if (File.Exists(kv.Value.File)) File.Delete(kv.Value.File); } catch { }
                    used -= kv.Value.Bytes;
                    _index.Remove(kv.Key);
                    _dirty = true;
                }
                if (used > _budget)
                {
                    AppLog.W(Tag, $"cache over budget ({used / (1024 * 1024)} MB / {_budget / (1024 * 1024)} MB) with live stores");
                }
            }
            SaveIfDirty();
        }

        public void Remove(string key)
        {
            lock (_gate)
            {
                if (_index.Remove(key, out var e))
                {
                    try { if (File.Exists(e.File)) File.Delete(e.File); } catch { }
                    _dirty = true;
                }
            }
        }

        public void SaveIfDirty()
        {
            string json;
            lock (_gate)
            {
                if (!_dirty) return;
                var entries = new Dictionary<string, CacheEntryJson>();
                foreach (var kv in _index)
                {
                    entries[kv.Key] = new CacheEntryJson { File = kv.Value.File, Bytes = kv.Value.Bytes, LastAccess = kv.Value.LastAccess };
                }
                json = JsonSerializer.Serialize(new CacheIndex { Entries = entries });
                _dirty = false;
            }
            try
            {
                var tmp = Path.Combine(_dir, "index.json.tmp");
                File.WriteAllText(tmp, json);
                File.Move(tmp, IndexPath, true);
            }
            catch (Exception ex)
            {
                AppLog.W(Tag, $"index save failed: {ex.Message}");
            }
        }

        private string IndexPath => Path.Combine(_dir, "index.json");

        private void LoadIndex()
        {
            try
            {
                if (!File.Exists(IndexPath)) return;
                var idx = JsonSerializer.Deserialize<CacheIndex>(File.ReadAllText(IndexPath));
                if (idx?.Entries == null) return;
                foreach (var kv in idx.Entries)
                {
                    if (string.IsNullOrEmpty(kv.Value.File) || kv.Value.Bytes <= 0) continue;
                    if (!File.Exists(kv.Value.File)) continue;
                    _index[kv.Key] = new CacheEntry { File = kv.Value.File, Bytes = kv.Value.Bytes, LastAccess = kv.Value.LastAccess };
                }
            }
            catch (Exception ex)
            {
                AppLog.W(Tag, $"index load failed (starting empty): {ex.Message}");
                _index.Clear();   // corrupt index → ignore-cache semantics
            }
        }

        private void DeleteOrphans()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*.bin"))
                {
                    if (_index.Values.Any(e => e.File == f)) continue;
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        /// <summary>Release and DELETE the whole cache (storage janitor).</summary>
        public void Wipe()
        {
            lock (_gate)
            {
                _index.Clear();
                _pinned.Clear();
                _dirty = true;
            }
            try
            {
                if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
            }
            catch (Exception ex)
            {
                AppLog.W(Tag, $"cache wipe partial failure: {ex.Message}");
            }
            try
            {
                Directory.CreateDirectory(_dir);
                _budget = ProbeBudget(_dir);
            }
            catch { }
            SaveIfDirty();
            AppLog.I(Tag, "media cache wiped");
        }

        private sealed class CacheIndex
        {
            public Dictionary<string, CacheEntryJson> Entries { get; set; } = new();
        }

        private sealed class CacheEntryJson
        {
            public string File { get; set; } = "";
            public long Bytes { get; set; }
            public DateTime LastAccess { get; set; }
        }
    }

    // ── MediaStore: RAM window + disk spool + SINGLE read-ahead loader ───────

    /// <summary>
    /// One remote media object (an HLS segment or a progressive MP4): bytes are
    /// fetched by exactly ONE adaptive read-ahead worker, mirrored into a RAM
    /// window and spooled to the disk cache (write-through, partial ok).
    /// Client reads are served instantly from RAM/disk; a miss fetches just the
    /// needed range from the network.
    /// </summary>
    private sealed class MediaStore : IDisposable
    {
        private readonly StreamProxy _owner;
        public readonly string RemoteUrl;
        public readonly Dictionary<string, string> Headers;
        public readonly string CacheKey;
        private readonly string _cacheFile;
        public string ContentType = "application/octet-stream";

        private readonly object _meta = new();                       // metadata lock
        private readonly SemaphoreSlim _gate = new(1, 1);             // single network fetch at a time
        private readonly AsyncSignal _wake = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly List<(long Off, byte[] Buf)> _ram = new();  // contiguous chunks
        private readonly Dictionary<long, byte[]> _ooo = new();      // out-of-order (seek) chunks
        private long _oooBytes;
        private long _ramBytes;
        private long _ramEnd;             // end of the contiguous RAM region
        private long _fetchPos;           // next sequential network fetch offset
        private long _demandPos;          // furthest client read end
        private long _diskLen;            // contiguous prefix on disk (the cache)
        private FileStream? _diskWriter;
        private byte[]? _feedBuffer;      // resolution response prefix + live body
        private int _feedBufferPos;
        private Stream? _feedStream;
        private UpstreamResponse? _feedResponse;
        private long _feedOffset;
        private Task? _worker;
        private volatile bool _workerFailed;   // v1.4.0: volatile — read in EnsureLengthAsync outside _meta
        private bool _forceFull;
        public long Length = -1;
        public volatile bool Eof;
        public DateTime LastUsedUtc = DateTime.UtcNow;

        public string ContentTypeOrDefault => string.IsNullOrEmpty(ContentType) ? "application/octet-stream" : ContentType;

        public MediaStore(StreamProxy owner, string url, Dictionary<string, string> headers, string contentType,
            UpstreamResponse feed, byte[]? feedPrefix, int prefixLen, long feedOffset = 0, long feedTotalLength = -1)
        {
            _owner = owner;
            RemoteUrl = url;
            Headers = headers;
            CacheKey = CacheKeyFor(url, headers);
            _cacheFile = owner._cache.FilePath(CacheKey);
            ContentType = contentType;

            if (feedTotalLength > 0) Length = feedTotalLength;

            // cached prefix from a previous pass through this URL (seek-back/replay)
            var cached = _owner._cache.CachedBytes(CacheKey);
            if (cached > 0)
            {
                _diskLen = cached;
                _fetchPos = Math.Max(_fetchPos, cached);
                _ramEnd = cached;         // RAM window starts on top of the disk prefix
                if (Length >= 0 && _diskLen >= Length) Eof = true;
            }

            // v1.4.1: a warm-created store has NO live upstream response — its
            // read-ahead worker fetches everything via the ranged path (the
            // parallel lanes). feed == null only on that path.
            if (feed != null)
            {
                _feedBuffer = feedPrefix;
                _feedBufferPos = 0;
                _feedStream = feed.Body;
                _feedResponse = feed;
                _feedOffset = feedOffset;
                if (Eof) CloseFeed();
            }

            // v1.4.0 — PRE-SEED the RAM window with the buffered response prefix
            // (the 1 KB classification peek we already hold). The client's first
            // read of a fresh segment used to MISS RAM and do its own origin
            // round-trip under _gate while the Deep worker raced it for the same
            // bytes — a second origin fetch per segment and needless latency on
            // the open path. Seeding the prefix makes the first read hit RAM;
            // the feed bookkeeping advances consistently so the worker
            // continues from the live body right after the prefix.
            if (!Eof && prefixLen > 0 && _feedBuffer is { Length: > 0 })
            {
                lock (_meta)
                {
                    var seedLen = Math.Min(prefixLen, _feedBuffer.Length);
                    StoreChunk(_feedOffset, _feedBuffer, 0, seedLen);
                    _feedOffset += seedLen;
                    _feedBufferPos = seedLen;      // prefix fully consumed by the seed
                    _fetchPos = Math.Max(_fetchPos, _feedOffset);
                }
            }

            _owner._cache.Pin(CacheKey);
            if (!Eof) EnsureWorker();
        }

        public void Dispose() => DisposeInternal();

        public void DisposeInternal()
        {
            try { _cts.Cancel(); } catch { }
            _wake.Set();
            // v1.3.0: no _worker.Wait(1 s) — DisposeInternal is called from
            // StopStream on the UI thread (source switch, stop, rebuild); the
            // old per-store wait stacked multi-second UI freezes. The worker
            // unwinds on its own (cancelled + woken) and its catch-all logs
            // anything the closing disk writer races into.
            CloseFeed();
            try { _diskWriter?.Flush(); } catch { }
            try { _diskWriter?.Dispose(); } catch { }
            _diskWriter = null;
            _owner._cache.Unpin(CacheKey);
            _owner._cache.SaveIfDirty();
            _gate.Dispose();
        }

        public void Wake() => _wake.Set();

        // ── client path: exact-count reads ──────────────────────────────────

        public async Task<byte[]> ReadAtAsync(long offset, int count, CancellationToken ct)
        {
            LastUsedUtc = DateTime.UtcNow;
            if (count <= 0) return Array.Empty<byte>();

            byte[]? data;
            lock (_meta)
            {
                _demandPos = Math.Max(_demandPos, offset + count);
                data = TryCopyFromRam(offset, count);
            }
            if (data != null) { EnsureWorker(); return data; }

            lock (_meta)
            {
                if (_ooo.TryGetValue(offset, out var ooo) && ooo.Length >= count)
                {
                    data = new byte[count];
                    Buffer.BlockCopy(ooo, 0, data, 0, count);
                }
            }
            if (data != null) { EnsureWorker(); return data; }

            if (offset + count <= Volatile.Read(ref _diskLen))
            {
                var diskData = await TryReadFromDiskAsync(offset, count, ct).ConfigureAwait(false);
                if (diskData != null)
                {
                    _owner._cache.Touch(CacheKey);
                    EnsureWorker();
                    return diskData;
                }
                // cache read error → ignore-cache-on-error: drop the entry, refetch below
            }

            // miss: fetch EXACTLY the needed range — blocks only this client response
            // v1.4.0: the gate acquire/release is dispose-race guarded — StopStream()
            // can close this store while a serve is in flight (source switch,
            // rebuild, teardown); the old unguarded Release() threw
            // ObjectDisposedException up through the serve loop and logged a
            // crash per in-flight serve (the "Cannot access a disposed object —
            // System.Threading.SemaphoreSlim" storm in the v1.3.1 log).
            try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (ObjectDisposedException) { return Array.Empty<byte>(); }   // store closed under us
            try
            {
                data = await _owner.FetchRangeAsync(RemoteUrl, Headers, offset, count, ct).ConfigureAwait(false);
                _owner.OnBytesTransferred(data.Length);
                lock (_meta)
                {
                    StoreChunk(offset, data, 0, data.Length);
                    _fetchPos = Math.Max(_fetchPos, offset + data.Length);
                    if (data.Length < count && Length < 0)
                    {
                        Length = offset + data.Length;
                    }
                    _workerFailed = false;   // a fresh connection worked — re-arm the read-ahead loader
                }
                EnsureWorker();
                return data;
            }
            finally
            {
                try { _gate.Release(); }
                catch (ObjectDisposedException) { }   // same race on release
            }
        }

        private byte[]? TryCopyFromRam(long offset, int count)
        {
            // _ram is a contiguous chunk list; find the first chunk ≤ offset
            if (_ram.Count == 0) return null;
            var lo = 0; var hi = _ram.Count - 1; var idx = -1;
            while (lo <= hi)
            {
                var mid = (lo + hi) / 2;
                if (_ram[mid].Off <= offset) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            if (idx < 0) return null;
            var data = new byte[count];
            var pos = offset;
            var outPos = 0;
            while (outPos < count)
            {
                if (idx >= _ram.Count) return null;
                var (off, buf) = _ram[idx];
                if (pos < off) return null;                 // gap
                var local = (int)(pos - off);
                if (local >= buf.Length) { idx++; continue; }
                var take = Math.Min(buf.Length - local, count - outPos);
                Buffer.BlockCopy(buf, local, data, outPos, take);
                pos += take;
                outPos += take;
                idx++;
            }
            return data;
        }

        private async Task<byte[]?> TryReadFromDiskAsync(long offset, int count, CancellationToken ct)
        {
            try
            {
                using var fs = new FileStream(_cacheFile, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Write, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buf = new byte[count];
                fs.Position = offset;
                var read = await fs.ReadAsync(buf, 0, count, ct).ConfigureAwait(false);
                if (read < count) return null;              // short → treat as miss
                return buf;
            }
            catch (IOException ex)
            {
                AppLog.W(Tag, $"cache read error (bypass+refetch): {ex.Message}");
                _owner._cache.Remove(CacheKey);            // FLAG_IGNORE_CACHE_ON_ERROR
                lock (_meta) { _diskLen = 0; _fetchPos = Math.Max(_fetchPos, 0); }
                return null;
            }
            catch { return null; }
        }

        /// <summary>Wait until the total length is known (unknown-length upstreams).</summary>
        public async Task EnsureLengthAsync(TimeSpan timeout, CancellationToken ct)
        {
            _forceFull = true;
            Wake();
            try
            {
                var deadline = DateTime.UtcNow + timeout;
                while (Length < 0 && !Eof && !ct.IsCancellationRequested)
                {
                    if (_workerFailed) return;   // v1.4.0: dead read-ahead loader can never produce a length — fail fast
                    if (DateTime.UtcNow >= deadline) return;
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    Wake();
                }
            }
            finally
            {
                _forceFull = false;
                Wake();
            }
        }

        // ── the SINGLE adaptive read-ahead worker ─────────────────────────────

        private void EnsureWorker()
        {
            lock (_meta)
            {
                if (Eof || _workerFailed) return;
                if (_worker != null && !_worker.IsCompleted) return;
                _worker = WorkerLoopAsync();
            }
        }

        private async Task WorkerLoopAsync()
        {
            try
            {
                var ct = _cts.Token;
                while (!ct.IsCancellationRequested)
                {
                    var target = _forceFull ? long.MaxValue : _owner.ReadAheadTargetBytes();
                    long ahead;
                    lock (_meta) ahead = _fetchPos - _demandPos;
                    if (Eof || (target > 0 && ahead >= target))
                    {
                        await _wake.WaitAsync(500, ct).ConfigureAwait(false);
                        continue;
                    }
                    var n = await FetchChunkAsync(ct).ConfigureAwait(false);
                    if (n == 0) break;   // EOF reached
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _workerFailed = true;
                AppLog.W(Tag, $"read-ahead loader stopped ({ex.GetType().Name}: {Truncate(ex.Message, 90)})");
                // the demand path still works: misses fetch ranges directly.
            }
        }

        private async Task<int> FetchChunkAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Length >= 0)
                {
                    lock (_meta)
                    {
                        if (_fetchPos >= Length) { Eof = true; return 0; }
                    }
                }
                if (_feedStream != null || _feedBuffer != null)
                {
                    var buf = new byte[FetchChunkBytes];
                    var n = await ReadFromFeedAsync(buf, buf.Length, ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        CloseFeed();
                        if (Length < 0)
                        {
                            lock (_meta) Length = _fetchPos;
                        }
                        lock (_meta) if (Length >= 0 && _fetchPos >= Length) Eof = true;
                        return 0;
                    }
                    _owner.OnBytesTransferred(n);
                    lock (_meta)
                    {
                        var off = _feedOffset;
                        // skip the part already on disk (cached prefix)
                        var skip = 0;
                        if (off < _diskLen)
                        {
                            skip = (int)Math.Min(n, _diskLen - off);
                            off += skip;
                            _feedOffset += skip;
                            n -= skip;
                        }
                        if (n > 0)
                        {
                            StoreChunk(off, buf, skip, n);
                            _feedOffset += n;
                            _fetchPos = Math.Max(_fetchPos, _feedOffset);
                            if (Length >= 0 && _fetchPos >= Length) Eof = true;
                        }
                    }
                    return n;
                }
                // ranged fetch from the current position — v1.4.1: PARALLEL LANES.
                // A single serialized range request per round-trip capped the
                // pipeline at one-TCP-stream speed (~4-8 Mbps on the field link)
                // no matter what the line could really do. Split each logical
                // fetch into FetchLanes consecutive ranges fetched CONCURRENTLY
                // (the playback client pools up to 16 connections/server) and
                // store the lanes IN ORDER — a failed/empty lane just ends the
                // contiguous prefix; lane 0's failure keeps the old semantics
                // (throw → the read-ahead loader stops; the demand path re-arms
                // it on the next client hit).
                long from;
                long len;
                lock (_meta) { from = _fetchPos; len = Length; }
                // v1.4.1: clamp the lanes to the KNOWN object length — never fire
                // a request that starts past EOF (it could only 416; the fetch
                // layer now maps 416→EOF anyway, but not firing it is cleaner
                // and keeps the origin's error rate down).
                var laneTasks = new List<Task<byte[]>>(FetchLanes);
                for (var k = 0; k < FetchLanes; k++)
                {
                    var off = from + (long)k * FetchChunkBytes;
                    if (len >= 0 && off >= len) break;
                    var cnt = FetchChunkBytes;
                    if (len >= 0 && off + cnt > len) cnt = (int)(len - off);
                    laneTasks.Add(_owner.FetchRangeAsync(RemoteUrl, Headers, off, cnt, ct));
                }
                var laneArr = laneTasks.ToArray();
                if (laneArr.Length == 0)
                {
                    // nothing fetchable (fetchPos already at/after a known EOF)
                    lock (_meta) { Eof = true; if (Length < 0) Length = from; }
                    return 0;
                }
                try
                {
                    var first = await laneArr[0].ConfigureAwait(false);
                    if (first.Length == 0)
                    {
                        lock (_meta)
                        {
                            Eof = true;
                            if (Length < 0) Length = from;
                        }
                        return 0;
                    }
                    long total = first.Length;
                    lock (_meta) StoreChunk(from, first, 0, first.Length);
                    var laneStartOff = from;    // offset of the NEXT lane to store
                    for (var k = 1; k < laneArr.Length; k++)
                    {
                        byte[]? b = null;
                        try { b = await laneArr[k].ConfigureAwait(false); }
                        catch { b = null; }
                        if (b == null || b.Length == 0) break;
                        lock (_meta) StoreChunk(laneStartOff + first.Length, b, 0, b.Length);
                        laneStartOff += first.Length;
                        first = b;              // the next lane stores after THIS lane's bytes
                        total += b.Length;
                        if (b.Length < FetchChunkBytes) break;    // short lane = true end of object
                    }
                    _owner.OnBytesTransferred(total);
                    lock (_meta)
                    {
                        _fetchPos = Math.Max(_fetchPos, from + total);
                        if (Length >= 0 && _fetchPos >= Length) Eof = true;
                    }
                    return (int)total;
                }
                finally
                {
                    ObserveLaneFaults(laneArr);
                }
            }
            finally
            {
                try { _gate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        /// <summary>Read a chunk from the live resolution response (buffer prefix + body).</summary>
        private async Task<int> ReadFromFeedAsync(byte[] buf, int count, CancellationToken ct)
        {
            var total = 0;
            if (_feedBuffer != null)
            {
                var avail = _feedBuffer.Length - _feedBufferPos;
                if (avail > 0)
                {
                    var take = Math.Min(avail, count);
                    Buffer.BlockCopy(_feedBuffer, _feedBufferPos, buf, 0, take);
                    _feedBufferPos += take;
                    total = take;
                }
                if (_feedBufferPos >= _feedBuffer.Length) _feedBuffer = null;
                if (total == count) return total;
            }
            if (_feedStream != null)
            {
                var n = await StreamProxy.ReadAtMostAsync(_feedStream, buf, count - total, ct).ConfigureAwait(false);
                total += n;
            }
            return total;
        }

        private void CloseFeed()
        {
            try { _feedResponse?.Dispose(); } catch { }
            _feedResponse = null;
            _feedStream = null;
            _feedBuffer = null;
            _feedBufferPos = 0;
        }

        // ── chunk ingestion (RAM window + disk write-through) ────────────────

        /// <summary>Store a fetched chunk into the RAM window and spool it to disk (call under _meta).</summary>
        private void StoreChunk(long offset, byte[] buf, int start, int len)
        {
            // RAM: contiguous append or bounded out-of-order
            if (offset == _ramEnd)
            {
                var chunk = new byte[len];
                Buffer.BlockCopy(buf, start, chunk, 0, len);
                _ram.Add((offset, chunk));
                _ramBytes += len;
                _ramEnd = offset + len;
            }
            else
            {
                if (_ooo.TryGetValue(offset, out var old)) _oooBytes -= old.Length;
                var chunk = new byte[len];
                Buffer.BlockCopy(buf, start, chunk, 0, len);
                _ooo[offset] = chunk;
                _oooBytes += len;
                if (_oooBytes > 8L << 20)
                {
                    _ooo.Clear();
                    _oooBytes = 0;
                }
            }

            // disk write-through: append when contiguous with the cached prefix
            if (offset == _diskLen)
            {
                try
                {
                    _diskWriter ??= new FileStream(_cacheFile, FileMode.OpenOrCreate, FileAccess.Write,
                        FileShare.Read | FileShare.Write, FetchChunkBytes, FileOptions.Asynchronous);
                    _diskWriter.Position = _diskLen;
                    _diskWriter.Write(buf, start, len);
                    _diskLen += len;
                    _owner._cache.NoteBytes(CacheKey, _diskLen);
                }
                catch (IOException ex)
                {
                    AppLog.W(Tag, $"disk spool failed (RAM-only): {ex.Message}");
                    try { _diskWriter?.Dispose(); } catch { }
                    _diskWriter = null;
                }
            }

            EvictRam();
            _owner._cache.EvictIfNeeded();
        }

        private void EvictRam()
        {
            var cap = _owner.WindowCapBytes();
            var back = _owner.RamBackBufferBytes();
            while (_ram.Count > 0)
            {
                var (off, b) = _ram[0];
                var end = off + b.Length;
                var stale = end <= _demandPos - back;
                var over = _ramBytes > cap && _ram.Count > 1;
                if (!stale && !over) break;
                _ram.RemoveAt(0);
                _ramBytes -= b.Length;
            }
        }
    }

    /// <summary>Tiny auto-reset async signal (single waiter wake).</summary>
    private sealed class AsyncSignal
    {
        private readonly SemaphoreSlim _sem = new(0, int.MaxValue);
        public void Set()
        {
            if (_sem.CurrentCount == 0)
            {
                try { _sem.Release(); } catch { }
            }
        }

        public async Task WaitAsync(int ms, CancellationToken ct)
        {
            try { await _sem.WaitAsync(ms, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }
    }
}
