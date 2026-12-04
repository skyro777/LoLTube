using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Titan.Data;
using Titan.Providers;
using Titan.Util;

// ─────────────────────────────────────────────────────────────────────────────
// PlayerController — the Titan player orchestrator (contract §3 I-2b).
//
// Faithful port of LoLTube Android:
//   - player/PlayerViewModel.kt (the whole 1693-line state machine: routing,
//     watchdogs, the self-healing recovery ladder, subtitle pre-attach,
//     progress/auto-next, series mapple quality hunt, WebView fallback)
//   - PlayerEngine.kt applyQualityMode (the 4K lock + honest ladder labels)
//
// Engine layer is MpvHost (child mpv + JSON IPC) fed through StreamProxy
// (127.0.0.1 buffer engine) instead of ExoPlayer + OkHttp/CacheDataSource.
// All Android constants/messages are carried over verbatim (spec §2.11 / §5).
// ─────────────────────────────────────────────────────────────────────────────

namespace Titan.Player;

public enum PlayerPhase { Idle, LoadingMeta, Resolving, Preparing, Ready, Failed, WebViewFallback }

/// <summary>A subtitle track the in-player Subs menu can show.
/// Provenance: "Site-synced" (captured coupled with this stream copy),
/// "Site fallback" (site's own listing / non-coupled capture) or "Wyzie"
/// (the generic index fallback). Drives the sync-offset doctrine:
/// site-paired tracks arm at 0 ms, Wyzie tracks at the persisted
/// per-provider offset.</summary>
public sealed record SubTrackUi(
    string Label,
    string Provenance,
    SiteSubtitle? Site,
    WyzieTrack? Track,
    string Body,
    List<SubtitleCue> Cues)
{
    public SubTrackUi() : this("", "", null, null, "", new()) { }
}

/// <summary>One entry of the in-player episodes menu (loaded by the UI via Cinemeta).</summary>
public sealed record SeasonEpisodeUi(
    int Season,
    int Episode,
    string Name,
    string Thumbnail = "",
    bool Watched = false)
{
    public SeasonEpisodeUi() : this(0, 0, "") { }
}

public sealed class PlayerController : IDisposable, IAsyncDisposable
{
    // ── constants (spec §2.11 / §5 — Android parity) ─────────────────────────
    private const int PosLoopMs = 400;            // position/watchdog loop
    private const int ProgressSaveMs = 5_000;     // progress save cadence
    private const int ProgressMinPosMs = 5_000;   // never save the first 5 s
    private const int StallLockedMs = 25_000;    // 4K lock: hold quality, be patient
    private const int StallFirstReadyMs = 12_000;
    private const int StallInitialMs = 20_000;    // first-open stall
    private const int StallStage1Ms = 12_000;     // stage 1 → 2
    private const int StallStage2Ms = 15_000;     // stage 2 → provider switch
    private const int IdleWedgeMs = 10_000;       // wedged loader (no events at all)
    private const int IdleRebuildMax = 2;
    // v1.4.0: mpv's initial open (loadfile ACK → file-loaded) is legitimately
    // SILENT — every observed property stays "unavailable" until the demuxer
    // exists, so no property-change can arrive during it (mpv source: the
    // properties are gated on playback_initialized / demuxer != NULL). The old
    // guard fired 10 s after the ACK and tore down HEALTHY opens.
    private const int OpenWedgeMs = 45_000;       // pre-file-loaded backstop (stuck open)
    private const int PostOpenEscalateMs = 30_000; // after rebuild budget: idle → source switch
    private const int CleanResetMs = 20_000;      // 20 s clean → recovery ladder re-arms
    private const int RebufferWindowMs = 60_000;
    private const int RebufferCap = 4;            // 4/min → session 1080 cap
    private const int AutoReconnectCap = 3;        // link-expiry re-resolves …
    private const int AutoReconnectWindowMs = 5 * 60_000; // … per 5 min window
    private const long TokenExpiryPlayedMs = 5 * 60_000;   // >5 min played ⇒ expiry class
    private const int SubPreAttachBudgetMs = 10_000;
    private const int SubDownloadBudgetMs = 6_000;
    private const int SubFreshListingBudgetMs = 9_000;
    private const int AutoNextArmRemainingSec = 20; // arm countdown this close to the end
    private const int AutoNextCountdownInitSec = 8;
    private const int SyncOffsetMaxMs = 60_000;
    private const int Ladder4kThreshold = 2000;
    private const int BandwidthSaveIntervalMs = 15_000;
    private const long WarmStartMinBps = 200_000;
    private const int StretchMinPct = 100, StretchMaxPct = 160;

    /// <summary>Seek step for keyboard/remote skip (spec §2.11).</summary>
    public const int SeekStepSec = 15;

    // ── engine + services ────────────────────────────────────────────────────
    private readonly SynchronizationContext? _uiCtx;
    private readonly MpvHost _mpv;
    private readonly StreamProxy _proxy;
    private readonly StreamResolver _resolver;
    private bool _proxyStarted;
    private readonly TaskCompletionSource _attachTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IntPtr _hwnd;
    private bool _attachedOnce;
    private CancellationTokenSource? _loopsCts;
    private Task? _loopsTask;
    private bool _disposed;

    private AppSettings S => SettingsStore.Current.S;

    // ── public observable state ─────────────────────────────────────────────
    public event Action? StateChanged;
    /// <summary>Raised when auto-next arms ("Up next" panel).</summary>
    public event Action<SeasonEpisodeUi>? UpNext;

    public PlayerPhase Phase { get; private set; } = PlayerPhase.Idle;
    public string StatusText { get; private set; } = "";
    public string ErrorMessage { get; private set; } = "";
    public bool IsPlaying { get; private set; }
    public double PositionSec { get; private set; }
    public double DurationSec { get; private set; }
    public double BufferAheadSec { get; private set; }
    public string QualityLabel { get; private set; } = "";
    public QualityMode QualityModeEnum => _qualityMode;
    public ProviderId? CurrentProvider => _currentStream?.Provider;
    public string CurrentProviderName => _currentStream is { } s ? ProviderLabel(s.Provider) : "";
    public string MappleSource => _currentStream?.MappleSource ?? "";
    public int MappleSourceHeight => _currentStream?.MappleSourceHeight ?? 0;
    public int LadderTop => _ladderTop ?? 0;
    public double BandwidthBps { get; private set; }
    public int RebuffersLast60s { get; private set; }
    public List<SubTrackUi> ActiveSubTracks { get; private set; } = new();
    public int SelectedSubIndex { get; private set; } = -1;
    public int ActiveSubIndex => SelectedSubIndex;
    public List<SubtitleCue> ActiveSubCues { get; private set; } = new();
    public string ActiveSubLabel { get; private set; } = "";
    public int SyncOffsetMs { get; private set; }
    public List<string> ProvidersTried { get; private set; } = new();
    public int Volume { get; private set; } = 100;
    public bool Muted { get; private set; } = false;
    public int? AutoNextCountdownSec { get; private set; }
    public string WebViewUrl { get; private set; } = "";
    public List<SeasonEpisodeUi> Episodes { get; private set; } = new();
    public MediaDetails? Details => _details;
    public long CacheBytesUsed => _proxy.CacheBytesUsed;

