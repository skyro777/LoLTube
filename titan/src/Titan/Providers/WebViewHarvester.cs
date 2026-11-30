using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Titan.Data;
using Titan.Util;

namespace Titan.Providers;

/// <summary>Wait profile of one harvest (contract section 3 I-3): overall window,
/// dead-page break, manifest grace and the mapple "require playing" profile.</summary>
public struct HarvestWaits
{
    public int TimeoutMs;
    public int DeadPageBreakMs;
    public int ManifestGraceMs;
    public bool RequirePlaying;

    public HarvestWaits(
        int timeoutMs = 45_000,
        int deadPageBreakMs = 20_000,
        int manifestGraceMs = 12_000,
        bool requirePlaying = false)
    {
        TimeoutMs = timeoutMs;
        DeadPageBreakMs = deadPageBreakMs;
        ManifestGraceMs = manifestGraceMs;
        RequirePlaying = requirePlaying;
    }
}

/// <summary>
/// Loads a provider's embed page inside an offscreen WebView2 and watches the page's own
/// network layer (XHR / fetch / media element) until the real video manifest (m3u8 / mpd /
/// mp4) shows up. The page does all the crypto/token work itself, so nothing
/// provider-specific has to be replicated natively.
///
/// Port of com.loltube.app.providers.WebViewHarvester (Kotlin). The WebView is muted,
/// popups are blocked, cross-origin navigations (popunder ad redirects) are cancelled,
/// and the injected <see cref="HookJs"/> hook reports candidates / site subtitles /
/// mapple's 13-source probe through the WebView2 shim bridge.
///
/// Host strategy (task-specified): the WebView2 lives in a WPF Window created on the
/// application Dispatcher. The window IS shown — a shown-but-offscreen HWND (Left/Top
/// -32000, WindowStyle.None, no taskbar entry, ShowActivated=false) keeps the message
/// pump live and keeps Chromium from treating the page as hidden (hidden pages get
/// their timers throttled, which would slow the mapple probe's 1.5 s bootstrap watcher),
/// while nothing is ever rendered on the user's screen.
/// </summary>
public sealed class WebViewHarvester
{
    private const string Tag = "Harvest";

    // ── shared state (bridge callbacks arrive on the WebView2/UI thread, the
    //    immediate-subtitle download on the thread pool — everything goes through _gate) ──
    private readonly object _gate = new();
    private readonly List<StreamCandidate> _candidates = new();
    private readonly List<SiteSubtitle> _siteSubs = new();
    private readonly List<MappleProbeEntry> _mappleProbe = new();
    private List<TrackInfo> _capturedTracks = new();      // Kotlin capturedSubs (rich form)
    private long _lastActivityMs;
    private bool _sawFragment;
    private bool _sawPlaying;
    private bool _mappleProbeDone;
    private string _pageHost = "";
    private string _prefSubLang = "en";
    private bool _longNudges;
    private string _providerTitle = "";
    private Task? _subFetchTask;
    private int _subFetchRunning;
    private int _lastSubStatus;
    private int _busy;

    // ── host lifetime ──
    private Window? _window;
    private WebView2? _webView;
    private CoreWebView2? _core;
    private CoreWebView2Environment? _environment;
    private Dispatcher? _dispatcher;

    /// <summary>Hosts currently alive (leak guard — the finalizer closes any orphan).</summary>
    private static readonly ConcurrentDictionary<Window, byte> LiveHosts = new();

    /// <summary>Monotonic clock (the Kotlin SystemClock.elapsedRealtime() equivalent).</summary>
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    private static long ElapsedMs() => (long)(Stopwatch.GetTimestamp() * TicksToMs);