    // ── mpv-side track/stats surface (Audio menu / embedded subs / Stats) ─────
    /// <summary>Audio tracks of the loaded stream (mpv track-list, type audio).</summary>
    public IReadOnlyList<MpvTrack> AudioTracks => _mpv.Tracks.Where(t => t.IsAudio).ToList();
    /// <summary>Subtitle tracks embedded in the stream manifest (type sub).</summary>
    public IReadOnlyList<MpvTrack> EmbeddedSubTracks => _mpv.Tracks.Where(t => t.IsSub).ToList();
    /// <summary>True while an embedded (mpv-side) subtitle is rendering — the app-side overlay hides.</summary>
    public bool EmbeddedSubActive { get; private set; }
    /// <summary>Label of the selected audio track (menu button text).</summary>
    public string ActiveAudioLabel { get; private set; } = "";
    /// <summary>VO + decoder dropped frames (stats panel).</summary>
    public int DroppedFrames { get; private set; }
    /// <summary>Demuxer video bitrate estimate (bps; 0 until measured).</summary>
    public double VideoBitrateBps { get; private set; }
    /// <summary>Decoded video size (video-params w/h; 0 until known).</summary>
    public int VideoWidth { get; private set; }
    public int VideoHeight { get; private set; }
    /// <summary>Stream kind of the current stream (derived from the resolved URL: HLS / DASH / file).</summary>
    public string StreamKind
    {
        get
        {
            var url = _currentStream?.Url ?? "";
            if (url.Length == 0) return "";
            if (url.Contains(".mpd", StringComparison.OrdinalIgnoreCase)) return "DASH";
            if (url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) return "HLS";
            if (url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)) return "MP4";
            return "HTTP";
        }
    }

    // ── playback session state ───────────────────────────────────────────────
    private PlayRequest? _currentRequest;
    private ResolvedStream? _currentStream;
    private string _currentLocalUrl = "";
    private ProviderId? _forcedProvider;
    private MediaDetails? _details;
    private int _playGen;                       // stale-async guard
    private string _lastResolveStatus = "";

    // quality / aspect / stretch
    private QualityMode _qualityMode = QualityMode.Auto;
    private AspectMode _aspectMode = AspectMode.Auto;
    private int _stretchYPct = 100, _stretchXPct = 100;
    private int? _ladderTop;
    private int? _sessionDecoderCap;
    private bool _hwdecVerified;

    // routing + failure memory (PlayerViewModel parity)
    private readonly HashSet<ProviderId> _failedProviders = new();
    private readonly Dictionary<ProviderId, int> _playbackFailCounts = new();
    private readonly List<long> _autoReconnectTimes = new();
    private bool _autoReResolved;
    private bool _mappleQualityProbed;

    // watchdog state
    private long _bufferingSinceMs;
    private int _stallStage;
    private bool _hadFirstReady;
    private bool _readySinceLastResolve;
    private bool _switchingSource;
    private bool _stalledNow;
    private bool _playingClean;
    private long _cleanSinceMs;
    private int _recoveryStage;
    private int _idleRebuilds;
    private bool _idleBudgetLogged;
    private readonly List<long> _rebufferTimes = new();
    private bool _isUserPaused;
    private bool _pausedForCache;
    private double _cacheStatePct = -1;
    private long _lastMpvEventMs;
    private double _lastTimePos;
    private long _lastTimePosChangeMs;

    // v1.4.0 open-lifecycle bookkeeping
    private bool _fileLoadedSeen;      // file-loaded arrived for the CURRENT load attempt
    private long _loadSentMs;          // when the current loadfile was accepted (TickCount64)
    private bool _rebuildInFlight;     // mutual exclusion: FullRebuild/reprepare vs watchdogs
    private long _idleBudgetSpentMs;   // when the rebuild budget was logged (escalation timer)
    // v1.4.0 review pass one-shot/epoch guards: mpv fires BOTH eof-reached AND
    // end-file{eof} at a natural EOF, and BOTH end-file{error} AND idle on a
    // failed open — each path must be taken once per load attempt, and
    // end-file{error} must be bound to a start-file of the SAME attempt (a
    // source switch aborts the old stream and its death must never be blamed
    // on the new one).
    private bool _endedForAttempt;      // OnMpvEnded already ran for this attempt
    private bool _fileEndedSeen;        // end-file arrived for this attempt (any reason)
    private bool _fileStartSeen;       // start-file of the CURRENT attempt arrived

    // subtitles
    private List<SiteSubtitle> _siteSubs = new();
    private List<WyzieTrack> _providerListing = new();
    private List<WyzieTrack> _wyzieListing = new();
    private List<SubtitleCue> _sidecarCues = new();
    private List<SubTrackUi> _activeSubTracks = new();
    private List<SubtitleCue> _activeSubCues = new();
    private string? _desiredSubLang;
    private bool _userTurnedSubsOff;

    // auto-next
    private SeasonEpisodeUi? _autoNextTarget;

    // ABR warm-start persistence
    private long _lastBandwidthSaveMs;

    // progress loop accumulator
    private int _progressAccMs;

    // ─────────────────────────────────────────────────────────────────────────
    // Construction — MUST be created on the UI thread (contract §4): the
    // SynchronizationContext captured here is where StateChanged and all mpv
    // event handling live, mirroring the Kotlin viewModelScope/main thread.
    // ─────────────────────────────────────────────────────────────────────────
    public PlayerController()
    {
        _uiCtx = SynchronizationContext.Current;
        _mpv = new MpvHost();
        _proxy = new StreamProxy();
        _resolver = new StreamResolver();
        _qualityMode = S.Quality;
        _aspectMode = S.Aspect;
        _stretchYPct = S.StretchYPct;
        _stretchXPct = S.StretchXPct;
        UpdateQualityLabel();

        _mpv.TimePos += OnMpvTimePos;
        _mpv.Paused += OnMpvPaused;
        _mpv.Ended += OnMpvEnded;
        _mpv.InitFailed += OnMpvInitFailed;
        _mpv.CacheState += OnMpvCacheState;
        _mpv.DemuxerTime += OnMpvDemuxerTime;
        _mpv.PausedForCache += OnMpvPausedForCache;
        _mpv.Duration += OnMpvDuration;
        _mpv.ErrorObserved += ex => AppLog.W("Mpv", "engine fault observed: " + ex.Message);
        _mpv.TrackListChanged += OnMpvTrackList;
        _mpv.FrameDrop += OnMpvFrameDrop;
        _mpv.VideoParamsChanged += OnMpvVideoParams;
        _mpv.VideoBitrate += OnMpvVideoBitrate;
        // v1.4.0 open-lifecycle events — the deaf-mpv fix
        _mpv.FileStarted += OnMpvFileStarted;
        _mpv.FileLoaded += OnMpvFileLoaded;
        _mpv.FileEnded += OnMpvFileEnded;
        _mpv.IdleEntered += OnMpvIdle;
        _mpv.PlaybackRestarted += OnMpvPlaybackRestarted;
        _proxy.BandwidthMeasured += OnBandwidthMeasured;

        AppLog.I("Player", "controller created (phase Idle)");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Public commands
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Load meta (Cinemeta), resolve the stream, restore the saved
    /// position, attach subtitles and start playback. Entry point for the
    /// PlayerView.</summary>
    public async Task PlayAsync(PlayRequest req, ProviderId? forcedProvider)
    {
        if (_disposed) return;
        _playGen++;
        _forcedProvider = forcedProvider;
        CancelAutoNext();
        ResetSessionMemories();
        _sessionDecoderCap = null; // fresh playback session
        _currentRequest = req;
        _currentStream = null;
        _currentLocalUrl = "";
        _ladderTop = null;
        _sidecarCues = new();
        _activeSubTracks = new();
        _activeSubCues = new();
        ActiveSubLabel = "";
        SelectedSubIndex = -1;
        _siteSubs = new();
        _providerListing = new();
        _wyzieListing = new();
        ErrorMessage = "";
        Phase = PlayerPhase.LoadingMeta;
        StatusText = "Loading title…";
        RaiseChanged();

        try
        {
            var meta = await Cinemeta.DetailsAsync(req.ImdbId, req.Kind);
            if (meta != null)
            {
                _details = meta;
                if (string.IsNullOrEmpty(req.TmdbId) && !string.IsNullOrEmpty(meta.TmdbId))
                    req.TmdbId = meta.TmdbId;
                if (!string.IsNullOrEmpty(meta.Name)) req.Title = meta.Name;
                if (!string.IsNullOrEmpty(meta.Poster)) req.Poster = meta.Poster;
                if (string.IsNullOrEmpty(req.EpisodeName)) req.EpisodeName = EpisodeNameFor(req);
            }
        }
        catch (Exception ex)
        {
            AppLog.E("Resolver", "meta load failed", ex);
        }

        StartLoops();
        await StartResolveAsync(req,
            reusePlayer: false,
            forceOrder: forcedProvider is { } fp ? new List<ProviderId> { fp } : null,
            startAtOverrideSec: null);
    }

    /// <summary>The UI calls this when its mpv host panel has been created —
    /// LoadAsync waits for it before arming the first stream. v1.2.0: the
    /// spawn + 5 s pipe wait now runs on a worker thread (it used to freeze the
    /// UI for the whole window whenever mpv was broken), and a previously-dead
    /// mpv is Respawned first so Retry actually works (it used to dead-loop
    /// through the 15 s watchdog every time). v1.3.0: Attach is fully async
    /// (async connect retries + async handshake — no Sleep loops).</summary>
    public bool AttachHwnd(IntPtr hwnd)
    {
        if (_disposed) return false;
        _hwnd = hwnd;
        if (_mpv.IsRunning)
        {
            // v1.3.1: a RUNNING process with a DEAD IPC layer (write-stall
            // survivor) is NOT a healthy attach — the old code completed
            // _attachTcs on the zombie host and every later command no-op'd
            // into nothing (the Retry dead-loop root cause). Respawn instead.
            if (_mpv.IsIpcDead)
            {
                AppLog.W("Mpv", "attach on live-but-uncontrollable mpv — respawning first");
                _mpv.Respawn();
            }
            else
            {
                _attachedOnce = true;
                _attachTcs.TrySetResult();
                RaiseChanged();
                return true;
            }
        }
        if (_mpv.NeedsRespawn) _mpv.Respawn();
        _ = Task.Run(async () =>
        {
            var ok = false;
            try { ok = await _mpv.AttachAsync(hwnd).ConfigureAwait(false); }
            catch (Exception ex) { AppLog.E("Mpv", "attach failed", ex); }
            if (ok)
            {
                _attachedOnce = true;
                _attachTcs.TrySetResult();
            }
            else
            {
                // v1.3.1: fail the attach wait IMMEDIATELY. The old code left
                // the TCS unset, so after any init failure every Retry burned
                // the full 15 s EnsureAttachedAsync budget before "attach never
                // happened" — for a failure that was already fully reported.
                _attachTcs.TrySetException(new InvalidOperationException("mpv attach failed"));
            }
            RaiseChanged();
        });
        return true;
    }

    public void PauseToggle()
    {
        if (_disposed || Phase != PlayerPhase.Ready) return;
        if (IsPlaying)
        {
            Fire(() => _mpv.SetPaused(true), "pause");
            IsPlaying = false;
        }
        else
        {
            Fire(() => _mpv.SetPaused(false), "resume");
            IsPlaying = true;
        }
        RaiseChanged();
    }

    public void SeekBy(double deltaSec) => SeekTo(PositionSec + deltaSec);

    public void SeekTo(double sec)
    {
        if (_disposed) return;
        var max = DurationSec > 0.5 ? DurationSec - 0.5 : double.MaxValue;
        var clamped = Math.Clamp(sec, 0, Math.Max(0, max));
        PositionSec = clamped;
        Fire(() => _mpv.SeekTo(clamped, false), "seek");
        RaiseChanged();
    }

    /// <summary>Apply a quality mode. Only the USER's explicit choice persists
    /// (persist=true); watchdog/rebuffer auto-caps are session-only —
    /// persisting them is what made "reinstall = permanent 1080p".</summary>
    public void SetQuality(QualityMode mode, bool persist)
    {
        if (_disposed) return;
        _qualityMode = mode;
        ApplyQualityToProxy();
        UpdateQualityLabel();
        if (persist)
        {
            S.Quality = mode;
            SettingsStore.Current.Save();
        }
        RaiseChanged();
    }

    public void SetAspect(AspectMode mode)
    {
        if (_disposed) return;
        _aspectMode = mode;
        S.Aspect = mode;
        SettingsStore.Current.Save();
        ApplyAspect();
        RaiseChanged();
    }

    public void SetStretch(int sx, int sy)
    {
        if (_disposed) return;
        _stretchXPct = Math.Clamp(sx, StretchMinPct, StretchMaxPct);
        _stretchYPct = Math.Clamp(sy, StretchMinPct, StretchMaxPct);
        S.StretchXPct = _stretchXPct;
        S.StretchYPct = _stretchYPct;
        SettingsStore.Current.Save();
        AppLog.I("Stretch", $"stretch -> x {_stretchXPct}% / y {_stretchYPct}%");
        ApplyAspect();
        RaiseChanged();
    }

    public void SetVolume(int pct)
    {
        if (_disposed) return;
        Volume = Math.Clamp(pct, 0, 100);
        if (!Muted) Fire(() => _mpv.SetVolume(Volume), "volume");
        RaiseChanged();
    }

    public void ToggleMute()
    {
        if (_disposed) return;
        Muted = !Muted;
        Fire(() => _mpv.SetVolume(Muted ? 0 : Volume), "mute");
        RaiseChanged();
    }

    /// <summary>Nudge the per-provider subtitle sync delay (ms; positive =
    /// subtitles appear LATER). Pure display-side shift — never a re-prepare.</summary>
    public void NudgeSync(int deltaMs) => SetSyncOffset(SyncOffsetMs + deltaMs);

    /// <summary>Pick a subtitle from the in-player Subs menu (instant when the
    /// body is already in memory; downloads otherwise). -1/invalid = off.</summary>
    public void SetSubtitleTrack(int index)
    {
        if (_disposed) return;
        _ = SetSubtitleTrackAsync(index);
    }

    public void SubtitlesOff()
    {
        if (_disposed) return;
        SelectedSubIndex = -1;
        _activeSubCues = new();
        ActiveSubLabel = "";
        _sidecarCues = new();
        _userTurnedSubsOff = true; // explicit Off — stays off across source switches
        if (EmbeddedSubActive)
        {
            EmbeddedSubActive = false;
            Fire(() => _mpv.SetPropertyAsync("sid", "no"), "embedded sub off");
        }
        AppLog.I("Subs", "subtitles off (user)");
        RaiseChanged();
    }

    /// <summary>Select an mpv audio track (in-player Audio menu).</summary>
    public void SetAudioTrack(int mpvTrackId)
    {
        if (_disposed) return;
        var label = AudioTracks.FirstOrDefault(t => t.Id == mpvTrackId)?.DisplayLabel() ?? "";
        ActiveAudioLabel = label;
        AppLog.I("Mpv", $"audio track → {mpvTrackId} ({label})");
        Fire(() => _mpv.SetPropertyAsync("aid", mpvTrackId), "audio track");
        RaiseChanged();
    }

    /// <summary>Audio back to mpv's default selection.</summary>
    public void SetAudioAuto()
    {
        if (_disposed) return;
        ActiveAudioLabel = "";
        Fire(() => _mpv.SetPropertyAsync("aid", "auto"), "audio auto");
        RaiseChanged();
    }

    /// <summary>
    /// Select an EMBEDDED (manifest) subtitle track — mpv renders it natively
    /// (sid), the app-side overlay steps aside. Per the mpv manual, track ids
    /// are the same ids used by --sid/--aid.
    /// </summary>
    public void SelectEmbeddedSub(int mpvTrackId)
    {
        if (_disposed) return;
        var label = EmbeddedSubTracks.FirstOrDefault(t => t.Id == mpvTrackId)?.DisplayLabel() ?? "";
        ActiveSubLabel = label.Length > 0 ? label : "From this stream";
        SelectedSubIndex = -1;
        EmbeddedSubActive = true;
        // hide the sidecar overlay (the view keys off ActiveSubCues)
        ActiveSubCues = new();
        AppLog.I("Subs", $"embedded subtitle track {mpvTrackId} ({label}) selected — mpv-side rendering");
        Fire(() => _mpv.SetPropertyAsync("sid", mpvTrackId), "embedded sub");
        RaiseChanged();
    }

    /// <summary>Leave embedded-sub mode: mpv-side subs off (sid=no), overlay cues restored.</summary>
    public void DisableEmbeddedSub()
    {
        if (_disposed) return;
        if (!EmbeddedSubActive) return;
        EmbeddedSubActive = false;
        AppLog.I("Subs", "embedded subtitle off — overlay rendering restored");
        Fire(() => _mpv.SetPropertyAsync("sid", "no"), "embedded sub off");
        if (_sidecarCues.Count > 0)
        {
            ActiveSubCues = _sidecarCues;
        }
        RaiseChanged();
    }

    /// <summary>User retry from a specific provider (Failed-screen buttons).</summary>
    public void RetryFrom(ProviderId provider) => _ = RetryAsync(provider);

    /// <summary>User retry with the same provider/last routing.</summary>
    public void RetrySame() =>
        _ = RetryAsync(_currentStream?.Provider ?? _forcedProvider);

    /// <summary>Last resort: hand playback to the provider's own embed page in a
    /// visible WebView (the UI swaps in WebViewPlayerView from this state).</summary>
    public void OpenInWebView()
    {
        if (_disposed) return;
        var provider = _currentStream?.Provider ?? _forcedProvider ?? RoutingOrder().FirstOrDefault();
        var url = "";
        foreach (var p in ProviderCandidates(provider))
        {
            try
            {
                var u = ProviderApi.EmbedUrl(_currentRequest ?? new PlayRequest(), p);
                if (!string.IsNullOrEmpty(u)) { url = u; provider = p; break; }
            }
            catch (Exception ex)
            {
                AppLog.E("Player", $"embed url failed for {p}", ex);
            }
        }
        WebViewUrl = url;
        // Kill the native playback FIRST — otherwise mpv keeps decoding (audio
        // doubles with the WebView's own player).
        StopPlayback();
        Phase = PlayerPhase.WebViewFallback;
        StatusText = "Opening the source's own player…";
        AppLog.I("Player", $"WebView fallback: {ProviderLabel(provider)} ({url})");
        RaiseChanged();
    }

    public void SwitchEpisode(int season, int episode)
    {
        if (_disposed || _currentRequest is not { } req) return;
        if (req.Kind == MediaKind.Series && req.Season == season && req.Episode == episode) return;

        SaveProgressNow();
        var next = new PlayRequest
        {
            ImdbId = req.ImdbId,
            TmdbId = req.TmdbId,
            Kind = req.Kind,
            Season = season,
            Episode = episode,
            Title = req.Title,
            EpisodeName = "",
            Poster = req.Poster,
        };

        // New episode = fresh routing state: failure memories, playback counts,
        // the mapple quality-probe and the reconnect budget all reset (the
        // previous episode's failures say nothing about this one).
        _playGen++;
        _autoReResolved = false;
        _recoveryStage = 0;
        _cleanSinceMs = 0;
        _rebufferTimes.Clear();
        RebuffersLast60s = 0;
        _bufferingSinceMs = 0;
        _stallStage = 0;
        _switchingSource = false;
        CancelAutoNext();
        _providerListing = new();
        _siteSubs = new();
        _wyzieListing = new();
        ActiveSubLabel = "";
        _failedProviders.Clear();
        _playbackFailCounts.Clear();
        _autoReconnectTimes.Clear();
        _mappleQualityProbed = false;
        _readySinceLastResolve = false;
        _ladderTop = null;
        // New episode = fresh subtitle file (timing is episode-specific); the
        // sticky LANGUAGE stays so the same language auto-attaches.
        _sidecarCues = new();
        _activeSubCues = new();
        _userTurnedSubsOff = false;
        _activeSubTracks = new();
        SelectedSubIndex = -1;
        StatusText = $"Loading S{season} E{episode}…";
        _currentRequest = next;
        RaiseChanged();

        _ = StartResolveAsync(next, reusePlayer: true, forceOrder: null, startAtOverrideSec: null);
    }

    /// <summary>Auto-next: jump to the armed next episode right now.</summary>
    public void NextEpisode()
    {
        if (_disposed) return;
        var target = _autoNextTarget ?? NextFromEpisodes();
        if (target is null) return;
        StatusText = "Loading next episode…";
        RaiseChanged();
        CancelAutoNext();
        SwitchEpisode(target.Season, target.Episode);
    }

    public void CancelNextEpisode() => CancelAutoNext();

    public void SetEpisodes(List<SeasonEpisodeUi> episodes)
    {
        Episodes = episodes ?? new();
        RaiseChanged();
    }

    public async ValueTask DisposeAsync()
    {
        Shutdown();
        await ValueTask.CompletedTask;
    }

    public void Dispose() => Shutdown();

    // ─────────────────────────────────────────────────────────────────────────
    // Resolve pipeline (Kotlin startResolve / init / probeLadder / hunt)
    // ─────────────────────────────────────────────────────────────────────────

    private async Task StartResolveAsync(
        PlayRequest req,
        bool reusePlayer,
        IReadOnlyList<ProviderId>? forceOrder = null,
        double? startAtOverrideSec = null)
    {
        var gen = ++_playGen;
        Phase = PlayerPhase.Resolving;

        // SERIES routing: saved order with Vidcore demoted LAST (its series
        // POSTs hard-404 server-side); movies keep the saved order as-is.
        var order = forceOrder is { Count: > 0 } fo
            ? fo.ToList()
            : _forcedProvider is { } fp ? new List<ProviderId> { fp } : RoutingOrder();
        var lead = order.Count > 0 ? ProviderLabel(order[0]) : "Auto";
        StatusText = $"{lead}: Starting…";
        ProvidersTried = order.Select(ProviderLabel).ToList();
        _lastResolveStatus = "";
        _ladderTop = null;
        UpdateQualityLabel();
        RaiseChanged();

        ResolvedStream? stream = null;
        // v1.4.1 — SELF-TEST hook (CI Windows-runner loop): TITAN_TEST_MEDIA=<url>
        // bypasses the provider resolver and plays the URL directly through the
        // buffer engine, exercising the whole player pipeline (proxy + mpv + IPC
        // + surface + overlay) without any third-party site dependency.
        var testMedia = Environment.GetEnvironmentVariable("TITAN_TEST_MEDIA");
        if (!reusePlayer && !string.IsNullOrWhiteSpace(testMedia) &&
            Uri.TryCreate(testMedia, UriKind.Absolute, out _))
        {
            AppLog.I("Resolver", $"SELF-TEST media override — bypassing providers: {testMedia}");
            stream = new ResolvedStream
            {
                Url = testMedia,
                Headers = new Dictionary<string, string>(),
                Provider = ProviderId.Vidcore,
                LadderTop = 1080,
            };
        }
        else
        {
            try
            {
                stream = await _resolver.ResolveAsync(req, order, S.PreferredSubtitleLang,
                    status =>
                    {
                        if (gen != _playGen) return;
                        _lastResolveStatus = status;
                        StatusText = status;
                        RaiseChanged();
                    });
            }
            catch (Exception ex)
            {
                AppLog.E("Resolver", "resolve failed", ex);
            }
        }
        if (gen != _playGen) return;

        if (stream == null)
        {
            if (reusePlayer)
            {
                // A failed auto-switch must not permanently latch switchingSource;
                // re-arm the watchdog so it can try the next source.
                _switchingSource = false;
                _stallStage = 2;
                if (_bufferingSinceMs == 0) _bufferingSinceMs = NowMs();
            }
            if (!reusePlayer) StopPlayback();
            Phase = PlayerPhase.Failed;
            var err = string.Join("\n", order.Select(p => $"{ProviderLabel(p)}: no playable stream"));
            if (!string.IsNullOrWhiteSpace(_lastResolveStatus)) err = _lastResolveStatus + "\n" + err;
            if (string.IsNullOrWhiteSpace(err)) err = "No provider could resolve this title.";
            ErrorMessage = err;
            RaiseChanged();
            return;
        }

        _currentStream = stream;
        _currentRequest = req;
        _providerListing = stream.ListingTracks?.ToList() ?? new();
        _siteSubs = stream.SiteSubs?.ToList() ?? new();

        // fresh stream re-arms the recovery ladder (but NOT the session decoder
        // cap — a box that crashed at 4K must not crash again, and NOT the
        // failed-provider memory — see the routing notes).
        _recoveryStage = 0;

        // One quick look at the site's own ladder before arming the stream:
        // what the top variant honestly is (drives the quality-menu labels).
        ProbeLadder(stream);

        // SERIES QUALITY HUNT: the chosen source tops below 4K — give Mapple
        // one dedicated probe and switch if its copy is genuinely better.
        // Only on the initial resolve — never mid-playback.
        stream = await SeriesQualityHuntAsync(req, stream, gen);
        if (gen != _playGen) return;
        _currentStream = stream;

        // Site-native listing came back empty (mapple, or a failed /wyzie call):
        // fall back to the generic subtitle index so the menu still offers
        // tracks and auto-attach still has a shot after a source change.
        if (_providerListing.Count == 0)
        {
            Fire(() => WyzieFallbackListingAsync(req), "wyzie fallback");
        }

        // Re-arm the subtitle auto-attach for the NEW stream: the sticky language
        // carries over — subtitles stay ON across source switches. The
        // SITE-SYNCED capture of the new stream wins over a carried-over sidecar.
        if (_siteSubs.Count > 0)
        {
            _sidecarCues = new();
        }
        SyncOffsetMs = PerProviderSyncMs(stream.Provider);
        if (_sidecarCues.Count == 0)
        {
            await WithTimeout(PreAttachSubtitlesAsync(), SubPreAttachBudgetMs);
        }
        RebuildSubTrackList();
        if (gen != _playGen) return;

        // ── arm the stream: proxy → local URL → mpv load at the start position
        EnsureProxyStarted();
        Phase = PlayerPhase.Preparing;
        StatusText = "Starting playback…";
        RaiseChanged();
        var startAt = startAtOverrideSec ?? ResolveStartAtSec(req);
        // v1.4.1 — SELF-TEST: TITAN_TEST_START=<sec> forces a resume position so
        // CI exercises the POSITION-CARRYING loadfile wire format (the exact
        // command that was broken in v1.4.0 — a malformed variant is rejected
        // by mpv and the self-test's 'loadfile ok (start=+Ns)' marker fails).
        var testStart = Environment.GetEnvironmentVariable("TITAN_TEST_START");
        if (startAtOverrideSec == null && !string.IsNullOrWhiteSpace(testStart) &&
            double.TryParse(testStart, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var ts) && ts > 0)
        {
            startAt = ts;
            AppLog.I("Resolver", $"SELF-TEST start override — loading at +{ts:0.###} s");
        }
        if (!await EnsureAttachedAsync().ConfigureAwait(true) || gen != _playGen) return;
        if (Phase == PlayerPhase.Failed) return;   // v1.4.0 review: attach failed — stop arming

        if (reusePlayer && _proxyStarted) _proxy.StopStream();
        string localUrl;
        try { localUrl = _proxy.MapUrl(stream.Url, stream.Headers); }
        catch (Exception ex)
        {
            AppLog.E("Proxy", "map url failed", ex);
            Phase = PlayerPhase.Failed;
            ErrorMessage = "Local buffer engine failed to arm the stream.";
            RaiseChanged();
            return;
        }
        _currentLocalUrl = localUrl;

        // a watchdog switch that landed on the SAME CDN backend the old source
        // was stalling on is worth knowing in the log
        if (reusePlayer)
        {
            var newHost = HostOf(stream.Url);
            if (!string.IsNullOrEmpty(newHost))
                AppLog.I("Watchdog", $"switched to {ProviderLabel(stream.Provider)} (backend host {newHost})");
        }

        _autoReResolved = false;
        _readySinceLastResolve = false;
        _bufferingSinceMs = 0;
        _stallStage = 0;
        _switchingSource = false;
        _isUserPaused = false;
        _lastTimePos = 0;
        _lastTimePosChangeMs = NowMs();
        _lastMpvEventMs = NowMs();
        _stalledNow = false;
        _fileLoadedSeen = false;          // v1.4.0: a new open attempt begins
        _loadSentMs = NowMs();
        _endedForAttempt = false;
        _fileEndedSeen = false;
        _fileStartSeen = false;
        _idleRebuilds = 0;
        _idleBudgetLogged = false;
        _idleBudgetSpentMs = 0;
        _rebuildInFlight = false;
        ApplyQualityToProxy();

        var ok = false;
        try { ok = await _mpv.LoadAsync(localUrl, Math.Max(0, startAt)); }
        catch (Exception ex)
        {
            AppLog.E("Mpv", "load failed", ex);
        }
        if (gen != _playGen) return;

        if (!ok)
        {
            HandlePlaybackError("mpv load rejected the stream", rottenClass: true, codecClass: false);
            return;
        }

        ApplyAspect();
        IsPlaying = true;
        Phase = PlayerPhase.Ready;
        StatusText = ProviderLabel(stream.Provider);
        ErrorMessage = "";
        RaiseChanged();
        Fire(() => PollDurationAsync(), "duration poll");
    }

    /// <summary>Routing order for THIS content type (Kotlin routingOrder).</summary>
    private List<ProviderId> RoutingOrder()
    {
        var saved = S.ProviderOrder is { Count: > 0 } o ? o.ToList()
            : new List<ProviderId> { ProviderId.Vidcore, ProviderId.Vidfast, ProviderId.Mapple };
        if (_currentRequest?.Kind == MediaKind.Series)
            return saved.Where(p => p != ProviderId.Vidcore).Append(ProviderId.Vidcore).ToList();
        return saved;
    }

    private static string ProviderLabel(ProviderId p) => p switch
    {
        ProviderId.Vidfast => "Vidfast",
        ProviderId.Vidcore => "Vidcore",
        ProviderId.Mapple => "Mapple",
        _ => p.ToString(),
    };

    private IEnumerable<ProviderId> ProviderCandidates(ProviderId? preferred)
    {
        if (preferred is { } p) yield return p;
        foreach (var q in RoutingOrder()) if (q != preferred) yield return q;
    }

    /// <summary>Honest ladder top of the resolved stream (resolver-side probe).
    /// Windows GPUs virtually always decode 4K (spec §2.10 port note), so no
    /// codec pre-cap happens here — the step-down recovery ladder still covers
    /// real decoder failures.</summary>
    private void ProbeLadder(ResolvedStream stream)
    {
        var top = stream.LadderTop;
        if (top <= 0) return;
        _ladderTop = top;
        UpdateQualityLabel();
        AppLog.I("Ladder", $"site ladder top: {top}p");
        if (top < Ladder4kThreshold) return; // no 4K variant to worry about
        AppLog.I("Ladder", $"4K {top}p decodable — full quality enabled");
    }

    private async Task<ResolvedStream> SeriesQualityHuntAsync(PlayRequest req, ResolvedStream stream, int gen)
    {
        if (req.Kind != MediaKind.Series) return stream;
        if (stream.Provider == ProviderId.Mapple) return stream;
        if (_mappleQualityProbed) return stream;
        if (_failedProviders.Contains(ProviderId.Mapple)) return stream;
        var currentTop = _ladderTop ?? 0;
        if (currentTop is < 1 or >= Ladder4kThreshold) return stream;

        _mappleQualityProbed = true;
        StatusText = $"Tops at {currentTop}p here — checking Mapple for a better copy…";
        RaiseChanged();
        AppLog.I("MappleQuality",
            $"series tops at {currentTop}p on {ProviderLabel(stream.Provider)} — probing mapple for a better copy");

        ResolvedStream? mapple = null;
        try
        {
            mapple = await _resolver.ResolveMappleOnlyAsync(req, S.PreferredSubtitleLang,
                status =>
                {
                    if (gen != _playGen) return;
                    StatusText = status;
                    RaiseChanged();
                });
        }
        catch (Exception ex)
        {
            AppLog.E("Resolver", "mapple probe failed", ex);
        }
        if (gen != _playGen || mapple == null) return stream;

        var mappleTop = mapple.LadderTop;
        AppLog.I("MappleQuality", $"mapple ladder top: {(mappleTop > 0 ? $"{mappleTop}p" : "unknown")}");
        if (mappleTop > currentTop)
        {
            AppLog.I("MappleQuality", $"mapple {mappleTop}p beats {currentTop}p — switching to Mapple");
            StatusText = $"Found a {mappleTop}p copy on Mapple — switching…";
            RaiseChanged();
            _providerListing = mapple.ListingTracks?.ToList() ?? new();
            _siteSubs = mapple.SiteSubs?.ToList() ?? new();
            _ladderTop = mappleTop;
            UpdateQualityLabel();
            return mapple;
        }
        AppLog.I("MappleQuality", $"staying on {ProviderLabel(stream.Provider)} ({currentTop}p — mapple not better)");
        return stream;
    }

    /// <summary>Session start position (Kotlin init logic): resume from saved
    /// progress unless "finished" (≥90%) or near the end (<2 min left); only
    /// positions > 30 s and < 95 min are used.</summary>
    private double ResolveStartAtSec(PlayRequest req)
    {
        var saved = ProgressStore.Current.Get(req.ImdbId, req.Season, req.Episode);
        if (saved == null || saved.DurationMs <= 0) return 0;
        var finished = saved.PositionMs > saved.DurationMs * 90 / 100;
        var nearEnd = saved.DurationMs - saved.PositionMs < 120_000;
        if (finished || nearEnd) return 0;
        if (saved.PositionMs > 30_000 && saved.PositionMs < 95_000 * 60)
            return saved.PositionMs / 1000.0;
        return 0;
    }

    private async Task RetryAsync(ProviderId? provider)
    {
        if (_disposed || _currentRequest is not { } req) return;
        _playGen++;
        StopPlayback();
        _autoReResolved = false;
        _recoveryStage = 0;
        _cleanSinceMs = 0;
        _idleBudgetLogged = false;
        _failedProviders.Clear();
        _playbackFailCounts.Clear();
        _autoReconnectTimes.Clear();
        _mappleQualityProbed = false;
        _readySinceLastResolve = false;
        _ladderTop = null;
        UpdateQualityLabel();
        ErrorMessage = "";
        // keep the watched position when switching sources manually
        var pos = PositionSec;
        var startAt = pos > 30 ? pos : 0;
        RaiseChanged();
        await StartResolveAsync(req,
            reusePlayer: false,
            forceOrder: provider is null ? null : new List<ProviderId> { provider.Value },
            startAtOverrideSec: startAt);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // mpv events → controller state (the Player.Listener port)
    // ─────────────────────────────────────────────────────────────────────────

    private void OnMpvTimePos(double sec)
    {
        _lastMpvEventMs = NowMs();
        if (sec < 0) return;
        PositionSec = sec;
        if (Math.Abs(sec - _lastTimePos) > 0.05)
        {
            _lastTimePos = sec;
            _lastTimePosChangeMs = NowMs();
        }
        RaiseChanged();
    }

    private void OnMpvPaused(bool paused)
    {
        _lastMpvEventMs = NowMs();
        _isUserPaused = paused;
        IsPlaying = !paused && Phase == PlayerPhase.Ready && _mpv.IsRunning;
        if (paused) SaveProgressNow(); // save on pause
        RaiseChanged();
    }

    private void OnMpvCacheState(double pct)
    {
        _lastMpvEventMs = NowMs();
        _cacheStatePct = pct;
    }

    private void OnMpvDemuxerTime(double demuxerSec)
    {
        _lastMpvEventMs = NowMs();
        BufferAheadSec = Math.Max(0, demuxerSec - PositionSec);
        RaiseChanged();
    }

    /// <summary>mpv paused-for-cache = the ExoPlayer STATE_BUFFERING analogue:
    /// rebuffer counting + stall arming live here.</summary>
    private void OnMpvPausedForCache(bool pausedForCache)
    {
        _lastMpvEventMs = NowMs();
        _pausedForCache = pausedForCache;
        if (pausedForCache) EnterStall();
        else MarkReady();
    }

    private void OnMpvInitFailed()
    {
        _lastMpvEventMs = NowMs();
        // v1.2.0: the REAL reason mpv died (translated exit code + mpv's own
        // output tail — e.g. the literal "Error parsing option ..." line) now
        // surfaces in the log AND on the Failed screen instead of a generic
        // attach message 15 s later. Spawn-time failures are deterministic
        // (bad binary/args/DLL): re-preparing cannot fix them, so the recovery
        // ladder is skipped — straight to Failed with the full reason.
        var detail = "";
        try { detail = _mpv.FailureSummary(); } catch { }
        AppLog.E("Mpv", detail.Length > 0 ? "mpv init failed — " + detail : "mpv init failed");
        StatusText = "Playback engine failed to start";
        ErrorMessage = InitFailureMessage(detail);
        Phase = PlayerPhase.Failed;
        RaiseChanged();
    }

    private static string InitFailureMessage(string detail)
    {
        var d = (detail ?? "").Trim();
        if (d.Length > 0)
        {
            if (d.Length > 700) d = d[..697] + "…";
            return $"The mpv playback engine failed to start — {d}";
        }
        return "The mpv playback engine failed to start. Retry, or open in WebView.";
    }

    /// <summary>Duration observation (id 2) — the reliable path the 2-shot poll
    /// used to miss: with duration 0 the seek bar, resume and auto-next all die.</summary>
    private void OnMpvDuration(double duration)
    {
        _lastMpvEventMs = NowMs();
        if (duration > 0 && Math.Abs(DurationSec - duration) > 0.25)
        {
            DurationSec = duration;
            RaiseChanged();
        }
    }

    private void OnMpvTrackList(IReadOnlyList<MpvTrack> tracks)
    {
        _lastMpvEventMs = NowMs();
        var audio = tracks.FirstOrDefault(t => t.IsAudio && t.Selected);
        ActiveAudioLabel = audio is { } a ? a.DisplayLabel() : "";
        RaiseChanged();
    }

    private void OnMpvFrameDrop(int voDrops, int decoderDrops)
    {
        DroppedFrames = voDrops + decoderDrops;
    }

    private void OnMpvVideoParams(int w, int h)
    {
        VideoWidth = w;
        VideoHeight = h;
    }

    private void OnMpvVideoBitrate(double bps)
    {
        VideoBitrateBps = bps;
    }

    private void OnMpvEnded()
    {
        _lastMpvEventMs = NowMs();
        if (Phase != PlayerPhase.Ready) return;
        if (_endedForAttempt) return;   // v1.4.0 review: eof-reached AND end-file{eof} BOTH fire — one shot per attempt
        _endedForAttempt = true;
        SaveProgressNow();
        var remaining = DurationSec > 0 ? DurationSec - PositionSec : 0;
        if (DurationSec > 0 && remaining > 3)
        {
            // ended well before the end of the file = a dead/EOF'd stream
            HandlePlaybackError($"stream ended {remaining:F0}s early",
                rottenClass: !_readySinceLastResolve, codecClass: false);
            return;
        }
        var next = NextFromEpisodes();
        if (_autoNextTarget == null && next != null) ArmAutoNext(next);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // v1.4.0 — the mpv OPEN lifecycle handlers (the deaf-mpv fix).
    // mpv's event sequence per load attempt: loadfile ACK → start-file →
    // (SILENCE while the demuxer opens — no observed property can change in
    // this window, mpv source gates them on playback_initialized) →
    // file-loaded → property-changes flow → playback-restart. On an open
    // FAILURE: start-file → end-file{reason:"error", file_error:…} → idle,
    // then mpv (--idle=yes) is ALIVE but 100% silent forever. v1.3.1 handled
    // NONE of these, so both “opening slowly” and “open failed, now idle”
    // looked identical to the controller — the wedge guard rebuilt twice,
    // self-aborted the proxy's in-flight serves, then dead-ended forever on
    // a black screen (the reported v1.3.1 session).
    // ─────────────────────────────────────────────────────────────────────────

    private void OnMpvFileStarted()
    {
        // liveness heartbeat during the silent open window
        _lastMpvEventMs = NowMs();
        _fileStartSeen = true;          // v1.4.0 review: binds end-file to THIS attempt
        AppLog.I("Mpv", "mpv open started (start-file) — demuxer opening");
    }

    private void OnMpvFileLoaded()
    {
        _lastMpvEventMs = NowMs();
        _fileLoadedSeen = true;
        _endedForAttempt = false;       // v1.4.0 review: a fresh file arms a fresh EOF shot
        AppLog.I("Mpv", "mpv file loaded — open complete, playback initializing");
        if (Phase is PlayerPhase.Ready or PlayerPhase.Preparing)
        {
            // duration becomes available exactly now — poll immediately
            // (the old +1.2 s poll raced the open and logged "property
            // unavailable" noise for every session).
            if (DurationSec <= 0) Fire(() => PollDurationAsync(), "duration poll (file-loaded)");
            RaiseChanged();
        }
    }

    private void OnMpvPlaybackRestarted()
    {
        _lastMpvEventMs = NowMs();
        // the true "playing now" signal — treat as ready
        if (!_readySinceLastResolve) MarkReady();
        RaiseChanged();
        Fire(() => VerifyRuntimeDecoderAsync(), "runtime decoder check");
    }

    /// <summary>v1.4.1 — RUNTIME decoder verification (the ~5 fps field report).
    /// ProbeLadder is resolver-side metadata ("the site OFFERS 2160p"); whether
    /// THIS machine's mpv actually decodes with a hardware accelerator is only
    /// knowable at runtime via the hwdec-current property. On GPU-less sessions
    /// (RDP, headless/remote machines, Basic Display Driver) a 4K HEVC/AV1
    /// variant decodes in software across ~4 CPU threads → decode-limited ~5 fps
    /// playback plus an app-wide stutter, while the log still claims "4K 2160p
    /// decodable — full quality enabled". One-shot per playback: ~1 s after the
    /// first playback-restart, read hwdec-current; if NO hardware decoder
    /// engaged and the ladder tops at 4K, cap the session to 1080p (proxy policy
    /// + session decoder cap) and reload at position.</summary>
    private async Task VerifyRuntimeDecoderAsync()
    {
        if (_hwdecVerified || _disposed) return;
        _hwdecVerified = true;
        try
        {
            await Task.Delay(1000);
            if (_disposed || Phase != PlayerPhase.Ready) return;
            var cur = await _mpv.GetPropertyAsync("hwdec-current");
            var usingHw = !string.IsNullOrEmpty(cur) &&
                !cur.Equals("no", StringComparison.OrdinalIgnoreCase) &&
                !cur.Equals("none", StringComparison.OrdinalIgnoreCase);
            AppLog.I("Mpv", $"runtime decoder: hwdec-current={cur ?? "(unset)"}" +
                (usingHw ? " — hardware decode active" : " — SOFTWARE decode"));
            if (usingHw) return;
            if ((_ladderTop ?? 0) < Ladder4kThreshold) return; // lower ladder: software decode is generally enough
            _sessionDecoderCap = 1080;
            ApplyQualityToProxy();
            UpdateQualityLabel();
            StatusText = "No hardware 4K decoder on this machine — capped to 1080p for smooth playback";
            RaiseChanged();
            await ReprepareStreamAsync("No hardware 4K decoder here — capped to 1080p, reloading at position");
        }
        catch (Exception ex)
        {
            AppLog.W("Mpv", "hwdec runtime check failed: " + ex.Message);
        }
    }

    private void OnMpvFileEnded(string reason, string fileError)
    {
        _lastMpvEventMs = NowMs();
        _fileEndedSeen = true;           // v1.4.0 review: idle-after-this is expected, not a failure
        AppLog.I("Mpv", $"end-file (reason={reason}{(fileError.Length > 0 ? ", error=" + fileError : "")})");
        if (Phase is not (PlayerPhase.Ready or PlayerPhase.Preparing)) return;

        switch (reason)
        {
            case "stop":
            case "quit":
                // our own replace (loadfile replace / stop command) or mpv
                // exiting — RaiseEnded/shutdown covers quit; never a failure.
                return;
            case "redirect":
                // v1.4.0 review: "redirect" = the entry was REPLACED by the next
                // playlist entry (playlist expansion — e.g. a master playlist
                // expanding to its variant). mpv immediately plays the next
                // entry — NOT an ending of ours. Treating it as EOF would walk
                // the recovery ladder on every playlist-style open.
                return;
            case "error":
            {
                // THE v1.3.1 black-screen root cause: mpv failed the open and
                // went idle silently — the controller never knew and sat on a
                // black screen forever. Route it honestly: pre-playback →
                // recovery ladder (provider rotation); mid-playback → the
                // early-end path.
                // v1.4.0 review epoch guard: an end-file{error} with NO
                // start-file for the current attempt belongs to a PREVIOUS
                // attempt (a source switch aborted the old stream) — ignore it,
                // never blame the new stream for the old one's death.
                if (!_fileStartSeen)
                {
                    AppLog.I("Mpv", "end-file(error) without a start-file for this attempt — stale event from a replaced open, ignored");
                    return;
                }
                var sawPlayback = _fileLoadedSeen && _readySinceLastResolve && PositionSec > 1;
                if (sawPlayback)
                {
                    OnMpvEnded();
                    return;
                }
                var detail = fileError.Length > 0 ? fileError : "mpv could not open the stream";
                var diag = "";
                try { diag = _mpv.DiagTailText(); } catch { }
                AppLog.E("Mpv", $"open failed before playback — {detail}" +
                    (diag.Length > 0 ? $" — mpv log tail: {diag}" : ""));
                HandlePlaybackError(detail, rottenClass: true, codecClass: false);
                return;
            }
            default:
                // "eof" or unknown — the normal ending path (parity with the
                // eof-reached property observation)
                OnMpvEnded();
                return;
        }
    }

    private void OnMpvIdle()
    {
        _lastMpvEventMs = NowMs();
        if (Phase != PlayerPhase.Ready) return;
        // v1.4.0 review: idle ALWAYS follows an end-file (eof or error). Only
        // an idle with NO end-file seen means the end-file was missed — the
        // fallback this handler was built for.
        if (_fileEndedSeen) return;
        if (_fileLoadedSeen) return;   // normal idle after EOF — end-file handled it
        // idle without EVER loading a file for this attempt: the open died
        // silently — treat as open failure
        AppLog.W("Mpv", "mpv entered idle without completing the open — treating as open failure");
        HandlePlaybackError("mpv never finished opening the stream", rottenClass: true, codecClass: false);
    }

    /// <summary>STATE_READY equivalent: any recovery (progress or cache resume)
    /// resets the whole watchdog/recovery bookkeeping.</summary>
    private void MarkReady()
    {
        _hadFirstReady = true;
        _readySinceLastResolve = true;
        _autoReconnectTimes.Clear(); // reset ONLY here / episode-switch / user Retry
        _bufferingSinceMs = 0;
        _stallStage = 0;
        _idleRebuilds = 0;
        _idleBudgetLogged = false;
        if (_cleanSinceMs == 0) _cleanSinceMs = NowMs();
        _playingClean = true;
        _stalledNow = false;
    }

    /// <summary>STATE_BUFFERING-while-playing equivalent: rebuffer bookkeeping.
    /// SESSION-ONLY cap (never persisted): the line's real speed deserves a fresh
    /// test every session.</summary>
    private void EnterStall()
    {
        var now = NowMs();
        if (_bufferingSinceMs == 0) _bufferingSinceMs = now;
        _playingClean = false;
        if (IsPlaying)
        {
            _rebufferTimes.Add(now);
            _rebufferTimes.RemoveAll(t => now - t > RebufferWindowMs);
            RebuffersLast60s = _rebufferTimes.Count;
            if (_rebufferTimes.Count >= RebufferCap &&
                (_qualityMode is QualityMode.Auto or QualityMode.Max))
            {
                _rebufferTimes.Clear();
                var wasMax = _qualityMode == QualityMode.Max;
                // v1.4.1: the cap is only REAL if mpv actually gets the capped
                // manifest. SetQuality alone nulls the proxy's RAM manifest, but
                // the loaded mpv keeps fetching the SAME top variant's media
                // playlist until the next loadfile — the cap was a no-op for the
                // current incarnation (the "4K lock ignores bandwidth" field
                // report). Fire the reprepare NOW so the reload re-serves the
                // capped ladder — the Android 4-rebuffers/60s→CAP_1080 valve,
                // with the reload ExoPlayer does implicitly via track
                // re-selection.
                SetQuality(QualityMode.Cap1080, persist: false);
                StatusText = wasMax
                    ? "Network can't sustain 4K — stepping down to 1080p…"
                    : "Network can't sustain this quality — capped to 1080p for this session";
                RaiseChanged();
                Fire(() => ReprepareStreamAsync(wasMax
                    ? "4K can't sustain on this line — stepping down to 1080p and reloading"
                    : "Rebuffer valve — capped to 1080p, reloading the stream"), "reprepare");
            }
        }
        RaiseChanged();
    }

    /// <summary>Warm-start ABR persistence: proxy-measured bandwidth →
    /// settings.LastBandwidthBps, at most once per 15 s.</summary>
    private void OnBandwidthMeasured(double bps)
    {
        if (bps <= 0) return;
        BandwidthBps = bps;
        var now = NowMs();
        if (now - _lastBandwidthSaveMs > BandwidthSaveIntervalMs)
        {
            _lastBandwidthSaveMs = now;
            try
            {
                S.LastBandwidthBps = bps;
                SettingsStore.Current.Save();
                AppLog.I("Proxy", $"bandwidth {bps / 1e6:F1} Mbps measured — saved for warm-start ABR");
            }
            catch (Exception ex)
            {
                AppLog.E("Proxy", "bandwidth save failed", ex);
            }
        }
        RaiseChanged();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Continuous loops (Kotlin startLoops — 400 ms position loop; the 100 ms
    // subtitle tick is the UI's SubtitleOverlay job, reading state directly)
    // ─────────────────────────────────────────────────────────────────────────

    private void StartLoops()
    {
        if (_loopsTask != null) return;
        _loopsCts = new CancellationTokenSource();
        _loopsTask = MainLoopAsync(_loopsCts.Token);
    }

    private async Task MainLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(PosLoopMs, ct); }
            catch (TaskCanceledException) { break; }
            catch (OperationCanceledException) { break; }
            try { Tick(); }
            catch (Exception ex) { AppLog.E("Watchdog", "position loop tick failed", ex); }
        }
    }

    private void Tick()
    {
        if (_disposed) return;
        var now = NowMs();

        if (Phase == PlayerPhase.Ready)
        {
            if (_rebuildInFlight) return;   // v1.4.0: a rebuild/reprepare owns the pipeline this tick
            var playing = !_isUserPaused && _mpv.IsRunning;
            var progressing = _lastTimePosChangeMs > 0 && now - _lastTimePosChangeMs < 1600;
            var frozen = _lastTimePosChangeMs > 0 && now - _lastTimePosChangeMs >= 1200;

            // Android semantics: no progress while not (user-)paused ⇒ stall.
            // PausedForCache durations + frozen TimePos + low cache state.
            bool stalled;
            if (!playing) stalled = false;
            else if (_pausedForCache) stalled = true;
            else stalled = frozen && _cacheStatePct >= 0 && _cacheStatePct < 20;

            if (stalled && !_stalledNow)
            {
                _stalledNow = true;
                EnterStall();
            }
            else if (!stalled && _stalledNow && progressing)
            {
                MarkReady();
            }
            else if (progressing && !_playingClean)
            {
                MarkReady();
            }

            CheckStallWatchdog(now);
            WedgedLoaderGuard(now, playing);
            CleanResetGuard(now, playing, progressing);
            AutoNextGuard();
        }

        // Progress save, every 5 s (only while actually playing)
        if (Phase == PlayerPhase.Ready && IsPlaying && PositionSec * 1000 >= ProgressMinPosMs)
        {
            _progressAccMs += PosLoopMs;
            if (_progressAccMs >= ProgressSaveMs)
            {
                _progressAccMs = 0;
                SaveProgressNow();
            }
        }
        else
        {
            _progressAccMs = 0;
        }
    }

    /// <summary>Stall watchdog (verbatim thresholds). In 4K-lock mode the
    /// watchdog NEVER silently lowers quality — only AUTO may trade quality
    /// for smoothness.</summary>
    private void CheckStallWatchdog(long now)
    {
        var since = _bufferingSinceMs;
        if (since == 0) return;
        var stalledFor = now - since;
        var locked = _qualityMode == QualityMode.Max;
        var stage0Timeout = locked ? StallLockedMs : _hadFirstReady ? StallFirstReadyMs : StallInitialMs;

        if (_stallStage == 0 && stalledFor > stage0Timeout)
        {
            _bufferingSinceMs = now;
            _stallStage = 1;
            if (!locked && _qualityMode == QualityMode.Auto)
            {
                // SESSION-ONLY cap: a cold-start stall must never write CAP_1080
                // into settings.json — the session cap still rescues THIS
                // playback, and the next session re-tests the line.
                SetQuality(QualityMode.Cap1080, persist: false);
                StatusText = "Slow line detected — capped to 1080p, restarting the stream…";
                RaiseChanged();
                Fire(() => ReprepareStreamAsync("Slow line — capped to 1080p, restarting stream"), "reprepare");
            }
            else
            {
                Fire(() => ReprepareStreamAsync(locked
                        ? "Holding 4K — reconnecting stream…"
                        : "Reconnecting stream…"),
                    "reprepare");
            }
        }
        else if (_stallStage == 1 && stalledFor > StallStage1Ms)
        {
            _bufferingSinceMs = now;
            _stallStage = 2;
            Fire(() => ReprepareStreamAsync("Still buffering — reconnecting…"), "reprepare");
        }
        else if (_stallStage == 2 && stalledFor > StallStage2Ms)
        {
            _bufferingSinceMs = 0;
            _stallStage = 3;
            AutoSwitchProvider(null);
        }
    }

    /// <summary>Wedged-loader guard v1.4.0. Two regimes:
    /// PRE-OPEN (no file-loaded yet): mpv is legitimately silent while the
    /// demuxer opens — backstop at 45 s (stuck open; proxy-liveness keeps
    /// healthy-but-slow opens alive), then ONE rebuild with an mpv log tail,
    /// then a source switch.
    /// POST-OPEN: the old 10 s no-events wedge (armed from file-loaded), plus
    /// proxy client-byte liveness so "mpv is actively downloading" counts as
    /// alive, plus mutual exclusion with rebuilds/reprepares, plus an
    /// escalation after the 2-rebuild budget instead of the v1.3.1 dead end.
    /// </summary>
    private void WedgedLoaderGuard(long now, bool playing)
    {
        if (_switchingSource || _isUserPaused || Phase != PlayerPhase.Ready || _rebuildInFlight) return;

        var proxyAlive = _proxyStarted && _proxy.ClientBytesServedWithinMs(15_000);

        // ── pre-open regime ──────────────────────────────────────────────
        if (!_fileLoadedSeen)
        {
            var openFor = _loadSentMs > 0 ? now - _loadSentMs : 0;
            if (openFor <= OpenWedgeMs) return;
            // 45 s without an open: healthy opens this slow don't exist (the
            // proxy serves locally; the origin side is metered separately).
            // ONE rebuild with full diagnostics, then rotate the source.
            if (_idleRebuilds == 0)
            {
                _idleRebuilds++;
                AppLog.E("Watchdog",
                    $"no file-loaded {openFor / 1000}s after load — full rebuild with diagnostics (1/1)");
                var diag = "";
                try { diag = _mpv.DiagTailText(); } catch { }
                if (diag.Length > 0) AppLog.E("Mpv", "mpv log tail (wedge): " + diag);
                StatusText = "Reconnecting the stream…";
                RaiseChanged();
                Fire(() => FullRebuildAsync(capHeight: null, safeMode: false), "idle rebuild (pre-open)");
            }
            else
            {
                AppLog.E("Watchdog",
                    $"still no file-loaded {openFor / 1000}s after a rebuild — switching source");
                _loadSentMs = now;   // stop this guard while the switch resolves
                if (!AutoSwitchProvider(null))
                {
                    // v1.4.0 review: no source left — surface the Failed screen
                    // instead of re-arming this guard every 45 s forever.
                    Phase = PlayerPhase.Failed;
                    ErrorMessage = "The stream would not open and no other source is available.";
                    RaiseChanged();
                }
            }
            _lastMpvEventMs = now;   // re-arm the observation window
            return;
        }

        // ── post-open regime (file loaded, then silence) ────────────────
        if (playing && _mpv.IsRunning && (proxyAlive ||
            (_lastMpvEventMs > 0 && now - _lastMpvEventMs <= IdleWedgeMs))) return;

        var idleFor = _lastMpvEventMs > 0 ? now - _lastMpvEventMs : 0;
        if (_idleRebuilds < IdleRebuildMax)
        {
            _idleRebuilds++;
            AppLog.I("Watchdog",
                $"player idle {(idleFor / 1000)}s with no events — full rebuild ({_idleRebuilds}/2)");
            var diag = "";
            try { diag = _mpv.DiagTailText(); } catch { }
            if (diag.Length > 0) AppLog.W("Mpv", "mpv log tail (wedge): " + diag);
            StatusText = "Reconnecting the stream…";
            RaiseChanged();
            Fire(() => FullRebuildAsync(capHeight: null, safeMode: false), "idle rebuild");
        }
        else if (!_idleBudgetLogged)
        {
            _idleBudgetLogged = true;
            _idleBudgetSpentMs = now;
            AppLog.I("Watchdog",
                $"player idle {(idleFor / 1000)}s — rebuild budget spent");
        }
        else if (now - _idleBudgetSpentMs > PostOpenEscalateMs)
        {
            // v1.4.0: the v1.3.1 dead end (“budget spent, letting the stall
            // watchdog/source-switch handle it”) relied on a stall watchdog
            // that is DISARMED in a no-event wedge (EnterStall never runs
            // without paused-for-cache events). Escalate for real.
            AppLog.E("Watchdog",
                $"player silent {(idleFor / 1000)}s after rebuilds — switching source");
            _idleBudgetSpentMs = now;
            if (!AutoSwitchProvider(null))
            {
                // v1.4.0 review: no source left — surface the Failed screen
                // instead of spinning this escalation forever.
                Phase = PlayerPhase.Failed;
                ErrorMessage = "Playback went silent and no other source is available.";
                RaiseChanged();
            }
        }
        _lastMpvEventMs = now; // re-arm the observation window
    }

    /// <summary>20 s of clean playback re-arms the recovery ladder from stage 0.</summary>
    private void CleanResetGuard(long now, bool playing, bool progressing)
    {
        if (_cleanSinceMs > 0 && _recoveryStage > 0 && !_switchingSource &&
            now - _cleanSinceMs > CleanResetMs)
        {
            AppLog.I("Recovery", $"playback stable {_recoveryStage}→0");
            _recoveryStage = 0;
        }
        if (!(playing && progressing)) _cleanSinceMs = 0;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Self-healing recovery (Kotlin onPlayerError ladder, exact order)
    // ─────────────────────────────────────────────────────────────────────────

    private void HandlePlaybackError(string reason, bool rottenClass, bool codecClass)
    {
        if (_disposed) return;
        if (Phase is not (PlayerPhase.Preparing or PlayerPhase.Ready)) return;
        AppLog.E("Player", $"playback error: {reason}");
        var playedMs = PositionSec * 1000.0;
        var stream = _currentStream;

        // PROVIDER-ROT DETECTION — runs BEFORE the recovery ladder: a stream
        // that verified but is rejected before ANY successful playback is a
        // rotten grant. One fresh harvest is allowed (tokens do expire
        // legitimately); two pre-playback rejections mark the provider failed
        // for this episode and move to the next source.
        if (rottenClass && !_readySinceLastResolve && stream != null && !_switchingSource)
        {
            var count = (_playbackFailCounts.TryGetValue(stream.Provider, out var c) ? c : 0) + 1;
            _playbackFailCounts[stream.Provider] = count;
            AppLog.I("Recovery",
                $"{ProviderLabel(stream.Provider)} stream rejected by the player before playback (attempt {count} for this episode)");
            if (count >= 2)
            {
                _failedProviders.Add(stream.Provider);
                var remaining = RoutingOrder().Where(p => !_failedProviders.Contains(p)).ToList();
                if (remaining.Count > 0)
                {
                    StatusText = $"{ProviderLabel(stream.Provider)} keeps serving dead links — trying {ProviderLabel(remaining[0])}…";
                    RaiseChanged();
                    AutoSwitchProvider(remaining[0]);
                    return;
                }
                // every provider failed — fall through to the ladder's terminal message
            }
        }

        // Long sessions: the CDN token (the ?s=... in the m3u8 URL) expires
        // after ~1h — re-resolve the stream at the current position. CAPPED
        // and failed-provider-aware so a born-dead stream can't loop forever.
        if (!_autoReResolved && AutoReconnectsWithin5Min() < AutoReconnectCap &&
            stream != null && playedMs > TokenExpiryPlayedMs)
        {
            _autoReResolved = true;
            _autoReconnectTimes.Add(NowMs());
            StatusText = "Stream link expired — reconnecting…";
            RaiseChanged();
            var order = RoutingOrder().Where(p => !_failedProviders.Contains(p)).ToList();
            if (order.Count == 0) order = new List<ProviderId> { stream.Provider };
            if (_currentRequest is not { } expiryReq) return;
            _ = StartResolveAsync(expiryReq, reusePlayer: true, forceOrder: order,
                startAtOverrideSec: PositionSec);
            return;
        }

        // Self-healing ladder. Every step re-arms; 20 s of clean playback
        // resets to stage 0. Codec-class errors skip the soft step — a poisoned
        // decoder never recovers from a reload, so the player is rebuilt with
        // FRESH pipeline immediately.
        if (!codecClass && _recoveryStage == 0)
        {
            _recoveryStage = 1;
            StatusText = "Playback hiccup — reconnecting…";
            RaiseChanged();
            AppLog.I("Recovery", "stage 1: re-preparing at position");
            Fire(() => ReprepareAtPositionAsync(), "reprepare");
        }
        else if (codecClass && _sessionDecoderCap == null && _recoveryStage <= 1)
        {
            // first codec crash at full quality: fresh player, same quality
            _recoveryStage = 2;
            StatusText = "Decoder hiccup — rebuilding player…";
            RaiseChanged();
            AppLog.I("Recovery", "codec error: full rebuild, fresh codecs");
            Fire(() => FullRebuildAsync(capHeight: null, safeMode: false), "rebuild");
        }
        else if (_recoveryStage <= 2)
        {
            // 4K step-down: the decoder can't hold the top rendition
            _recoveryStage = 3;
            _sessionDecoderCap = 1080;
            StatusText = codecClass
                ? "4K decoder crashed on this TV — continuing at 1080p"
                : "Rebuilding player (quality stepped down)…";
            RaiseChanged();
            AppLog.I("Recovery", "step-down rebuild, cap 1080p");
            Fire(() => FullRebuildAsync(capHeight: 1080, safeMode: false), "rebuild1080");
        }
        else if (_recoveryStage <= 3)
        {
            // fail-safe pipeline: capped 720, fresh local stream
            _recoveryStage = 4;
            _sessionDecoderCap = 720;
            StatusText = "Rebuilding player (fail-safe mode)…";
            RaiseChanged();
            AppLog.I("Recovery", "safe-mode rebuild, cap 720p");
            Fire(() => FullRebuildAsync(capHeight: 720, safeMode: true), "safemode");
        }
        else
        {
            _recoveryStage = 5;
            if (stream != null) _failedProviders.Add(stream.Provider);
            var remaining = RoutingOrder().Where(p => !_failedProviders.Contains(p)).ToList();
            if (remaining.Count > 0 && !_switchingSource)
            {
                StatusText = $"This source keeps failing — trying {ProviderLabel(remaining[0])}…";
                RaiseChanged();
                AutoSwitchProvider(remaining[0]);
            }
            else
            {
                // Ladder terminal: every source failed — surface the Failed screen
                // with the retry buttons instead of a silent black video.
                StatusText = FriendlyError(reason);
                ErrorMessage = StatusText;
                Phase = PlayerPhase.Failed;
                AppLog.E("Recovery", $"ladder exhausted — Failed screen ({reason})");
                RaiseChanged();
            }
        }
    }

    private static string FriendlyError(string reason) =>
        $"Playback error: {reason} — try another source";

    /// <summary>Recovery stage 1: soft reset — reload the SAME local proxy URL
    /// at the current position (the real reconnect: tears the loading pipeline
    /// down, unlike a no-op prepare on an already-preparing player).</summary>
    private async Task ReprepareAtPositionAsync()
    {
        if (string.IsNullOrEmpty(_currentLocalUrl)) return;
        try
        {
            var pos = Math.Max(0, PositionSec);
            // v1.4.0 review: a reprepare IS a new open attempt — re-arm the
            // open bookkeeping or the pre-open 45 s backstop keeps counting
            // from the ORIGINAL load and tears this open down mid-flight.
            _fileLoadedSeen = false;
            _fileStartSeen = false;
            _fileEndedSeen = false;
            _endedForAttempt = false;
            _loadSentMs = NowMs();
            var ok = await _mpv.LoadAsync(_currentLocalUrl, pos);
            if (!ok)
            {
                // v1.4.1: a rejected loadfile used to be a SILENT no-op — mpv
                // stayed on the old stalled file while the watchdog counted the
                // stage as "reconnected" and marched to a provider switch + full
                // teardown (the v1.4.0 field log: every reconnect failed with
                // 'invalid parameter'). Escalate straight to a full rebuild:
                // fresh proxy token, mpv respawn if the IPC layer died, load at
                // position. Only when THAT also fails does the ladder continue.
                AppLog.E("Recovery", $"re-prepare loadfile REJECTED at +{pos:0.##} s — escalating to a full rebuild");
                await FullRebuildAsync(capHeight: null, safeMode: false).ConfigureAwait(true);
                return;
            }
            await _mpv.SetPaused(false);
        }
        catch (Exception ex)
        {
            AppLog.E("Recovery", "re-prepare failed", ex);
        }
    }

    /// <summary>Watchdog reconnect with a user-visible message.
    /// v1.4.0: wrapped in _rebuildInFlight — the reprepare and the idle wedge
    /// guard used to interleave within one 400 ms tick and cancel each other's
    /// in-flight work.</summary>
    private async Task ReprepareStreamAsync(string msg)
    {
        AppLog.I("Watchdog", msg);
        StatusText = msg;
        RaiseChanged();
        _rebuildInFlight = true;
        try { await ReprepareAtPositionAsync(); }
        finally { _rebuildInFlight = false; }
    }

    /// <summary>Recovery: FULL rebuild — stop the proxy stream, re-MapUrl a
    /// fresh local stream (fresh pipeline), reload at the same position.
    /// capHeight/safeMode drive the session cap and the 720 fail-safe.
    /// v1.3.0: the mpv respawn + spawn + pipe-connect + handshake now run on a
    /// WORKER thread. This method is invoked from the recovery ladder with the
    /// caller's context = the UI thread; v1.2.0 ran Respawn() (Kill +
    /// WaitForExit) and Attach() (Process.Start + a 5 s Sleep connect loop + a
    /// 3 s blocking handshake) INLINE on the Dispatcher — ~9.5 s of hard UI
    /// freeze per attempt, re-entered by every ladder stage: the whole-app
    /// freeze at "loading playback".</summary>
    private async Task FullRebuildAsync(int? capHeight, bool safeMode)
    {
        var stream = _currentStream;
        if (stream == null) return;
        var pos = Math.Max(0, PositionSec);
        if (capHeight is { } h)
            _sessionDecoderCap = _sessionDecoderCap is { } c ? Math.Min(c, h) : h;
        _rebuildInFlight = true;              // v1.4.0: own the pipeline for the whole rebuild
        try
        {
            if (_proxyStarted) _proxy.StopStream();
            // v1.3.1: respawn when the PROCESS died OR when the IPC layer died
            // while the process lives (write-stall survivor) — the old IsRunning
            // guard skipped the rebuild against a zombie host and LoadAsync
            // silently no-op'd (the wedge guard then spun for 10 s doing nothing).
            if ((!_mpv.IsRunning || _mpv.IsIpcDead) && _hwnd != IntPtr.Zero)
            {
                // mpv died mid-playback (crash, driver reset): a bare Attach is
                // refused while the dead process is still held — reset the host
                // and spawn a fresh mpv instead.
                _mpv.Respawn();
                var attached = await Task.Run(() => _mpv.AttachAsync(_hwnd)).ConfigureAwait(true);
                if (!attached)
                {
                    // The rebuild's spawn failed (mpv exited / pipe never came up).
                    // Surface it on the Failed screen WITH the diagnostic summary
                    // (exit code + mpv's own output tail) — do NOT fall through to
                    // LoadAsync on a dead host, which would just re-enter the ladder.
                    var why = "";
                    try { why = _mpv.FailureSummary(); } catch { }
                    if (why.Length > 600) why = why[..597] + "…";
                    AppLog.E("Recovery", "rebuild attach failed" + (why.Length > 0 ? " — " + why : ""));
                    Phase = PlayerPhase.Failed;
                    ErrorMessage = "Player rebuild failed — " + why;
                    RaiseChanged();
                    return;
                }
            }
            var local = _proxy.MapUrl(stream.Url, stream.Headers);
            _currentLocalUrl = local;
            ApplyQualityToProxy();
            UpdateQualityLabel();
            _lastTimePos = 0;
            _lastTimePosChangeMs = NowMs();
            _lastMpvEventMs = NowMs();
            _fileLoadedSeen = false;           // v1.4.0: the rebuild's loadfile is a NEW open attempt
            _fileStartSeen = false;
            _fileEndedSeen = false;
            _endedForAttempt = false;
            _loadSentMs = NowMs();
            var rebuiltLoaded = await _mpv.LoadAsync(local, pos);
            if (!rebuiltLoaded)
                AppLog.W("Recovery", "rebuild loadfile not accepted — IPC " +
                    (_mpv.IsIpcDead ? "dead (wedge guard will re-trigger with a respawn)" : "alive but silent"));
            await _mpv.SetPaused(false);
        }
        catch (Exception ex)
        {
            AppLog.E("Recovery", "full rebuild failed", ex);
        }
        finally
        {
            _rebuildInFlight = false;
        }
    }

    private int AutoReconnectsWithin5Min()
    {
        var now = NowMs();
        _autoReconnectTimes.RemoveAll(t => now - t > AutoReconnectWindowMs);
        return _autoReconnectTimes.Count;
    }

    /// <summary>Provider failover with no-loop memory (Kotlin autoSwitchProvider).
    /// v1.4.0 review: returns whether a switch actually STARTED — callers
    /// must not assume (the old silent "holding" early-return left escalation
    /// callers spinning forever on a black screen when no provider was left).</summary>
    private bool AutoSwitchProvider(ProviderId? next)
    {
        if (_switchingSource) return false;
        var stream = _currentStream;
        if (stream == null) return false;
        var order = RoutingOrder().Where(p => !_failedProviders.Contains(p)).ToList();
        if (order.Count < 2)
        {
            AppLog.I("Watchdog", $"no other provider left to try ({_failedProviders.Count} failed) — holding");
            return false;
        }
        ProviderId target;
        if (next is { } n && order.Contains(n))
        {
            target = n;
        }
        else
        {
            var idx = order.IndexOf(stream.Provider);
            target = idx < 0 ? order[0] : order[(idx + 1) % order.Count];
        }
        _switchingSource = true;
        AppLog.I("Watchdog", $"provider switch: {ProviderLabel(stream.Provider)} → {ProviderLabel(target)}");
        StatusText = $"This source is stalling — switching to {ProviderLabel(target)}…";
        RaiseChanged();
        var pos = Math.Max(0, PositionSec);
        // Resolve the REST of the provider list in one pass (the resolver
        // applies the shared-CDN-backend host exclusion internally).
        var curIdx = order.IndexOf(stream.Provider);
        var restOrder = curIdx >= 0
            ? order.Skip(curIdx + 1).Concat(order.Take(curIdx)).ToList()
            : order;
        if (restOrder.Count == 0) restOrder = new List<ProviderId> { target };
        if (_currentRequest is not { } switchReq) return false;
        _ = StartResolveAsync(switchReq, reusePlayer: true, forceOrder: restOrder,
            startAtOverrideSec: pos);
        return true;
    }

    private void StopPlayback()
    {
        try { _mpv.Stop(); } catch (Exception ex) { AppLog.E("Mpv", "stop failed", ex); }
        try { if (_proxyStarted) _proxy.StopStream(); } catch (Exception ex) { AppLog.E("Proxy", "stop stream failed", ex); }
        IsPlaying = false;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Quality / aspect / proxy policy (PlayerEngine.applyQualityMode port)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>4K lock (MAX) = proxy serves the master with ONLY the top
    /// variant — the very next segment comes from the top rendition, no
    /// reload. AUTO = pass-through ceiling; CAP_* = drop variants above the
    /// cap (never all). sessionDecoderCap (the recovery ladder's step-down)
    /// maps onto the effective ceiling.</summary>
    private void ApplyQualityToProxy()
    {
        var mode = _qualityMode;
        var ceiling = mode switch
        {
            QualityMode.Auto or QualityMode.Max => 2160,
            QualityMode.Cap1080 => 1088,
            QualityMode.Cap720 => 736,
            _ => 2160,
        };
        var effective = _sessionDecoderCap is { } cap ? Math.Min(cap, ceiling) : ceiling;
        var policy = effective <= 736 ? QualityMode.Cap720
            : effective <= 1088 ? QualityMode.Cap1080
            : mode;
        try { _proxy.SetPolicy(policy); }
        catch (Exception ex) { AppLog.E("Proxy", "set policy failed", ex); }
        AppLog.I("Player", mode == QualityMode.Max
            ? $"4K LOCK engaged -> top rendition pinned (ceiling {ceiling}p -> effective {effective}p)"
            : $"quality mode -> {mode} (ceiling {ceiling}p -> effective {effective}p)");
    }

    /// <summary>Honest quality label (§2.10): "4K" stops appearing on 720p-only
    /// series; MAX states the lock; ladder top drives the ceiling shown.</summary>
    private void UpdateQualityLabel()
    {
        var top = _ladderTop;
        var mode = _qualityMode;
        string label;
        if (mode == QualityMode.Max)
        {
            label = top is null or <= 0 || top >= Ladder4kThreshold
                ? "4K lock — always top rendition"
                : $"4K lock — this source tops at {top}p";
        }
        else if (top is null or <= 0)
        {
            label = mode switch
            {
                QualityMode.Cap1080 => "Capped 1080p",
                QualityMode.Cap720 => "Capped 720p",
                _ => "Adaptive (auto)",
            };
        }
        else if (top >= Ladder4kThreshold)
        {
            label = $"4K {top}p";
        }
        else if (top >= 1000)
        {
            label = "Max 1080p";
        }
        else
        {
            label = $"Max {top}p";
        }
        QualityLabel = label;
    }

    private void EnsureProxyStarted()
    {
        if (_proxyStarted)
        {
            try { _proxy.SetProfile(S.Buffer); } catch { }
            return;
        }
        try
        {
            _proxy.Start();
            _proxy.SetProfile(S.Buffer);
            _proxyStarted = true;
            // v1.4.1: the warm-start number is now CONSUMED — it seeds the
            // read-ahead target math before the first real measurement (it used
            // to be a log line only: the first minutes read ahead at the 4 MB
            // bootstrap while the line could clearly do more).
            if (S.LastBandwidthBps > WarmStartMinBps)
            {
                var initial = (long)(S.LastBandwidthBps * 0.8);
                _proxy.SeedBandwidthEstimate(initial);
                AppLog.I("Proxy",
                    $"warm-start ABR: initial estimate {initial} bps (last session {S.LastBandwidthBps:F0} bps)");
            }
            ApplyQualityToProxy();
        }
        catch (Exception ex)
        {
            AppLog.E("Proxy", "proxy start failed", ex);
        }
    }

    private void ApplyAspect()
    {
        Fire(() => _mpv.SetAspect(_aspectMode, _stretchXPct, _stretchYPct), "aspect");
    }

    private async Task PollDurationAsync()
    {
        // v1.4.0: the immediate poll is triggered by file-loaded (duration is
        // available exactly then); these late shots are only a fallback for
        // a missed file-loaded event. First at +6 s (post-open), then +4 s.
        for (var i = 0; i < 2; i++)
        {
            await Task.Delay(i == 0 ? 6000 : 4000);
            if (_disposed || Phase != PlayerPhase.Ready) return;
            if (DurationSec > 0) return;
            try
            {
                var node = await _mpv.GetPropertyAsync("duration");
                var d = double.TryParse(node, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) ? (double?)dv : null;
                if (d is > 0)
                {
                    DurationSec = d.Value;
                    RaiseChanged();
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLog.W("Mpv", $"duration poll failed: {ex.Message}");
            }
        }
    }

    /// <summary>v1.4.0 review: now returns success — the caller must not
    /// continue arming (and overwrite Phase=Failed back to Ready) when the
    /// attach never happened.</summary>
    private async Task<bool> EnsureAttachedAsync()
    {
        if (_attachedOnce) return true;
        var ok = false;
        try
        {
            // Bounded wait: if the panel never attaches (construction failure),
            // surface the Failed screen instead of "Starting playback…" forever.
            // v1.3.1: a FAULTED attach TCS (mpv init failed) resolves this wait
            // immediately instead of burning the full 15 s — check the outcome,
            // not just which task won.
            var attached = await Task.WhenAny(_attachTcs.Task, Task.Delay(15_000)).ConfigureAwait(true);
            if (attached == _attachTcs.Task)
            {
                if (_attachTcs.Task.IsCompletedSuccessfully)
                {
                    _attachedOnce = true;
                    return true;
                }
                _ = _attachTcs.Task.Exception;   // observe — no unobserved-task noise
            }
            else if (Phase == PlayerPhase.Preparing && !_disposed)
            {
                var why = "";
                try { if (!_mpv.IsRunning) why = _mpv.FailureSummary(); } catch { }
                if (why.Length > 600) why = why[..597] + "…";
                AppLog.E("Mpv", "attach never happened within 15 s — failing playback"
                    + (why.Length > 0 ? " — " + why : ""));
                Phase = PlayerPhase.Failed;
                ErrorMessage = "The video surface failed to attach"
                    + (why.Length > 0 ? $" — {why}" : "")
                    + ". Retry or open in WebView.";
                RaiseChanged();
            }
        }
        catch (Exception ex)
        {
            AppLog.E("Mpv", "attach await failed", ex);
        }
        return ok;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Subtitle pipeline (§3.2 pre-attach priority, verbatim layering)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>Three layers, first wins, bounded so a slow subtitle host
    /// never delays the video:
    ///  1. SITE-SYNCED capture (the exact bytes the site paired with the
    ///     stream copy it serves — sync 0 by construction),
    ///  2. the site's own listing (picked with the site's own selection
    ///     algorithm, downloaded IMMEDIATELY — fresh-token doctrine; up to 3
    ///     candidates in order — dead-track fallback; sync 0),
    ///  3. FRESH listing fallback (re-fetch the listing NOW, brand-new tokens,
    ///     download the site's pick; sync 0).
    /// Wyzie-generic tracks (layer 2's empty-pool case) arm with the persisted
    /// per-provider offset.</summary>
    private async Task PreAttachSubtitlesAsync()
    {
        if (!S.SubtitlesEnabled) return;
        if (_userTurnedSubsOff) return;
        if (_sidecarCues.Count > 0) return;

        // Layer 1 — site-synced body
        if (_siteSubs.Count > 0)
        {
            var coupled = _siteSubs.Where(s => s.Coupled).ToList();
            var chosen = coupled.Count > 0 ? coupled : _siteSubs;
            if (ArmSiteSubtitle(chosen[0])) return;
        }

        // Layer 2 — the site's own listing (or the wyzie fallback pool)
        var siteNative = _providerListing.Count > 0;
        var pool = siteNative ? _providerListing.ToList() : _wyzieListing.ToList();
        if (pool.Count == 0)
        {
            // nothing captured at all — the fresh-listing path mints its own
            // listing (and fresh tokens) right now
            await FreshListingFallbackAsync();
            return;
        }

        var pref = (_desiredSubLang ?? S.PreferredSubtitleLang).ToLowerInvariant();
        var ordered = SiteOrderedLocal(pool, pref);
        if (ordered.Count == 0)
        {
            // the captured listing has no track for our language — a FRESH
            // listing is the only remaining shot
            await FreshListingFallbackAsync();
            return;
        }
        foreach (var pick in ordered.Take(3))
        {
            if (await AttachSubtitleCuesAsync(pick, siteNative)) return;
            AppLog.I("Subs", $"track \"{pick.Label}\" unavailable — trying the next one");
        }

        // FRESH-LISTING FALLBACK: every layer above failed — and the tokens
        // the captured listing carried can be stale by now (they ROTATE
        // server-side).
        await FreshListingFallbackAsync();
    }

    /// <summary>Arm a subtitle the SITE ITSELF downloaded (coupled with the
    /// exact stream copy). Sync forced 0 — never inherit offsets calibrated
    /// for a different subtitle file.</summary>
    private bool ArmSiteSubtitle(SiteSubtitle sub)
    {
        var cues = TryParseCues(sub.Body);
        if (cues.Count == 0)
        {
            AppLog.I("Subs", "site-synced body parsed 0 cues — skipping");
            return false;
        }
        _desiredSubLang = S.PreferredSubtitleLang;
        _userTurnedSubsOff = false;
        ActiveSubLabel = sub.Coupled ? "Site-synced" : "Site fallback";
        SyncOffsetMs = 0;
        ArmSidecarCues(cues, sub);
        AppLog.I("Subs",
            $"SITE-SYNCED subtitle armed (captured body, {cues.Count} cues, sync=0) <- {Truncate(sub.Url, 90)}");
        return true;
    }

    /// <summary>Download, parse and arm a listing track. siteNative marks
    /// tracks from the SITE'S OWN listing — paired with the exact stream copy,
    /// sync 0; generic Wyzie-index tracks keep the per-provider offset.</summary>
    private async Task<bool> AttachSubtitleCuesAsync(WyzieTrack sub, bool siteNative)
    {
        var origin = _currentStream?.Provider ?? ProviderId.Vidfast;
        var dl = await DownloadWithBudgetAsync(origin, sub, SubDownloadBudgetMs);
        if (dl is null)
        {
            AppLog.I("Subs", $"download failed/timed out ({sub.Label}) — menu selection stays available");
            return false;
        }
        var cues = TryParseCues(dl.Value.body);
        if (cues.Count == 0)
        {
            AppLog.I("Subs", $"parsed 0 cues from \"{sub.Label}\" — not arming");
            return false;
        }
        _desiredSubLang = string.IsNullOrEmpty(sub.Lang) ? sub.Label : sub.Lang;
        _userTurnedSubsOff = false;
        ActiveSubLabel = sub.Label;
        if (siteNative)
        {
            SyncOffsetMs = 0;
            AppLog.I("Subs",
                $"SITE-PAIRED subtitle \"{sub.Label}\" armed (site's own track pick): {cues.Count} cues, sync=0ms");
        }
        else
        {
            SyncOffsetMs = _currentStream is { } st ? PerProviderSyncMs(st.Provider) : 0;
            AppLog.I("Subs",
                $"overlay subtitle \"{sub.Label}\" armed: {cues.Count} cues, sync={SyncOffsetMs}ms for {(CurrentProviderName.Length > 0 ? CurrentProviderName : "?")}");
        }
        ArmSidecarCues(cues, sub);
        return true;
    }

    /// <summary>FRESH-LISTING fallback (token-rotation fix): re-fetch the
    /// listing NOW (brand-new tokens) and immediately download the site's own
    /// pick. Arms with sync 0 (a fresh listing is the site's own track list
    /// for THIS episode). Bounded to 9 s.</summary>
    private async Task FreshListingFallbackAsync()
    {
        if (_sidecarCues.Count > 0) return;
        if (_userTurnedSubsOff) return;
        var req = _currentRequest;
        if (req is null || string.IsNullOrEmpty(req.ImdbId)) return;
        var pref = (_desiredSubLang ?? S.PreferredSubtitleLang).ToLowerInvariant();
        var fresh = await WithTimeoutTupleAsync(FreshListingBestAsync(req, pref), SubFreshListingBudgetMs);
        if (fresh is null)
        {
            AppLog.I("Subs", "fresh-listing subtitle unavailable too — menu selection stays available");
            return;
        }
        var (sub, cues) = fresh.Value;
        _desiredSubLang = string.IsNullOrEmpty(sub.Lang) ? sub.Label : sub.Lang;
        _userTurnedSubsOff = false;
        ActiveSubLabel = sub.Label;
        SyncOffsetMs = 0;
        ArmSidecarCues(cues, sub);
        AppLog.I("Subs", $"FRESH-LISTING subtitle \"{sub.Label}\" armed: {cues.Count} cues, sync=0ms");
    }

    private async Task<(WyzieTrack Track, List<SubtitleCue> Cues)?> FreshListingBestAsync(
        PlayRequest req, string pref)
    {
        List<WyzieTrack>? listing = null;
        var originUsed = ProviderId.Vidfast;
        foreach (var origin in new[] { ProviderId.Vidfast, ProviderId.Vidcore })
        {
            try
            {
                var l = await WyzieApi.ListingAsync(origin, req.ImdbId, req.Season, req.Episode);
                if (l is { Count: > 0 })
                {
                    listing = l;
                    originUsed = origin;
                    break;
                }
            }
            catch (Exception ex)
            {
                AppLog.W("Wyzie", $"{ProviderLabel(origin)} listing failed: {ex.Message}");
            }
        }
        if (listing is not { Count: > 0 }) return null;
        var pick = WyzieApi.PickSiteTrack(listing, pref);
        if (pick == null) return null;
        // IMMEDIATE download on the fresh token (never a stale one)
        var dl = await DownloadWithBudgetAsync(originUsed, pick, SubDownloadBudgetMs);
        if (dl is null) return null;
        var body = dl.Value.body;
        if (!WyzieApi.LooksLikeSubtitle(body)) return null;
        var cues = TryParseCues(body);
        if (cues.Count == 0) return null;
        AppLog.I("Wyzie", $"fresh-listing subtitle \"{pick.Label}\" downloaded ({body.Length} chars)");
        return (pick, cues);
    }

    /// <summary>Post-resolve fallback when the page's own /wyzie listing came
    /// back empty (mapple etc.): pull the generic index, then let pre-attach
    /// try the preferred language from it.</summary>
    private async Task WyzieFallbackListingAsync(PlayRequest req)
    {
        try
        {
            List<WyzieTrack>? merged = null;
            foreach (var origin in new[] { ProviderId.Vidfast, ProviderId.Vidcore })
            {
                var l = await WyzieApi.ListingAsync(origin, req.ImdbId, req.Season, req.Episode);
                if (l is { Count: > 0 })
                {
                    merged = l;
                    break;
                }
            }
            if (merged is not { Count: > 0 }) return;
            _wyzieListing = merged;
            RebuildSubTrackList();
            AppLog.I("Subs", $"site listing empty — subtitle-API fallback: {merged.Count} track(s)");
            if (_sidecarCues.Count == 0 && !_userTurnedSubsOff)
            {
                await WithTimeout(PreAttachSubtitlesAsync(), SubPreAttachBudgetMs);
                RebuildSubTrackList();
                SyncSelectedSubIndex();
                RaiseChanged();
            }
        }
        catch (Exception ex)
        {
            AppLog.E("Subs", "wyzie fallback failed", ex);
        }
    }

    private void ArmSidecarCues(List<SubtitleCue> cues, object? source)
    {
        _sidecarCues = cues;
        ActiveSubCues = cues;
        RebuildSubTrackList();
        SyncSelectedSubIndex(source as SiteSubtitle, source as WyzieTrack);
    }

    /// <summary>Build the Subs-menu track list: site-synced captures first,
    /// then the site's own listing, then the Wyzie fallback.</summary>
    private void RebuildSubTrackList()
    {
        var list = new List<SubTrackUi>();
        foreach (var s in _siteSubs.OrderBy(s => s.Coupled ? 0 : 1))
        {
            var cues = TryParseCues(s.Body);
            var label = !string.IsNullOrEmpty(s.Label) ? s.Label
                : !string.IsNullOrEmpty(s.Lang) ? s.Lang
                : s.Coupled ? "Site-synced" : "Site subtitle";
            list.Add(new SubTrackUi(label,
                s.Coupled ? "Site-synced" : "Site fallback",
                s, null, s.Body, cues));
        }
        foreach (var t in _providerListing)
        {
            var label = TrackLabel(t);
            list.Add(new SubTrackUi(label, "Site fallback", null, t, "", new()));
        }
        foreach (var t in _wyzieListing)
        {
            if (_providerListing.Any(x => x.Url == t.Url)) continue;
            var label = TrackLabel(t);
            list.Add(new SubTrackUi(label, "Wyzie", null, t, "", new()));
        }
        _activeSubTracks = list;
    }

    private static string TrackLabel(WyzieTrack t)
    {
        if (!string.IsNullOrEmpty(t.Label)) return t.Label;
        if (!string.IsNullOrEmpty(t.Lang)) return t.Lang.ToUpperInvariant();
        return "Track";
    }

    /// <summary>The SITE'S OWN selection algorithm (UTF-8 first, non-HI
    /// first, preferred language then English) — shared by every layer so the
    /// app arms the exact track the site's player would.</summary>
    private static List<WyzieTrack> SiteOrderedLocal(List<WyzieTrack> pool, string pref)
    {
        var sorted = pool.ToList();
        sorted.Sort((a, b) => WyzieApi.CompareTracks(a, b, pref));
        string Lang(WyzieTrack t) => (t.Lang ?? "").ToLowerInvariant();
        var langMatches = sorted.Where(s =>
            string.Equals(Lang(s), pref, StringComparison.OrdinalIgnoreCase) ||
            Lang(s).StartsWith(pref, StringComparison.OrdinalIgnoreCase) ||
            (s.Label ?? "").StartsWith(pref, StringComparison.OrdinalIgnoreCase)).ToList();
        var englishFallback = sorted.Where(s =>
            string.Equals(Lang(s), "en", StringComparison.OrdinalIgnoreCase) ||
            (s.Label ?? "").Contains("english", StringComparison.OrdinalIgnoreCase)).ToList();
        return langMatches.Concat(englishFallback).DistinctBy(s => s.Url).ToList();
    }

    private async Task SetSubtitleTrackAsync(int index)
    {
        if (index < 0)
        {
            SubtitlesOff();
            return;
        }
        var list = _activeSubTracks;
        if (index >= list.Count) return;
        var t = list[index];

        var cues = t.Cues;
        if (cues.Count == 0 && t.Site is { } site && !string.IsNullOrEmpty(site.Body))
        {
            cues = TryParseCues(site.Body);
            _activeSubTracks[index] = t with { Cues = cues };
            t = _activeSubTracks[index];
        }
        if (cues.Count == 0 && t.Track is { } track)
        {
            var siteNative = t.Provenance != "Wyzie";
            if (await AttachSubtitleCuesAsync(track, siteNative))
            {
                SelectedSubIndex = index;
                RaiseChanged();
                return;
            }
            StatusText = $"Couldn't download subtitle ({track.Label})";
            RaiseChanged();
            return;
        }
        if (cues is { Count: > 0 })
        {
            _sidecarCues = cues;
            ActiveSubCues = cues;
            _desiredSubLang = t.Track is { } tk
                ? (string.IsNullOrEmpty(tk.Lang) ? tk.Label : tk.Lang)
                : _desiredSubLang;
            _userTurnedSubsOff = false;
            ActiveSubLabel = t.Label;
            SelectedSubIndex = index;
            SyncOffsetMs = t.Provenance == "Wyzie" && _currentStream is { } st
                ? PerProviderSyncMs(st.Provider) : 0;
            AppLog.I("Subs", $"menu subtitle \"{t.Label}\" armed: {cues.Count} cues, sync={SyncOffsetMs}ms");
        }
        else
        {
            StatusText = "Couldn't parse the site-synced subtitle";
        }
        RaiseChanged();
    }

    private void SyncSelectedSubIndex(SiteSubtitle? site = null, WyzieTrack? track = null)
    {
        SelectedSubIndex = FindTrackIndex(site, track);
        RaiseChanged();
    }

    private int FindTrackIndex(SiteSubtitle? site, WyzieTrack? track)
    {
        for (var i = 0; i < _activeSubTracks.Count; i++)
        {
            var t = _activeSubTracks[i];
            if (site != null && ReferenceEquals(t.Site, site)) return i;
            if (track != null && t.Track != null && t.Track.Url == track.Url) return i;
            if (track != null && t.Site != null && t.Site.Url == track.Url) return i;
        }
        return -1;
    }

    private void SetSyncOffset(int ms)
    {
        var next = Math.Clamp(ms, -SyncOffsetMaxMs, SyncOffsetMaxMs);
        SyncOffsetMs = next;
        if (_currentStream is { } st)
        {
            S.SubDelayByProvider[st.Provider.ToString()] = next;
            SettingsStore.Current.Save();
            AppLog.I("Subs", $"sync delay for {ProviderLabel(st.Provider)} -> {next}ms");
        }
        RaiseChanged();
    }

    private int PerProviderSyncMs(ProviderId provider) =>
        S.SubDelayByProvider.TryGetValue(provider.ToString(), out var v) ? v : 0;

    private static List<SubtitleCue> TryParseCues(string? body)
    {
        if (string.IsNullOrEmpty(body)) return new();
        try { return SubtitleParser.Parse(body) ?? new(); }
        catch (Exception ex)
        {
            AppLog.W("Subs", $"parse failed: {ex.Message}");
            return new();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Progress + auto-next
    // ─────────────────────────────────────────────────────────────────────────

    private void SaveProgressNow()
    {
        try
        {
            var req = _currentRequest;
            if (req is null || string.IsNullOrEmpty(req.ImdbId)) return;
            var posMs = Math.Max(0, PositionSec) * 1000.0;
            if (posMs < ProgressMinPosMs) return;
            var durMs = DurationSec > 0 ? DurationSec * 1000.0 : 0;
            ProgressStore.Current.Save(new WatchProgress
            {
                ImdbId = req.ImdbId,
                Type = req.Kind,
                Season = req.Season,
                Episode = req.Episode,
                PositionMs = posMs,
                DurationMs = durMs,
                Title = _details is { Name.Length: > 0 } d ? d.Name : req.Title,
                EpisodeName = EpisodeNameFor(req),
                Poster = _details is { Poster.Length: > 0 } p ? p.Poster : req.Poster,
                UpdatedAt = DateTime.UtcNow,
            });
            // Watched = position > 90% of duration for series episodes — the
            // store derives it; movies keep their progress entry as-is.
        }
        catch (Exception ex)
        {
            AppLog.E("Player", "progress save failed", ex);
        }
    }

    private string EpisodeNameFor(PlayRequest req)
    {
        if (req.Kind != MediaKind.Series) return "";
        var ep = _details?.Episodes?.FirstOrDefault(e => e.Season == req.Season && e.Number == req.Episode);
        return ep is { Name.Length: > 0 } named ? named.Name : (req.EpisodeName ?? "");
    }

    private SeasonEpisodeUi? NextFromEpisodes()
    {
        var eps = Episodes;
        if (eps.Count == 0 || _currentRequest is not { } req || req.Kind != MediaKind.Series)
            return null;
        var inSeason = eps.Where(e => e.Season == req.Season).OrderBy(e => e.Episode).ToList();
        var next = inSeason.FirstOrDefault(e => e.Episode == req.Episode + 1);
        if (next != null) return next;
        var nextSeason = eps.Select(e => e.Season).Where(s => s > req.Season).Distinct().OrderBy(s => s)
            .FirstOrDefault();
        if (nextSeason == 0) return null;
        var first = eps.Where(e => e.Season == nextSeason).OrderBy(e => e.Episode).FirstOrDefault();
        return first;
    }

    private void AutoNextGuard()
    {
        if (DurationSec <= 0 || Phase != PlayerPhase.Ready || _isUserPaused) return;
        var remaining = DurationSec - PositionSec;
        if (_currentRequest?.Kind != MediaKind.Series || !S.AutoNextEpisode) return;
        if (_autoNextTarget == null && remaining < AutoNextArmRemainingSec && remaining > -30)
        {
            var next = NextFromEpisodes();
            if (next != null) ArmAutoNext(next);
        }
        else if (_autoNextTarget != null && remaining > 30)
        {
            CancelAutoNext(); // user seeked back away from the end — disarm
        }
    }

    private void ArmAutoNext(SeasonEpisodeUi next)
    {
        _autoNextTarget = next;
        RaiseChanged();
        try { UpNext?.Invoke(next); }
        catch (Exception ex) { AppLog.E("Player", "UpNext handler failed", ex); }
        _ = AutoNextCountdownAsync(next);
    }

    private async Task AutoNextCountdownAsync(SeasonEpisodeUi target)
    {
        for (var count = AutoNextCountdownInitSec; count > 0; count--)
        {
            AutoNextCountdownSec = count;
            RaiseChanged();
            await Task.Delay(1_000);
            if (_autoNextTarget == null) return; // cancelled
        }
        if (_autoNextTarget == null) return;
        _autoNextTarget = null;
        AutoNextCountdownSec = null;
        StatusText = "Loading next episode…";
        RaiseChanged();
        SwitchEpisode(target.Season, target.Episode);
    }

    private void CancelAutoNext()
    {
        _autoNextTarget = null;
        if (AutoNextCountdownSec != null)
        {
            AutoNextCountdownSec = null;
            RaiseChanged();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Lifecycle
    // ─────────────────────────────────────────────────────────────────────────

    private void ResetSessionMemories()
    {
        _failedProviders.Clear();
        _playbackFailCounts.Clear();
        _autoReconnectTimes.Clear();
        _autoReResolved = false;
        _mappleQualityProbed = false;
        _recoveryStage = 0;
        _cleanSinceMs = 0;
        _rebufferTimes.Clear();
        RebuffersLast60s = 0;
        _bufferingSinceMs = 0;
        _stallStage = 0;
        _switchingSource = false;
        _readySinceLastResolve = false;
        _hadFirstReady = false;
        _idleRebuilds = 0;
        _idleBudgetLogged = false;
        _progressAccMs = 0;
    }

    private void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        try { _attachTcs.TrySetCanceled(); } catch { }
        try { SaveProgressNow(); }
        catch (Exception ex) { AppLog.E("Player", "final progress save failed", ex); }
        try { _loopsCts?.Cancel(); } catch { }
        try { _mpv.Stop(); } catch (Exception ex) { AppLog.E("Mpv", "stop failed", ex); }
        try { _mpv.Dispose(); } catch { }
        try
        {
            if (_proxyStarted) _proxy.Stop();
            _proxy.Dispose();
        }
        catch (Exception ex) { AppLog.E("Proxy", "proxy shutdown failed", ex); }
        try { SettingsStore.Current.SaveNow(); }
        catch (Exception ex) { AppLog.E("Player", "settings save failed", ex); }
        AppLog.I("Player", "controller released (playback stopped, progress saved, settings flushed)");
        RaiseChanged();
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static long NowMs() => Environment.TickCount64;

    private static string HostOf(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return uri.Host;
        }
        catch { }
        return "";
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];

    /// <summary>Run an engine operation fire-and-forget with full logging
    /// (async-void guards, contract §4).</summary>
    private void Fire(Func<Task> action, string what)
    {
        _ = FireGuardedAsync(action, what);
    }

    private async Task FireGuardedAsync(Func<Task> action, string what)
    {
        try { await action(); }
        catch (Exception ex) { AppLog.E("Mpv", $"{what} failed", ex); }
    }

    /// <summary>Budget an async operation: abandon it after the timeout
    /// (subtitle hosts must never delay the video).</summary>
    private static async Task WithTimeout(Task task, int timeoutMs)
    {
        var done = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != task) return;
        try { await task.ConfigureAwait(false); }
        catch { /* budgeted — errors logged by the caller */ }
    }

    private async Task<(string body, string ext)?> DownloadWithBudgetAsync(
        ProviderId origin, WyzieTrack track, int timeoutMs)
    {
        var t = WyzieApi.DownloadAsync(origin, track);
        var done = await Task.WhenAny(t, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != t) return null;
        try { return await t.ConfigureAwait(false); }
        catch (Exception ex)
        {
            AppLog.W("Subs", $"subtitle download failed: {ex.Message}");
            return null;
        }
    }

    private async Task<(WyzieTrack Track, List<SubtitleCue> Cues)?> WithTimeoutTupleAsync(
        Task<(WyzieTrack Track, List<SubtitleCue> Cues)?> task, int timeoutMs)
    {
        var done = await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (done != task) return null;
        try { return await task.ConfigureAwait(false); }
        catch { return null; }
    }

    /// <summary>Raise StateChanged on the captured UI context (contract §4:
    /// events marshaled to the context the controller was created on).</summary>
    private void RaiseChanged()
    {
        var ctx = _uiCtx;
        if (ctx is null || ctx == SynchronizationContext.Current)
        {
            try { StateChanged?.Invoke(); }
            catch (Exception ex) { AppLog.E("Player", "StateChanged handler failed", ex); }
        }
        else
        {
            ctx.Post(_ =>
            {
                try { StateChanged?.Invoke(); }
                catch (Exception ex) { AppLog.E("Player", "StateChanged handler failed", ex); }
            }, null);
        }
    }
}