    // ─────────────────────────────────────────────────────────────────────────────
    // harvest()
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads <paramref name="embedUrl"/> and waits until a video manifest is very likely
    /// captured. Returns the stream candidates, the subtitle listing the page itself
    /// requested (via the /wyzie proxy), the subtitle FILE the page actually downloaded
    /// for its auto-selected language track, and — the important one — mapple's
    /// per-source quality table from the direct probe. <paramref name="prefLang"/> seeds
    /// the page's stored language so the site auto-selects (and downloads) the track it
    /// would pair with THIS stream copy.
    /// </summary>
    public async Task<HarvestResult> HarvestAsync(string embedUrl, string prefLang, HarvestWaits waits)
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            throw new InvalidOperationException("HarvestAsync is already running on this WebViewHarvester instance");
        }

        var app = Application.Current;
        if (app is null)
        {
            Interlocked.Exchange(ref _busy, 0);
            throw new InvalidOperationException("requires WPF application");
        }
        var dispatcher = app.Dispatcher;

        try
        {
            ResetState();
            _prefSubLang = string.IsNullOrWhiteSpace(prefLang) ? "en" : prefLang;
            _pageHost = TryHost(embedUrl);
            _longNudges = waits.RequirePlaying;

            HarvestHost? host = null;
            CancellationTokenSource? nudgeCts = null;
            Task? nudgeTask = null;
            try
            {
                host = await RunOnDispatcherAsync(dispatcher, () => CreateHostAsync(embedUrl, waits.RequirePlaying));

                // native muted-play() nudge loop — belt-and-braces on top of the hook's
                // own setInterval nudger (90 presses for the mapple/long profile, else 25,
                // every 1.5 s — the task-specified port of the Kotlin nudge counts)
                nudgeCts = new CancellationTokenSource();
                nudgeTask = RunNudgeLoopAsync(dispatcher, host.Core, waits.RequirePlaying ? 90 : 25, nudgeCts.Token);

                await WaitLoopAsync(waits);

                // grace period: let variant playlists / fragments land, and give the page's
                // auto-selected subtitle download a bounded window — the site fetches it
                // right around manifest time, and that file is the stream-coupled subtitle
                // we want to carry into playback. A listing landing late extends the
                // window a little (the site's own track download follows it by seconds).
                bool capturedAny;
                lock (_gate) capturedAny = _capturedTracks.Count > 0;
                long subDeadline = ElapsedMs() + (capturedAny ? 8_000 : 4_000);
                for (int i = 0; i < 8; i++) await Task.Delay(250);
                bool siteSubsEmpty;
                lock (_gate) siteSubsEmpty = _siteSubs.Count == 0;
                while (ElapsedMs() < subDeadline && siteSubsEmpty)
                {
                    await Task.Delay(250);
                    lock (_gate) siteSubsEmpty = _siteSubs.Count == 0;
                }

                // the immediate subtitle download (launched the moment the listing landed)
                // gets a short bounded join so its body ships with the result — but it
                // must never hold the harvest hostage (Kotlin: withTimeoutOrNull(2_500) join)
                try
                {
                    Task? subFetch;
                    lock (_gate) subFetch = _subFetchTask;
                    if (subFetch is not null && !subFetch.IsCompleted)
                    {
                        await Task.WhenAny(subFetch, Task.Delay(2_500));
                    }
                }
                catch (Exception) { /* never block on the subtitle */ }

                // document title (the Kotlin harvester never captured it; the Titan
                // HarvestResult carries it for the resolver's provider badge)
                if (host is not null)
                {
                    HarvestHost h = host;
                    try
                    {
                        _providerTitle = await RunOnDispatcherAsync(dispatcher, async () =>
                        {
                            var core = h.Core;
                            string? title = core.DocumentTitle;
                            if (string.IsNullOrEmpty(title))
                            {
                                try { title = UnquoteJson(await core.ExecuteScriptAsync("document.title")); }
                                catch (Exception) { /* page may be mid-teardown */ }
                            }
                            return title ?? "";
                        });
                    }
                    catch (Exception) { /* title is best-effort */ }
                }

                return Assemble();
            }
            finally
            {
                try { nudgeCts?.Cancel(); } catch (Exception) { /* nudge loop is cancellable */ }
                try { if (nudgeTask is not null) await Task.WhenAny(nudgeTask, Task.Delay(1_500)); }
                catch (Exception) { /* never block cleanup on a nudge */ }
                if (host is not null)
                {
                    await DestroyHostAsync(dispatcher, host);
                }
            }
        }
        catch (Exception t)
        {
            // Kotlin: AppLog.e("Harvest", "failed: ${t.message}") + partial result
            AppLog.E(Tag, $"failed: {t.Message}");
            return Assemble();
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// The wait loop — port of the Kotlin harvest() polling loop: 250 ms cadence,
    /// dead-page break, mapple early-exit (probe4k || probeDoneLive), manifest + grace
    /// quiet exit, overall timeout.
    /// </summary>
    private async Task WaitLoopAsync(HarvestWaits waits)
    {
        long start = ElapsedMs();
        int lastCandidateCount = 0;
        long deadline = start + Math.Max(250, waits.TimeoutMs);

        while (ElapsedMs() < deadline)
        {
            await Task.Delay(250); // the Kotlin poll cadence

            long t = ElapsedMs();
            int candCount;
            long lastActivity;
            bool sawFrag, sawPlaying, hasManifest, probe4k, probeDoneLive;
            lock (_gate)
            {
                candCount = _candidates.Count;
                lastActivity = _lastActivityMs;
                sawFrag = _sawFragment;
                sawPlaying = _sawPlaying;
                hasManifest = _candidates.Any(c =>
                    c.Kind is StreamKind.M3U8Master or StreamKind.M3U8Variant or StreamKind.Mpd);
                probe4k = _mappleProbe.Any(p => p.Height >= 2000 && !string.IsNullOrWhiteSpace(p.MasterUrl));
                probeDoneLive = _mappleProbeDone && _mappleProbe.Any(p => !string.IsNullOrWhiteSpace(p.MasterUrl));
            }

            if (lastActivity == 0 && t - start > waits.DeadPageBreakMs) break; // page appears dead

            long quietMs = lastActivity == 0 ? 0 : t - lastActivity;
            var grew = candCount > lastCandidateCount;
            if (grew) lastCandidateCount = candCount;

            // mapple: the DIRECT source probe is decisive — a probed 4K source (or a
            // complete probe table with a live source) resolves without waiting for the
            // page's rotation to actually hit play; playing or manifest+grace still
            // qualify (the rotation landed). vidfast/vidcore: any manifest + traffic.
            var earlyExit = waits.RequirePlaying
                ? probe4k || probeDoneLive || sawPlaying || (hasManifest && quietMs > waits.ManifestGraceMs)
                : hasManifest && (sawFrag || sawPlaying || quietMs > waits.ManifestGraceMs);
            if (earlyExit) break;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Host window + WebView2 wiring (Kotlin createWebView)
    // ─────────────────────────────────────────────────────────────────────────────

    private sealed record HarvestHost(Window Window, WebView2 WebView, CoreWebView2 Core);

    /// <summary>Runs on the application Dispatcher (see RunOnDispatcherAsync).</summary>
    private async Task<HarvestHost> CreateHostAsync(string embedUrl, bool requirePlaying)
    {
        var window = new Window
        {
            Title = "Titan",
            Width = 1280,
            Height = 800,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = false,
            // far offscreen (the classic minimized-window coordinate): the HWND and the
            // message pump are live, Chromium sees a visible page (no timer throttling),
            // and nothing renders on any monitor
            Left = -32000,
            Top = -32000,
        };
        var webView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Black };
        window.Content = webView;
        window.Show();

        _window = window;
        _webView = webView;
        _dispatcher = window.Dispatcher;
        LiveHosts[window] = 1;

        var env = await HookJs.GetSharedEnvironmentAsync();
        await webView.EnsureCoreWebView2Async(env);
        var core = webView.CoreWebView2 ?? throw new InvalidOperationException("CoreWebView2 unavailable");
        _core = core;
        _environment = env;

        // Kotlin settings port: javaScriptEnabled / domStorage / database / media autoplay
        // without gesture are WebView2 defaults; the UA per contract §3 I-3 (the Kotlin
        // createWebView sets no custom UA — the WebView uses the platform default); dev
        // tools off; web messaging on (the shim's postMessage path).
        core.Settings.UserAgent = HookJs.ChromeUserAgent;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsWebMessageEnabled = true;

        // Kotlin shouldOverrideUrlLoading: block cross-origin navigations (popunders)
        core.NavigationStarting += OnNavigationStarting;
        // Kotlin onCreateWindow → false: block window.open popunders
        core.NewWindowRequested += OnNewWindowRequested;
        // Kotlin onPageStarted/onPageFinished fallback re-injection of the whole hook
        // (the __loltube_hooked guard prevents double-hooking; the localStorage language
        // seeding deliberately re-runs)
        core.NavigationCompleted += OnNavigationCompleted;
        // the __loltube bridge — the shim posts {"m":method,"a":[args]} messages
        core.WebMessageReceived += OnWebMessageReceived;
        // the /wyzie LISTING proxy. NOTE (task deviation): the task asked for
        // ResourceContext.CmissedOrAll, which does not exist in WebView2 1.0.4370.26
        // (verified against WebView2.idl of the exact referenced SDK) — CoreWebView2WebResourceContext.All
        // is used instead. Requests served from Chromium's own cache never raise the
        // event, but the hook's in-page fetch sniffer still sees those bodies, and the
        // page fetches the listing with cache:no-store semantics each navigation.
        // ONLY the listing is intercepted — the /wyzie/{TOKEN} subtitle FILES pass
        // through untouched (the v0.10 wrong-timeline-subtitle lesson).
        core.WebResourceRequested += OnWebResourceRequested;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);

        // document-start hook injection (WebViewCompat.addDocumentStartJavaScript)
        await core.AddScriptToExecuteOnDocumentCreatedAsync(HookJs.BuildCode(_prefSubLang, requirePlaying));

        core.Navigate(embedUrl);
        return new HarvestHost(window, webView, core);
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        try
        {
            var host = TryHost(e.Uri);
            if (string.IsNullOrEmpty(_pageHost) || string.IsNullOrEmpty(host)) return; // Kotlin: null host → allow
            if (host != _pageHost)
            {
                e.Cancel = true;
                AppLog.I(Tag, $"blocked navigation to {host}");
            }
        }
        catch (Exception) { /* never break navigation handling */ }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        var core = _core;
        if (core is null) return;
        try
        {
            await core.ExecuteScriptAsync(HookJs.BuildCode(_prefSubLang, _longNudges));
        }
        catch (Exception t)
        {
            AppLog.W(Tag, $"hook re-injection failed: {t.Message}");
        }
    }

    /// <summary>Port of the Kotlin destroyWebView(): stopLoading, about:blank, destroy.</summary>
    private async Task DestroyHostAsync(Dispatcher dispatcher, HarvestHost host)
    {
        try
        {
            await RunOnDispatcherAsync(dispatcher, () =>
            {
                try
                {
                    var core = host.WebView.CoreWebView2;
                    try { core?.Stop(); } catch (Exception) { }
                    try { core?.Navigate("about:blank"); } catch (Exception) { }
                    host.Window.Close(); // tears down the HWND; the WebView2 controller releases
                }
                catch (Exception t)
                {
                    AppLog.I(Tag, $"destroy: {t.Message}");
                }
                return Task.CompletedTask;
            });
        }
        catch (Exception t)
        {
            AppLog.I(Tag, $"destroy: {t.Message}");
        }
        finally
        {
            Unhook(host);
        }
    }

    private void Unhook(HarvestHost host)
    {
        try
        {
            var core = host.Core;
            if (core is not null)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.WebMessageReceived -= OnWebMessageReceived;
                core.WebResourceRequested -= OnWebResourceRequested;
            }
        }
        catch (Exception) { /* tearing down */ }
        LiveHosts.TryRemove(host.Window, out _);
        _window = null;
        _webView = null;
        _core = null;
        _environment = null;
    }

    /// <summary>
    /// Finalizer-safe cleanup: if a harvest never reached its finally (an abandoned
    /// instance), marshal the host window close to the Dispatcher.
    /// </summary>
    ~WebViewHarvester()
    {
        try
        {
            var window = _window;
            if (window is null) return;
            var dispatcher = _dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted) return;
            if (LiveHosts.ContainsKey(window))
            {
                dispatcher.BeginInvoke(new Action(() => { try { window.Close(); } catch (Exception) { } }));
            }
        }
        catch (Exception) { /* finalizer must never throw */ }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // The muted play() nudge loop (task-specified, on top of the hook's own nudger).
    // The task's literal snippet `document.querySelector('video')?.muted=true` is not
    // valid JavaScript (optional chaining cannot be an assignment target), so the
    // guarded equivalent is used — same net effect (muted + volume 0 + play, caught).
    // ─────────────────────────────────────────────────────────────────────────────

    private const string NudgeScript =
        "try{var v=document.querySelector('video');if(v){v.muted=true;v.volume=0;var p=v.play();if(p&&p.catch)p.catch(function(){});}}catch(e){}";

    private static async Task RunNudgeLoopAsync(Dispatcher dispatcher, CoreWebView2 core, int maxNudges, CancellationToken ct)
    {
        for (var i = 0; i < maxNudges; i++)
        {
            try { await Task.Delay(1500, ct); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested) return;
            try
            {
                await RunOnDispatcherAsync(dispatcher, async () =>
                {
                    try { await core.ExecuteScriptAsync(NudgeScript); }
                    catch (Exception) { /* the page/window may be closing */ }
                });
            }
            catch (Exception) { /* dispatcher may be gone */ }
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // The __loltube bridge — port of the Kotlin @JavascriptInterface bodies (lines 154–239)
    // ─────────────────────────────────────────────────────────────────────────────

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? raw;
        try { raw = e.TryGetWebMessageAsString(); }
        catch (Exception) { return; }
        if (string.IsNullOrEmpty(raw)) return;
        var parsed = HookJs.ParseMessage(raw);
        if (parsed is null) return;
        var (method, a) = parsed.Value;
        switch (method)
        {
            case "onCandidate" when a.Count >= 2:
                OnCandidate(a[0] ?? "", a[1] ?? "");
                break;
            case "onState" when a.Count >= 1:
                OnState(a[0] ?? "");
                break;
            case "onSiteSubtitle" when a.Count >= 2:
                OnSiteSubtitle(a[0] ?? "", a[1] ?? "");
                break;
            case "onSiteSubListing" when a.Count >= 2:
                OnSiteSubListing(a[0] ?? "", a[1] ?? "");
                break;
            case "onMappleSource" when a.Count >= 3:
                OnMappleSource(a[0] ?? "", a[1] ?? "", a[2] ?? "");
                break;
            case "onMappleProbeDone" when a.Count >= 1:
                OnMappleProbeDone(a[0] ?? "");
                break;
        }
    }

    private void OnCandidate(string url, string kind)
    {
        var now = ElapsedMs();
        if (kind == "fragment")
        {
            // just activity: fragments mean the stream is actually flowing
            lock (_gate)
            {
                _sawFragment = true;
                _lastActivityMs = now;
            }
            return;
        }
        if (IsJunkUrl(url)) return;
        lock (_gate)
        {
            if (_candidates.Any(c => c.Url == url))
            {
                _lastActivityMs = now;
                return;
            }
            _candidates.Add(new StreamCandidate
            {
                Url = url,
                Kind = MapStreamKind(kind),
                CapturedAtMs = now,
            });
            AppLog.I(Tag, $"captured [{kind}] {Truncate(url, 160)}");
            _lastActivityMs = now;
        }
    }

    private void OnState(string state)
    {
        if (state != "playing") return;
        lock (_gate)
        {
            _sawPlaying = true;
            _lastActivityMs = ElapsedMs();
        }
        AppLog.I(Tag, "page reports playback started");
    }

    /// <summary>
    /// The page downloaded something that parses as a subtitle file — the SITE-SYNCED
    /// subtitle (matched to the exact stream copy), kept verbatim so playback never has
    /// to re-download it. ASS/SSA scripts count too: series tracks are frequently full
    /// SubStation Alpha files (no `--&gt;` timeline at all).
    /// </summary>
    private void OnSiteSubtitle(string url, string body)
    {
        if (body.Length < 150 || body.Length > 1_500_000) return;
        var isTimeline = body.Split(new[] { "-->" }, StringSplitOptions.None).Length >= 3; // one stray arrow is not a subtitle
        var isAss = body.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(body, "^Dialogue:", RegexOptions.IgnoreCase);
        if (!isTimeline && !isAss) return;
        lock (_gate)
        {
            if (_siteSubs.Any(s => s.Url == url)) return;
            var coupled = !url.Contains("/wyzie");
            _siteSubs.Add(new SiteSubtitle
            {
                Url = url,
                Body = body,
                Coupled = coupled,
                Lang = "",
                Label = "",
            });
            _lastActivityMs = ElapsedMs();
            AppLog.I(Tag, $"captured subtitle body {body.Length}b {(coupled ? "STREAM-COUPLED" : "generic")} <- {Truncate(url, 90)}");
        }
    }

    /// <summary>
    /// A response that carries a LISTING of subtitle tracks (mapple's fetchSubtitlesAction
    /// server action, or any JSON array with the {lang,label,url} track shape) — the
    /// site's OWN menu, parsed with the tolerant RSC/JSON extractor.
    /// </summary>
    private void OnSiteSubListing(string url, string body)
    {
        if (body.Length < 20 || body.Length > 1_500_000) return;
        if (body.Contains("-->")) return; // that's a subtitle file, not a listing
        var tracks = ParseListingTracks(body);
        if (tracks.Count == 0) return;
        lock (_gate)
        {
            if (tracks.Count <= _capturedTracks.Count) return; // keep the richer listing
            _capturedTracks = tracks;
            _lastActivityMs = ElapsedMs();
            AppLog.I(Tag, $"captured {tracks.Count} subtitle track(s) from player listing <- {Truncate(url, 80)}");
        }
        OnListingCaptured(tracks, "page listing");
    }

    /// <summary>DIRECT SOURCE CONTROL — one of mapple's 13 internal sources. height -1 = offline/failed, 0 = mp4.</summary>
    private void OnMappleSource(string source, string height, string url)
    {
        var h = int.TryParse(height, out var parsed) ? parsed : -1;
        lock (_gate)
        {
            if (_mappleProbe.Any(p => p.Source == source)) return;
            _mappleProbe.Add(new MappleProbeEntry
            {
                Source = source,
                Height = h,
                MasterUrl = url,
            });
            if (h >= 0 && !string.IsNullOrWhiteSpace(url))
            {
                // the probe master doubles as a candidate (the Titan StreamCandidate model
                // carries MappleSource/Height/FromProbe for exactly this)
                if (!_candidates.Any(c => c.Url == url))
                {
                    _candidates.Add(new StreamCandidate
                    {
                        Url = url,
                        Kind = StreamKind.M3U8Variant,
                        CapturedAtMs = ElapsedMs(),
                        MappleSource = source,
                        MappleSourceHeight = h,
                        FromProbe = true,
                    });
                }
                _lastActivityMs = ElapsedMs();
                var label = h > 0 ? $"{h}p" : "mp4";
                if (h >= 2000) label += " (4K!)";
                AppLog.I("MappleProbe", $"source {source} -> {label}");
            }
            else
            {
                AppLog.I("MappleProbe", $"source {source} offline/failed");
            }
        }
    }

    /// <summary>The probe walked all 13 sources (or as many as answered).</summary>
    private void OnMappleProbeDone(string count)
    {
        lock (_gate)
        {
            _mappleProbeDone = true;
            _lastActivityMs = ElapsedMs();
        }
        AppLog.I("MappleProbe", $"probe complete — {count} source(s) answered");
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // The subtitle listing capture layers (onListingCaptured / wyzie proxy)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// A subtitle listing just landed (wyzie proxy or the page's own action). The token
    /// URLs it carries are minted per-listing and ROTATE — the site's pick is downloaded
    /// RIGHT NOW, while the token is seconds old. The body lands in the site subs and
    /// ships with the stream.
    /// </summary>
    private void OnListingCaptured(IReadOnlyList<TrackInfo> tracks, string via)
    {
        if (tracks.Count == 0) return;
        var pick = PickSiteTrack(tracks, _prefSubLang);
        if (pick is null) return;
        if (Interlocked.CompareExchange(ref _subFetchRunning, 1, 0) != 0) return; // subFetchJob?.isActive
        AppLog.I("Subs", $"listing captured ({via}) — immediately downloading \"{pick.Display}\" (fresh token)");
        _subFetchTask = Task.Run(async () =>
        {
            try
            {
                var body = await DownloadTrackBodyAsync(pick);
                lock (_gate)
                {
                    if (body is not null && _siteSubs.All(s => s.Url != pick.Url))
                    {
                        _siteSubs.Add(new SiteSubtitle
                        {
                            Url = pick.Url,
                            Body = body,
                            Coupled = true,
                            Lang = pick.Language ?? "",
                            Label = pick.Display,
                        });
                        AppLog.I("Subs", $"IMMEDIATE subtitle downloaded: {body.Length}b \"{pick.Display}\" (fresh-token, site's own pick)");
                    }
                    else
                    {
                        AppLog.I("Subs", $"immediate download failed for \"{pick.Display}\" — the in-page fetch and fresh-refetch layers still cover it");
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _subFetchRunning, 0);
            }
        });
    }

    /// <summary>
    /// Ask the PAGE ITSELF to fetch the subtitle track (for listings the app proxied and
    /// re-served — the page's own JS never sees them). The download then runs with the
    /// page's origin, cookies and user-agent — identical to the site's own player
    /// fetching its auto-armed track.
    /// </summary>
    private static async Task FetchTrackInPageAsync(Dispatcher dispatcher, CoreWebView2 core, string pickUrl)
    {
        // the Kotlin builds this with a ${jsEscape(pickUrl)} template — that interpolation
        // point is substituted at runtime here
        var js = FetchTrackInPageTemplate.Replace("__PICK_URL__", JsEscape(pickUrl));
        await RunOnDispatcherAsync(dispatcher, async () =>
        {
            try { await core.ExecuteScriptAsync(js); }
            catch (Exception) { /* the page may be mid-navigation */ }
        });
    }

    private const string FetchTrackInPageTemplate = """
(function(){
  try {
    var u = "__PICK_URL__";
    fetch(u).then(function(r){ return r.ok ? r.text() : null; }).then(function(t){
      if (t && t.length > 150 &&
          (t.split('-->').length >= 3 || t.indexOf('[Script Info]') === 0 || /^Dialogue:/m.test(t))) {
        try { __loltube.onSiteSubtitle(u, t); } catch(e) {}
      }
    }).catch(function(){});
  } catch(e) {}
})();
""";

    /// <summary>Port of the Kotlin jsEscape (used for the fetchTrackInPage interpolation).</summary>
    private static string JsEscape(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");

    // ─────────────────────────────────────────────────────────────────────────────
    // The /wyzie listing proxy (Kotlin shouldInterceptRequest)
    // ─────────────────────────────────────────────────────────────────────────────

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var uri = new Uri(e.Request.Uri);
            // intercept ONLY the listing: {pageHost}/wyzie with an id query param.
            // The /wyzie/{TOKEN} subtitle FILE downloads must NOT be proxied — re-serving
            // them overwrote the content-type and made the page's own subtitle download
            // invisible to the sniffer (the historical wrong-timeline subtitle bug).
            if (uri.Host != _pageHost || uri.AbsolutePath != "/wyzie" || !QueryHasId(uri.Query)) return;

            var deferral = e.GetDeferral();
            _ = HandleWyzieListingAsync(uri, e, deferral);
        }
        catch (Exception t)
        {
            AppLog.I(Tag, $"wyzie proxy failed: {Truncate(t.Message, 60)}");
        }
    }

    private async Task HandleWyzieListingAsync(Uri uri, CoreWebView2WebResourceRequestedEventArgs e, CoreWebView2Deferral deferral)
    {
        try
        {
            // app-side fetch through the shared playback client with the site's referer
            // (Kotlin: OkHttp, User-Agent Net.UA, Referer https://{pageHost}/, Accept: application/json)
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", HookJs.ChromeUserAgent);
            request.Headers.TryAddWithoutValidation("Referer", $"https://{_pageHost}/");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            using var response = await Net.PlaybackClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return; // pass-through (Kotlin returns null)

            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (string.IsNullOrEmpty(body)) return;

            var parsed = ParseWyzieListingJson(body);
            if (parsed.Count > 0)
            {
                lock (_gate) _capturedTracks = parsed;
                AppLog.I(Tag, $"captured {parsed.Count} subtitle track(s) from page");
            }

            // re-serve the listing to the page as application/json — the HOOK_JS
            // fetch-sniffer in the page then still sees the body (capture path intact)
            var dispatcher = _dispatcher;
            if (dispatcher is not null)
            {
                await RunOnDispatcherAsync(dispatcher, () =>
                {
                    var env = _environment;
                    if (env is null) return Task.CompletedTask;
                    var content = new MemoryStream(Encoding.UTF8.GetBytes(body));
                    e.Response = env.CreateWebResourceResponse(
                        content, 200, "OK", "Content-Type: application/json; charset=utf-8\r\n");
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }

            // the two immediate layers (Kotlin): (1) app-side download of the site's own
            // pick (fresh token) and (2) the PAGE fetches the same track for us with its
            // own origin/cookies/UA — the bridge hands the body straight to the app
            if (parsed.Count > 0)
            {
                OnListingCaptured(parsed, "wyzie proxy");
                var pick = PickSiteTrack(parsed, _prefSubLang);
                var core = _core;
                if (pick is not null && core is not null && dispatcher is not null)
                {
                    await FetchTrackInPageAsync(dispatcher, core, pick.Url).ConfigureAwait(false);
                }
            }
        }
        catch (Exception t)
        {
            AppLog.I(Tag, $"wyzie proxy failed: {Truncate(t.Message, 60)}");
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>Kotlin: url.getQueryParameter("id") != null — key present, any value.</summary>
    private static bool QueryHasId(string query)
    {
        if (string.IsNullOrEmpty(query)) return false;
        var q = query.StartsWith('?') ? query[1..] : query;
        foreach (var kv in q.Split('&'))
        {
            if (kv.Split('=', 2)[0] == "id") return true;
        }
        return false;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Listing parsing / the site's own pick / the referer-ladder download
    // (ports of parseListingTracks + Wyzie.siteOrdered/pickSiteTrack/download,
    //  kept private so nothing outside the harvester depends on them)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Rich form of a listing track (the Kotlin Wyzie.Sub — the Titan
    /// WyzieTrack has no Encoding column, so the UTF-8-first ordering is kept here).</summary>
    private sealed record TrackInfo(string Display, string? Language, string Url, string? Encoding, bool? IsHearingImpaired);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Tolerant extractor (Kotlin parseListingTracks): the mapple listing arrives inside
    /// an RSC stream and the /wyzie one as a plain JSON array — scan for the first array
    /// of objects that carry the track shape.
    /// </summary>
    private static List<TrackInfo> ParseListingTracks(string body)
    {
        var result = new List<TrackInfo>();
        var open = body.IndexOf('[');
        if (open < 0) return result;
        var i = open;
        var n = body.Length;
        while (i < n)
        {
            var start = body.IndexOf('{', i);
            if (start < 0) break;
            var end = body.IndexOf('}', start);
            if (end < 0) break;
            var url = FindJsonString(body, start, end, "url");
            if (url is null || !url.StartsWith("http", StringComparison.Ordinal))
            {
                i = end + 1;
                continue;
            }
            var lang = FindJsonString(body, start, end, "lang") ?? FindJsonString(body, start, end, "language");
            var label = FindJsonString(body, start, end, "label")
                        ?? FindJsonString(body, start, end, "display")
                        ?? lang;
            var hi = Regex.IsMatch(
                body.Substring(start, end - start + 1),
                "\"isHearingImpaired\"\\s*:\\s*true",
                RegexOptions.IgnoreCase);
            result.Add(new TrackInfo(
                label ?? "track", lang, url, FindJsonString(body, start, end, "encoding"), hi));
            i = end + 1;
        }
        return result.DistinctBy(t => t.Url).Where(t => !string.IsNullOrWhiteSpace(t.Url)).ToList();
    }

    /// <summary>Reads a JSON string field of the object spanning [start, end] of `body` (the Kotlin `str` helper).</summary>
    private static string? FindJsonString(string body, int start, int end, string key)
    {
        var k = body.IndexOf("\"" + key + "\"", start, StringComparison.Ordinal);
        if (k < 0 || k > end) return null;
        var colon = body.IndexOf(':', k);
        if (colon < 0 || colon > end) return null;
        var j = colon + 1;
        var n = body.Length;
        while (j < n && char.IsWhiteSpace(body[j])) j++;
        if (j >= n || body[j] != '"') return null;
        var sb = new StringBuilder();
        j++;
        while (j < n && body[j] != '"')
        {
            if (body[j] == '\\' && j + 1 < n) j++;
            sb.Append(body[j]);
            j++;
        }
        return sb.ToString();
    }

    /// <summary>The /wyzie listing JSON (Kotlin: Net.json.decodeFromString(ListSerializer(Sub.serializer())).filter{ url.isNotBlank() }).</summary>
    private static List<TrackInfo> ParseWyzieListingJson(string body)
    {
        try
        {
            var subs = JsonSerializer.Deserialize<List<WyzieJsonTrack>>(body, JsonOpts);
            if (subs is null) return new List<TrackInfo>();
            return subs
                .Where(s => !string.IsNullOrWhiteSpace(s.url))
                .Select(s => new TrackInfo(
                    string.IsNullOrEmpty(s.display) ? (s.language ?? "track") : s.display,
                    s.language, s.url, s.encoding, s.isHearingImpaired))
                .ToList();
        }
        catch (JsonException)
        {
            return new List<TrackInfo>();
        }
    }

    /// <summary>The wyzie listing JSON shape (Kotlin Wyzie.Sub).</summary>
    private sealed class WyzieJsonTrack
    {
        public string display { get; set; } = "";
        public string? language { get; set; }
        public string url { get; set; } = "";
        public string? encoding { get; set; }
        public bool? isHearingImpaired { get; set; }
    }

    /// <summary>The SITES' OWN selection algorithm (Kotlin Wyzie.siteOrdered + pickSiteTrack):
    /// sort the listing UTF-8-encoding-first, non-HI before HI, then arm the FIRST track
    /// of the stored language, English as the fallback.</summary>
    private static TrackInfo? PickSiteTrack(IReadOnlyList<TrackInfo> pool, string prefLang)
    {
        var pref = prefLang.ToLowerInvariant();
        var sorted = pool
            .OrderBy(t => string.Equals(t.Encoding ?? "", "UTF-8", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(t => t.IsHearingImpaired == true ? 1 : 0)
            .ToList();
        var langMatches = sorted.Where(s =>
        {
            var l = (s.Language ?? "").ToLowerInvariant();
            var d = (s.Display ?? "").ToLowerInvariant();
            return l == pref || l.StartsWith(pref, StringComparison.Ordinal) || d.StartsWith(pref, StringComparison.Ordinal);
        });
        var englishFallback = sorted.Where(s =>
            (s.Language ?? "").ToLowerInvariant() == "en"
            || (s.Display ?? "").ToLowerInvariant().Contains("english", StringComparison.Ordinal));
        var ordered = langMatches.Concat(englishFallback).DistinctBy(s => s.Url).ToList();
        return ordered.Count > 0 ? ordered[0] : null;
    }

    private static WyzieTrack ToWyzieTrack(TrackInfo t) => new()
    {
        Lang = t.Language ?? "",
        Label = t.Display,
        Url = t.Url,
        IsHearingImpaired = t.IsHearingImpaired == true,
        Ext = "",
    };

    /// <summary>
    /// The referer-ladder subtitle download (Kotlin Wyzie.download, minus the cache file —
    /// the harvester only needs the body). Retries with several Referer strategies since
    /// the subtitle hosts' hot-link rules vary; validates the payload looks like one.
    /// </summary>
    private async Task<string?> DownloadTrackBodyAsync(TrackInfo pick)
    {
        var referers = new List<string>();
        if (pick.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var host = TryHost(pick.Url);
            if (!string.IsNullOrEmpty(host)) referers.Add($"https://{host}/");
        }
        // mapple's own track URLs are served under its origins
        referers.Add("https://mappletv.uk/");
        referers.Add("https://mapple.fun/");
        referers.Add("https://vidfast.vc/");
        referers.Add("https://vidcore.io/");
        referers.Add(""); // no referer at all

        foreach (var referer in referers.Distinct())
        {
            string? body = null;
            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, pick.Url);
                request.Headers.TryAddWithoutValidation("User-Agent", HookJs.ChromeUserAgent);
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
                if (referer.Length > 0) request.Headers.TryAddWithoutValidation("Referer", referer);
                using var response = await Net.PlaybackClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _lastSubStatus = (int)response.StatusCode;
                    continue;
                }
                body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                body = null;
            }
            if (body is null || !LooksLikeSubtitle(body)) continue;
            AppLog.I("Wyzie", $"subtitle {pick.Display} downloaded ({body.Length} chars, referer={(referer.Length == 0 ? "none" : referer)})");
            return body;
        }
        // the status tells the next session whether the token expired (404), was
        // challenged (403) or was rate-limited (429)
        AppLog.E("Wyzie", $"subtitle download failed (HTTP {_lastSubStatus}): {pick.Url}");
        return null;
    }

    private static bool LooksLikeSubtitle(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length < 12) return false;
        var t = body.TrimStart('\uFEFF', ' ');
        return t.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
               || t.Contains("-->")
               || Regex.IsMatch(t, @"^\s*\d+\s*$", RegexOptions.Multiline)
               // SubStation Alpha — series tracks are frequently full ASS scripts
               || LooksLikeAss(t);
    }

    private static bool LooksLikeAss(string body) =>
        body.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase)
        || Regex.IsMatch(body, "^Dialogue:", RegexOptions.IgnoreCase);

    // ─────────────────────────────────────────────────────────────────────────────
    // Junk URL filtering (Kotlin companion object)
    // ─────────────────────────────────────────────────────────────────────────────

    private static readonly string[] JunkHostSuffixes =
    {
        "doubleclick.net", "googlesyndication.com", "google-analytics.com",
        "googleadservices.com", "adservice.google.com", "googletagmanager.com",
        "gstatic.com", "googleapis.com", "google.com", "youtube.com", "youtu.be",
        "cloudflareinsights.com", "facebook.com", "facebook.net", "hotjar.com",
        "histats.com", "scorecardresearch.com", "adsrvr.org", "taboola.com",
        "outbrain.com", "popads.net", "llvpn.com", "urbanfungose.com",
        "rapidadexchange.com", "exoclick.com", "exosrv.com", "juicyads.com",
        "trafficjunky.net", "propellerads.com", "mgid.com", "revcontent.com",
        "ythd.org", "aclib.net", "llkdb.com", "adtraction.com", "adroll.com",
        "criteo.com", "bidswitch.net", "sharethrough.com", "openx.net",
        "rubiconproject.com", "pubmatic.com", "smartadserver.com", "casalemedia.com",
    };

    private static bool IsJunkUrl(string url)
    {
        var u = url.ToLowerInvariant();
        if (u.StartsWith("blob:") || u.StartsWith("data:")) return true;
        if (u.Contains("/wyzie")) return true; // subtitles endpoint, not video
        if (u.Contains("clearkey") || u.Contains("/ads/") || u.Contains("/ad/")) return true;
        string host;
        try
        {
            host = new Uri(url).Host;
        }
        catch (Exception)
        {
            return true;
        }
        if (string.IsNullOrEmpty(host)) return true;
        return JunkHostSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }

    private static StreamKind MapStreamKind(string kind) => kind switch
    {
        "m3u8" => StreamKind.M3U8Variant,
        "mpd" => StreamKind.Mpd,
        "mp4" => StreamKind.Mp4,
        _ => StreamKind.Unknown,
    };

    // ─────────────────────────────────────────────────────────────────────────────
    // plumbing
    // ─────────────────────────────────────────────────────────────────────────────

    private void ResetState()
    {
        lock (_gate)
        {
            _candidates.Clear();
            _siteSubs.Clear();
            _mappleProbe.Clear();
            _capturedTracks = new List<TrackInfo>();
            _lastActivityMs = 0;
            _sawFragment = false;
            _sawPlaying = false;
            _mappleProbeDone = false;
            _providerTitle = "";
        }
    }

    private HarvestResult Assemble()
    {
        lock (_gate)
        {
            return new HarvestResult
            {
                Candidates = _candidates.ToList(),
                SiteSubs = _siteSubs.ToList(),
                ListingTracks = _capturedTracks.Select(ToWyzieTrack).ToList(),
                MappleProbe = _mappleProbe.ToList(),
                ProviderTitle = _providerTitle,
                Probe4k = _mappleProbe.Any(p => p.Height >= 2000 && !string.IsNullOrWhiteSpace(p.MasterUrl)),
                ProbeDoneLive = _mappleProbeDone && _mappleProbe.Any(p => !string.IsNullOrWhiteSpace(p.MasterUrl)),
            };
        }
    }

    private static async Task<T> RunOnDispatcherAsync<T>(Dispatcher dispatcher, Func<Task<T>> func)
    {
        var op = dispatcher.InvokeAsync(func);
        var inner = await op.Task.ConfigureAwait(false);
        return await inner.ConfigureAwait(false);
    }

    private static async Task RunOnDispatcherAsync(Dispatcher dispatcher, Func<Task> func)
    {
        var op = dispatcher.InvokeAsync(func);
        var inner = await op.Task.ConfigureAwait(false);
        await inner.ConfigureAwait(false);
    }

    private static string TryHost(string url)
    {
        try { return new Uri(url).Host; }
        catch (Exception) { return ""; }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static string? UnquoteJson(string json)
    {
        if (string.IsNullOrEmpty(json) || json == "null") return null;
        try { return JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return json.Trim('"'); }
    }
}
