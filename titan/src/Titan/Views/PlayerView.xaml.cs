using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Titan.Data;
using Titan.Player;
using Titan.Providers;
using Titan.Services;
using Titan.UI;
using Titan.Util;
using Titan.ViewModels;

namespace Titan.Views;

/// <summary>
/// Full-screen player (PlayerScreen.kt port): mpv child-HWND surface with
/// subtitle overlay, auto-hiding controls (4.5 s), throttled live-seek bar
/// with buffered second bar, volume, dark flyout menus (Subs / Sync /
/// Episodes / Aspect / Quality / Source / Stats), up-next panel with 8 s
/// countdown, failed screen with per-provider retry + WebView fallback.
/// PlayerController state is consumed contract-safely: property names come
/// from the contract; change notifications via INotifyPropertyChanged when
/// available plus a 250 ms poll fallback.
/// </summary>
public partial class PlayerView : UserControl, INavigationAware
{
    /// <summary>Live player guard — App exit janitor must not run while set.</summary>
    public static PlayerView? Current { get; private set; }

    public PlayerController? Controller => _ctrl;

    private PlayerController? _ctrl;
    private PlayerLaunch? _launch;
    private PlayRequest _req = new();

    // timers
    private readonly DispatcherTimer _uiTick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _subTick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _cueTick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _hideTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    private readonly DispatcherTimer _upNextTick = new() { Interval = TimeSpan.FromSeconds(1) };

    // seek bar elements (code-built)
    private readonly Grid _seekTrack = new();
    private readonly Rectangle _seekTrackRect = new() { Height = 5, RadiusX = 2.5, RadiusY = 2.5 };
    private readonly Rectangle _seekBuffered = new() { Height = 5, RadiusX = 2.5, RadiusY = 2.5 };
    private readonly Rectangle _seekPlayed = new() { Height = 5, RadiusX = 2.5, RadiusY = 2.5 };
    private readonly Border _seekThumb = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(999), Opacity = 0 };
    private readonly TextBlock _timeNow = new();
    private readonly TextBlock _timeTotal = new();
    private double _trackWidth = 1;
    private bool _scrubbing;
    private double _scrubTargetSec;
    private long _lastSeekCommitMs;

    // state mirrors
    private string _lastPhase = "";
    private string _lastProvider = "";
    private string _lastStatus = "";
    private int _lastLadder = -1;
    private bool _controlsVisible;
    private bool _attached;
    private bool _torn;
    private bool _webViewShown;
    private bool _upNextShown;
    private bool _upNextDismissed;
    private int _upNextSeconds = 8;
    private int _volume = 100;
    private bool _muted;
    private bool _updatingVolume;

    // toast (mid-playback status messages — Android floating-status parity)
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };

    // stats panel fields (refreshed on tick)
    private TextBlock? _statProvider;
    private TextBlock? _statQuality;
    private TextBlock? _statBandwidth;
    private TextBlock? _statRebuffers;
    private TextBlock? _statBuffer;
    private TextBlock? _statStream;
    private TextBlock? _statBitrate;
    private TextBlock? _statDrops;
    private TextBlock? _statVideo;

    // reflection cache for the controller surface
    private static readonly ConcurrentDictionary<string, PropertyInfo?> PropCache = new();

    public PlayerView()
    {
        InitializeComponent();
        Current = this;
        // Resolution/DPI adaptive zoom — applied to the WPF chrome ONLY:
        // the MpvPanel is an HwndHost (child HWND) and is deliberately NOT
        // transformed (airspace: HWNDs are not transform-scaled; the video
        // surface sizes itself through its layout slot).
        UiScale.Apply(TopBar);
        UiScale.Apply(ControlsPanel);
        UiScale.Apply(FailedHost);
        UiScale.Apply(UpNextHost);
        UiScale.Apply(LoadingHost);
        UiScale.Apply(FloatingHint);
        UiScale.Apply(StatusToastHost);
        BuildSeekBar();
        _uiTick.Tick += (_, _) => Ui.Run(RefreshState, "player tick");
        _subTick.Tick += (_, _) => Ui.Run(RefreshSubtitles, "sub tick");
        _cueTick.Tick += (_, _) => Ui.Run(RefreshCues, "cue tick");
        _hideTimer.Tick += (_, _) => Ui.Run(() =>
        {
            // auto-hide pauses while a flyout menu is open (Android openMenu guard)
            if (_activeFlyout is { IsOpen: true }) { ResetHideTimer(); return; }
            if (IsPlayingSafe) HideControls();
        }, "controls hide");
        _toastTimer.Tick += (_, _) => Ui.Run(() =>
        {
            _toastTimer.Stop();
            Ui.BeginFade(StatusToastHost, StatusToastHost.Opacity, 0, 350);
        }, "toast expire");
        _upNextTick.Tick += (_, _) => Ui.Run(UpNextSecond, "up next tick");
        VideoPanel.Loaded += (_, _) => Ui.Run(TryAttachPanel, "mpv attach");
        Loaded += (_, _) => Ui.Run(() => Focus(), "player focus");
    }

    public void OnNavigatedTo(object? param)
    {
        if (param is PlayerLaunch launch)
        {
            Ui.Async(() => StartPlayAsync(launch), "player start");
        }
        else
        {
            AppLog.W("UI", "PlayerView navigated without a PlayerLaunch — backing out");
            Services.Navigation.Back();
        }
    }

    // ── launch ───────────────────────────────────────────────────────────────
    private async Task StartPlayAsync(PlayerLaunch launch)
    {
        _launch = launch;
        var d = launch.Details;
        var wp = launch.FromProgress;
        _req = new PlayRequest
        {
            ImdbId = d?.ImdbId ?? wp?.ImdbId ?? "",
            TmdbId = d?.TmdbId ?? "",
            Kind = d?.Kind ?? wp?.Type ?? MediaKind.Movie,
            Season = launch.Season,
            Episode = launch.Episode,
            Title = d?.Name ?? wp?.Title ?? "",
            EpisodeName = d?.Episodes.FirstOrDefault(e => e.Season == launch.Season && e.Number == launch.Episode)?.Name
                          ?? wp?.EpisodeName ?? "",
            Poster = d?.Poster ?? wp?.Poster ?? "",
        };
        TitleText.Text = _req.Title + (string.IsNullOrEmpty(_req.EpisodeName) ? "" : " · " + _req.EpisodeName);

        _ctrl = new PlayerController();
        _ctrl.StateChanged += () => Dispatcher.InvokeAsync(() => Ui.Run(RefreshState, "ctrl state"));
        try
        {
            await _ctrl.PlayAsync(_req, launch.ForcedProvider).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "PlayAsync failed", ex);
        }
        _uiTick.Start();
        _subTick.Start();
        _cueTick.Start();
        RefreshState();
    }

    private bool IsPlayingSafe
    {
        get
        {
            try { return _ctrl?.IsPlaying ?? false; }
            catch { return false; }
        }
    }

    private static bool Try<T>(Func<T> f, out T value)
    {
        try { value = f(); return true; }
        catch { value = default!; return false; }
    }

    // ── controller reflection helpers (compile-safe across agent APIs) ────────
    private static PropertyInfo? Prop(string name)
        => PropCache.GetOrAdd(name, n => typeof(PlayerController).GetProperty(n));

    private object? GetProp(string name)
    {
        var ctrl = _ctrl;
        if (ctrl is null) return null;
        try { return Prop(name)?.GetValue(ctrl); }
        catch (Exception ex) { AppLog.W("UI", $"prop read failed: {name}: " + ex.Message); return null; }
    }

    private string PropString(string name) => GetProp(name)?.ToString() ?? "";

    private string PhaseName => PropString("Phase");

    private List<string> ListPropLabels(string name)
    {
        var v = GetProp(name) as System.Collections.IEnumerable;
        var labels = new List<string>();
        if (v is null) return labels;
        foreach (var item in v)
        {
            if (item is null) continue;
            if (item is string s) { labels.Add(s); continue; }
            var label = item.GetType().GetProperty("Label")?.GetValue(item) as string;
            labels.Add(label ?? item.ToString() ?? "");
        }
        return labels;
    }

    private List<SubtitleCue>? TryCues()
    {
        foreach (var name in new[] { "ActiveCues", "Cues", "SubtitleCues" })
        {
            if (GetProp(name) is System.Collections.IEnumerable v)
            {
                var list = new List<SubtitleCue>();
                foreach (var item in v)
                {
                    if (item is SubtitleCue c) list.Add(c);
                }
                if (list.Count > 0) return list;
            }
        }
        return null;
    }

    private object? Invoke(string method, params object[] args)
    {
        var ctrl = _ctrl;
        if (ctrl is null) return null;
        try
        {
            var types = args.Select(a => a.GetType()).ToArray();
            var mi = typeof(PlayerController).GetMethod(method, types) ?? typeof(PlayerController).GetMethod(method);
            return mi?.Invoke(ctrl, args);
        }
        catch (Exception ex)
        {
            AppLog.W("UI", $"invoke {method} failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>Attaches the mpv panel HWND once Preparing/Ready (guarded).</summary>
    private void TryAttachPanel()
    {
        if (_attached || _ctrl is null) return;
        var phase = PhaseName;
        if (phase is not ("Preparing" or "Ready")) return;
        var handle = VideoPanel.WindowHandle;
        if (handle == IntPtr.Zero) return;
        _attached = true;
        // v1.2.0: AttachHwnd spawns mpv ASYNC (worker thread) — "is not null"
        // only means the call was ACCEPTED; the old log line claimed a false
        // success seconds before mpv's death (the misleading "panel attached"
        // line in the v1.1.0 incident log).
        var started = Invoke("AttachHwnd", handle) is not null;
        AppLog.I("UI", started
            ? "mpv attach initiated (async — result surfaces via phase changes)"
            : "AttachHwnd not present on PlayerController — relying on controller-side attach");
    }

    // ── main state refresh (poll + INPC) ─────────────────────────────────────
    private void RefreshState()
    {
        if (_ctrl is null || _torn) return;
        try
        {
            var phase = PhaseName;
            if (phase != _lastPhase)
            {
                OnPhaseChanged(phase);
                _lastPhase = phase;
            }

            // loading status text
            if (phase is "LoadingMeta" or "Resolving" or "Preparing")
            {
                var status = PropString("StatusText");
                LoadingStatus.Text = status.Length > 0 ? status : phase switch
                {
                    "LoadingMeta" => "Loading metadata…",
                    "Resolving" => "Verifying stream candidates…",
                    _ => "Preparing playback…",
                };
            }

            // status toast while READY: mid-playback messages ("capped to 1080p",
            // "link expired — reconnecting", "switching to X…") used to be
            // invisible — this is the Android floating-status parity.
            var currentStatus = PropString("StatusText");
            if (phase == "Ready" && currentStatus.Length > 0 && currentStatus != _lastStatus)
            {
                ShowToast(currentStatus);
            }
            _lastStatus = currentStatus;

            // badges
            var provider = PropString("CurrentProvider");
            var mapple = PropString("MappleSource");
            var providerLabel = provider.Length > 0 ? provider : "—";
            if (mapple.Length > 0) providerLabel += " · " + mapple;
            if (providerLabel != _lastProvider)
            {
                _lastProvider = providerLabel;
                ProviderBadgeHost.Children.Clear();
                if (providerLabel != "—") ProviderBadgeHost.Children.Add(new Badge(providerLabel));
            }
            var ladder = Try(() => _ctrl!.LadderTop, out var ladderTop) ? ladderTop : 0;
            if (ladder != _lastLadder)
            {
                _lastLadder = ladder;
                ResBadgeHost.Children.Clear();
                if (ladder > 0)
                {
                    var is4k = ladder >= 2000;
                    ResBadgeHost.Children.Add(new Badge(is4k ? "4K 2160p" : $"{ladder}p", accent: is4k));
                }
            }

            // play/pause glyph
            var playing = IsPlayingSafe;
            PlayPauseGlyph.Text = playing ? "\uE769" : "\uE768";

            // active-state button labels (Android parity: the buttons SAY what's on)
            var subLabel = PropString("ActiveSubLabel");
            SubsButton.Content = subLabel.Length > 0 && subLabel.Length <= 14 ? subLabel : "Subs";
            var syncMs = Try(() => _ctrl!.SyncOffsetMs, out var so) ? so : 0;
            SyncButton.Content = syncMs == 0 ? "Sync" : $"Sync {(syncMs > 0 ? "+" : "−")}{Math.Abs(syncMs) / 1000.0:0.0}s";
            var audioLabel = PropString("ActiveAudioLabel");
            AudioButton.Content = audioLabel.Length > 0 && audioLabel.Length <= 14 ? audioLabel : "Audio";

            // seek bar + times
            UpdateSeekBar();

            // controls visibility while paused → keep visible
            if (phase == "Ready" && !playing && !_controlsVisible && !IsWebFallback) ShowControls();

            UpdateStatsFlyout();
            DetectUpNext();
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "player state refresh failed", ex);
        }
    }

    private void OnPhaseChanged(string phase)
    {
        AppLog.I("UI", "player phase → " + phase);
        switch (phase)
        {
            case "LoadingMeta":
            case "Resolving":
                // A fresh pipeline (first play, Retry, provider rotation): the
                // view-side attach guard must release so the panel re-attaches —
                // after a spawn-time mpv death Retry previously dead-looped.
                _attached = false;
                LoadingHost.Visibility = Visibility.Visible;
                Buffering.ShowNow();
                FailedHost.Visibility = Visibility.Collapsed;
                break;
            case "Preparing":
                LoadingHost.Visibility = Visibility.Visible;
                Buffering.ShowDelayed(); // 400 ms delayed fade-in
                FailedHost.Visibility = Visibility.Collapsed;
                TryAttachPanel();
                break;
            case "Ready":
                LoadingHost.Visibility = Visibility.Collapsed;
                Buffering.Hide();
                FailedHost.Visibility = Visibility.Collapsed;
                TryAttachPanel();
                ShowControls();
                RefreshCues();
                break;
            case "Failed":
                LoadingHost.Visibility = Visibility.Collapsed;
                Buffering.Hide();
                ShowFailedScreen();
                break;
            case "WebViewFallback":
                LoadingHost.Visibility = Visibility.Collapsed;
                Buffering.Hide();
                ShowWebViewFallback();
                ShowControls();
                break;
        }
    }

    private bool IsWebFallback => _webViewShown && WebHost.Visibility == Visibility.Visible;

    // ── seek bar ─────────────────────────────────────────────────────────────
    private void BuildSeekBar()
    {
        _seekTrackRect.Fill = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36));
        _seekBuffered.Fill = new SolidColorBrush(Color.FromArgb(0x99, 0x4A, 0x5D, 0xFF));
        _seekPlayed.Fill = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC));
        _seekThumb.Background = Brushes.White;
        _seekThumb.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x5D, 0xFF));
        _seekThumb.BorderThickness = new Thickness(2);
        _seekThumb.VerticalAlignment = VerticalAlignment.Center;
        _seekThumb.HorizontalAlignment = HorizontalAlignment.Left;
        _seekThumb.IsHitTestVisible = false;
        _seekThumb.RenderTransformOrigin = new Point(0.5, 0.5);
        _seekThumb.RenderTransform = new ScaleTransform(1, 1);

        foreach (var rect in new[] { _seekTrackRect, _seekBuffered, _seekPlayed })
        {
            rect.VerticalAlignment = VerticalAlignment.Center;
            rect.HorizontalAlignment = HorizontalAlignment.Left;
            _seekTrack.Children.Add(rect);
        }
        _seekTrack.Children.Add(_seekThumb);
        _seekTrack.Background = Brushes.Transparent;
        _seekTrack.Cursor = Cursors.Hand;
        _seekTrack.MinHeight = 26;
        _seekTrack.Margin = new Thickness(10, 0, 10, 0);
        _seekTrack.SizeChanged += (_, _) => _trackWidth = Math.Max(1, _seekTrack.ActualWidth);
        _seekTrack.MouseLeftButtonDown += OnSeekMouseDown;
        _seekTrack.MouseMove += OnSeekMouseMove;
        _seekTrack.MouseLeftButtonUp += OnSeekMouseUp;
        _seekTrack.MouseEnter += (_, _) => ShowThumb(true);
        _seekTrack.MouseLeave += (_, _) => { if (!_scrubbing) ShowThumb(false); };

        _timeNow.FontSize = 11.5;
        _timeNow.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5));
        _timeNow.VerticalAlignment = VerticalAlignment.Center;
        _timeNow.Width = 56;
        _timeNow.Text = "0:00";
        _timeTotal.FontSize = 11.5;
        _timeTotal.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5));
        _timeTotal.VerticalAlignment = VerticalAlignment.Center;
        _timeTotal.Width = 62;
        _timeTotal.TextAlignment = TextAlignment.Right;
        _timeTotal.Text = "0:00";

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        Grid.SetColumn(_timeNow, 0);
        Grid.SetColumn(_seekTrack, 1);
        Grid.SetColumn(_timeTotal, 2);
        grid.Children.Add(_timeNow);
        grid.Children.Add(_seekTrack);
        grid.Children.Add(_timeTotal);
        SeekHost.Children.Add(grid);
    }

    private void UpdateSeekBar()
    {
        if (_ctrl is null) return;
        var pos = Try(() => _ctrl!.PositionSec, out var p) ? p : 0;
        var dur = Try(() => _ctrl!.DurationSec, out var d) ? d : 0;
        var buffered = Try(() => _ctrl!.BufferAheadSec, out var b) ? b : 0;
        if (dur <= 0) return;

        if (!_scrubbing)
        {
            var posFrac = Math.Clamp(pos / dur, 0, 1);
            _seekPlayed.Width = Math.Max(0, _trackWidth * posFrac);
            _seekThumb.Margin = new Thickness(Math.Max(0, _trackWidth * posFrac - 7), 0, 0, 0);
            _timeNow.Text = Ui.TimeHms(pos * 1000);
        }
        _timeTotal.Text = Ui.TimeHms(dur * 1000);
        var bufFrac = Math.Clamp((pos + buffered) / dur, 0, 1);
        _seekBuffered.Width = Math.Max(0, _trackWidth * bufFrac);
    }

    /// <summary>Thumb hover/scrub affordance: fade + grow (was an opacity snap).</summary>
    private void ShowThumb(bool on)
    {
        Ui.BeginFade(_seekThumb, _seekThumb.Opacity, on ? 1 : 0, 120);
        var sc = _seekThumb.RenderTransform as ScaleTransform;
        if (sc is not null)
        {
            var to = on ? 1.25 : 1.0;
            sc.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(sc.ScaleX, to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            sc.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(sc.ScaleY, to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    private void OnSeekMouseDown(object sender, MouseButtonEventArgs e)
    {
        var dur = Try(() => _ctrl!.DurationSec, out var d) ? d : 0;
        if (dur <= 0) return;
        _scrubbing = true;
        ShowThumb(true);
        _seekTrack.CaptureMouse();
        ScrubTo(e.GetPosition(_seekTrack).X);
        e.Handled = true;
    }

    private void OnSeekMouseMove(object sender, MouseEventArgs e)
    {
        if (!_scrubbing) return;
        ScrubTo(e.GetPosition(_seekTrack).X);
        e.Handled = true;
    }

    private void OnSeekMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_scrubbing) return;
        _scrubbing = false;
        ShowThumb(false);
        _seekTrack.ReleaseMouseCapture();
        CommitSeek();
        e.Handled = true;
    }

    /// <summary>Live-seek: throttled at 400 ms while scrubbing (immediate commit on release).</summary>
    private void ScrubTo(double x)
    {
        var dur = Try(() => _ctrl!.DurationSec, out var d) ? d : 0;
        if (dur <= 0) return;
        _scrubTargetSec = Math.Clamp(x / _trackWidth, 0, 1) * dur;
        var frac = _scrubTargetSec / dur;
        _seekPlayed.Width = Math.Max(0, _trackWidth * frac);
        _seekThumb.Margin = new Thickness(Math.Max(0, _trackWidth * frac - 7), 0, 0, 0);
        _timeNow.Text = Ui.TimeHms(_scrubTargetSec * 1000);
        if (Environment.TickCount64 - _lastSeekCommitMs > 400) CommitSeek();
    }

    private void CommitSeek()
    {
        var ctrl = _ctrl;
        if (ctrl is null) return;
        var pos = Try(() => ctrl.PositionSec, out var p) ? p : 0;
        var delta = _scrubTargetSec - pos;
        if (Math.Abs(delta) < 0.2) return;
        _lastSeekCommitMs = Environment.TickCount64;
        try { ctrl.SeekBy(delta); }
        catch (Exception ex) { AppLog.E("UI", "seek failed", ex); }
        FlashHint(Ui.TimeHms(_scrubTargetSec * 1000));
    }

    // ── controls visibility (auto-hide 4.5 s while playing) ──────────────────
    private void ShowControls()
    {
        if (_controlsVisible) { ResetHideTimer(); return; }
        _controlsVisible = true;
        TopBar.Visibility = Visibility.Visible;
        ControlsPanel.Visibility = Visibility.Visible;
        foreach (var el in new FrameworkElement[] { TopBar, ControlsPanel })
        {
            el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
            if (el.RenderTransform is not TranslateTransform) el.RenderTransform = new TranslateTransform();
            ((TranslateTransform)el.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(180)));
        }
        ResetHideTimer();
    }

    private void HideControls()
    {
        if (!_controlsVisible) return;
        _controlsVisible = false;
        foreach (var el in new FrameworkElement[] { TopBar, ControlsPanel })
        {
            el.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)));
            if (el.RenderTransform is TranslateTransform tt)
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 14, TimeSpan.FromMilliseconds(200)));
        }
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (!_controlsVisible)
            {
                TopBar.Visibility = Visibility.Collapsed;
                ControlsPanel.Visibility = Visibility.Collapsed;
            }
        };
        t.Start();
    }

    private void ResetHideTimer()
    {
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    // ── subtitles ────────────────────────────────────────────────────────────
    private void RefreshSubtitles()
    {
        if (_ctrl is null || _torn) return;
        try
        {
            var posMs = Try(() => _ctrl!.PositionSec, out var p) ? p * 1000 : 0;
            Subs.SetPositionMs(posMs);
            if (Try(() => _ctrl!.SyncOffsetMs, out var sync)) Subs.SetSyncOffsetMs(sync);
        }
        catch (Exception ex) { AppLog.W("UI", "sub tick failed: " + ex.Message); }
    }

    private void RefreshCues()
    {
        if (_ctrl is null || _torn) return;
        var cues = TryCues();
        if (cues is not null) Subs.SetCues(cues);
    }

    // ── failed screen ────────────────────────────────────────────────────────
    private void ShowFailedScreen()
    {
        var msg = PropString("ErrorMessage");
        FailedMessage.Text = msg.Length > 0 ? msg : "The stream could not be started.";
        var tried = ListPropLabels("ProvidersTried");
        FailedProviders.Text = tried.Count > 0 ? "Providers tried: " + string.Join(", ", tried) : "";
        FailedProviderRetryList.Children.Clear();
        foreach (ProviderId p in Enum.GetValues<ProviderId>())
        {
            var b = new Button
            {
                Content = "Retry · " + p,
                FontSize = 12.5,
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 110,
            };
            var provider = p;
            b.Click += (_, _) => Ui.Run(() => RetryFrom(provider), "retry provider");
            FailedProviderRetryList.Children.Add(b);
        }
        // entrance: rise + fade (was an instant pop)
        if (FailedHost.Visibility != Visibility.Visible)
        {
            FailedHost.Visibility = Visibility.Visible;
            if (FailedHost.Children.OfType<FrameworkElement>().FirstOrDefault() is { } card) Fx.PanelIn(card, 240, 18);
        }
        ShowControls();
    }

    private void RetryFrom(ProviderId p)
    {
        var ctrl = _ctrl;
        if (ctrl is null) return;
        try
        {
            FailedHost.Visibility = Visibility.Collapsed;
            ctrl.RetryFrom(p);
        }
        catch (Exception ex) { AppLog.E("UI", "retry failed", ex); }
    }

    // ── WebView fallback ──────────────────────────────────────────────────────
    private void ShowWebViewFallback()
    {
        if (_webViewShown) return;
        _webViewShown = true;
        var url = GetProp("WebViewUrl") as string;
        if (string.IsNullOrWhiteSpace(url)) url = BuildEmbedUrl();
        try
        {
            // ONE control for the whole lifetime of the view (a fresh
            // WebViewPlayerView per entry leaked a browser process each time).
            _webView = new Titan.UI.WebViewPlayerView { EmbedUrl = url };
            WebHost.Children.Add(_webView);
            AppLog.I("UI", "WebView fallback active");
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "WebViewPlayerView embed failed", ex);
        }
        WebHost.Visibility = Visibility.Visible;
        VideoPanel.Visibility = Visibility.Collapsed;
        Subs.Visibility = Visibility.Collapsed;
        FailedHost.Visibility = Visibility.Collapsed;
        LoadingHost.Visibility = Visibility.Collapsed;
    }

    private string BuildEmbedUrl()
    {
        try
        {
            var provider = _launch?.ForcedProvider
                           ?? (Enum.TryParse<ProviderId>(PropString("CurrentProvider"), out var parsed) ? (ProviderId?)parsed : null)
                           ?? SettingsStore.Current.S.ProviderOrder.Cast<ProviderId?>().FirstOrDefault();
            if (provider is null) return "";
            return ProviderApi.EmbedUrl(_req, provider.Value);
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "embed url build failed", ex);
            return "";
        }
    }

    // ── up next (8 s countdown at episode end) ───────────────────────────────
    private void DetectUpNext()
    {
        var ctrl = _ctrl;
        if (ctrl is null || _launch?.Details?.Kind != MediaKind.Series) return;
        if (!SettingsStore.Current.S.AutoNextEpisode) return;
        var pos = Try(() => ctrl.PositionSec, out var p) ? p : 0;
        var dur = Try(() => ctrl.DurationSec, out var d) ? d : 0;
        if (dur <= 0) return;

        if (!_upNextShown && !_upNextDismissed && pos >= Math.Max(0, dur - 8) && IsPlayingSafe)
        {
            var next = GetNextEpisodeInfo();
            if (next is not null)
            {
                _upNextShown = true;
                _upNextSeconds = 8;
                UpNextLabel.Text = $"Up next · S{next.Season} E{next.Number}";
                UpNextName.Text = next.Name.Length > 0 ? next.Name : $"Episode {next.Number}";
                UpNextHost.Visibility = Visibility.Visible;
                // entrance: slide up + fade (was an instant pop)
                if (UpNextHost.Children.OfType<FrameworkElement>().FirstOrDefault() is { } panel) Fx.PanelIn(panel, 240, 20);
                _upNextTick.Start();
            }
        }
        else if (pos < dur - 60 && (_upNextShown || _upNextDismissed))
        {
            // new episode started → re-arm
            _upNextShown = false;
            _upNextDismissed = false;
            UpNextHost.Visibility = Visibility.Collapsed;
            _upNextTick.Stop();
        }
    }

    private EpisodeInfo? GetNextEpisodeInfo()
    {
        var d = _launch?.Details;
        if (d is null || _launch is null) return null;
        var eps = d.Episodes.OrderBy(e => e.Season).ThenBy(e => e.Number).ToList();
        var idx = eps.FindIndex(e => e.Season == _launch.Season && e.Number == _launch.Episode);
        if (idx >= 0 && idx + 1 < eps.Count) return eps[idx + 1];
        return eps.FirstOrDefault();
    }

    private void UpNextSecond()
    {
        if (!_upNextShown) return;
        _upNextSeconds--;
        UpNextCount.Text = _upNextSeconds > 0 ? $"Playing in {_upNextSeconds}s…" : "Starting…";
        if (_upNextSeconds <= 0) PlayUpNextNow();
    }

    private void PlayUpNextNow()
    {
        UpNextHost.Visibility = Visibility.Collapsed;
        _upNextTick.Stop();
        _upNextShown = false;
        _upNextDismissed = false;
        var next = GetNextEpisodeInfo();
        try
        {
            var ctrl = _ctrl;
            if (ctrl is null) return;
            if (next is not null)
            {
                ctrl.SwitchEpisode(next.Season, next.Number);
                if (_launch is not null)
                {
                    _launch.Season = next.Season;
                    _launch.Episode = next.Number;
                    TitleText.Text = _req.Title + " · " + next.Name;
                }
            }
            else
            {
                ctrl.NextEpisode();
            }
        }
        catch (Exception ex) { AppLog.E("UI", "next episode failed", ex); }
    }

    private void OnUpNextCancel(object sender, RoutedEventArgs e)
    {
        Ui.Run(() =>
        {
            UpNextHost.Visibility = Visibility.Collapsed;
            _upNextTick.Stop();
            _upNextShown = false;
            _upNextDismissed = true;
        }, "up next cancel");
    }

    private void OnUpNextPlayNow(object sender, RoutedEventArgs e) => Ui.Run(PlayUpNextNow, "up next play now");

    // ── stats flyout ─────────────────────────────────────────────────────────
    private void UpdateStatsFlyout()
    {
        if (_statProvider is null || _ctrl is null) return;
        try
        {
            _statProvider.Text = "Provider: " + (PropString("CurrentProvider").Length > 0 ? PropString("CurrentProvider") : "—")
                                 + (PropString("MappleSource").Length > 0 ? " · " + PropString("MappleSource") : "");
            var kind = Try(() => _ctrl!.StreamKind, out var k) ? k : "";
            _statStream.Text = "Stream: " + (PropString("QualityLabel").Length > 0 ? PropString("QualityLabel") : "—")
                              + (kind.Length > 0 ? " · " + kind : "");
            var vw = Try(() => _ctrl!.VideoWidth, out var w) ? w : 0;
            var vh = Try(() => _ctrl!.VideoHeight, out var h) ? h : 0;
            _statVideo.Text = vw > 0 ? $"Video: {vw}×{vh}" : "Video: —";
            _statQuality.Text = "Ladder top: " + (Try(() => _ctrl!.LadderTop, out var top) && top > 0 ? $"{top}p" : "—");
            var vbr = Try(() => _ctrl!.VideoBitrateBps, out var vb) ? vb : 0;
            _statBitrate.Text = vbr > 0
                ? $"Video bitrate: {(vbr >= 1_000_000 ? vbr / 1_000_000.0 + " Mbps" : vbr / 1000 + " kbps")}"
                : "Video bitrate: —";
            var bps = Try(() => _ctrl!.BandwidthBps, out var bw) ? bw : 0;
            _statBandwidth.Text = bps > 0
                ? $"Bandwidth: {(bps >= 1_000_000 ? bps / 1_000_000.0 + " Mbps" : bps / 1000 + " kbps")}"
                : "Bandwidth: —";
            var drops = Try(() => _ctrl!.DroppedFrames, out var dr) ? dr : 0;
            _statDrops.Text = $"Dropped frames: {(drops > 0 ? drops.ToString() + " (decoder/VO)" : "0")}";
            var reb = Try(() => _ctrl!.RebuffersLast60s, out var r) ? r : 0;
            _statRebuffers.Text = $"Rebuffers (60 s): {reb}";
            var ahead = Try(() => _ctrl!.BufferAheadSec, out var a) ? a : 0;
            _statBuffer.Text = ahead > 0 ? $"Buffer ahead: {ahead:0.0}s" : "Buffer ahead: —";
        }
        catch (Exception ex) { AppLog.W("UI", "stats update: " + ex.Message); }
    }

    // ── flyout helpers (dark popup panels above the control bar) ────────────
    private Popup? _activeFlyout;

    private void OpenFlyout(FrameworkElement anchor, FrameworkElement content, int width = 320)
    {
        try { if (_activeFlyout is not null) _activeFlyout.IsOpen = false; }
        catch { /* ignore stale popup */ }
        _activeFlyout = Flyouts.Open(anchor, content, width);
    }

    private void CloseFlyout()
    {
        try
        {
            if (_activeFlyout is not null) _activeFlyout.IsOpen = false;
        }
        catch (Exception ex) { AppLog.W("UI", "flyout close: " + ex.Message); }
        _activeFlyout = null;
    }

    private static TextBlock FlyoutHeader(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.Bold,
        Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
        Margin = new Thickness(0, 0, 0, 6),
    };

    private Button FlyoutRow(string label, Action onClick, bool selected = false)
    {
        var b = new Button
        {
            Content = label,
            FontSize = 12.5,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 1),
            MinHeight = 38,
            Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
        };
        if (selected) b.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A));
        b.Click += (_, _) => Ui.Run(() => { onClick(); CloseFlyout(); }, "flyout action");
        return b;
    }

    // ── Subs menu ────────────────────────────────────────────────────────────
    private void OnSubsMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var panel = new StackPanel { Width = 280 };
        panel.Children.Add(FlyoutHeader("Subtitles"));
        var labels = ListPropLabels("ActiveSubTracks");
        var selected = Try(() => _ctrl!.SelectedSubIndex, out var sel) ? sel : -1;
        if (labels.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "No subtitle tracks yet…",
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                FontSize = 12.5,
                Margin = new Thickness(0, 0, 0, 6),
            });
        }
        else
        {
            for (var i = 0; i < labels.Count; i++)
            {
                var idx = i;
                panel.Children.Add(FlyoutRow((idx == selected ? "✓ " : "") + labels[i], () =>
                {
                    try { _ctrl!.DisableEmbeddedSub(); _ctrl!.SetSubtitleTrack(idx); }
                    catch (Exception ex) { AppLog.E("UI", "set subtitle failed", ex); }
                }, selected: idx == selected));
            }
        }

        // "From this stream" — tracks embedded in the HLS manifest (mpv renders
        // them natively via sid; the app-side overlay steps aside).
        var embedded = _ctrl?.EmbeddedSubTracks ?? new List<MpvTrack>();
        if (embedded.Count > 0)
        {
            panel.Children.Add(FlyoutHeader("From this stream"));
            var active = Try(() => _ctrl!.EmbeddedSubActive, out var emb) && emb;
            foreach (var t in embedded)
            {
                var trackId = t.Id;
                var label = (t.Selected && active ? "✓ " : "") + t.DisplayLabel();
                panel.Children.Add(FlyoutRow(label, () =>
                {
                    try { _ctrl!.SelectEmbeddedSub(trackId); }
                    catch (Exception ex) { AppLog.E("UI", "embedded sub failed", ex); }
                }, selected: t.Selected && active));
            }
        }

        panel.Children.Add(FlyoutRow("Off", () =>
        {
            try { _ctrl!.SubtitlesOff(); }
            catch (Exception ex) { AppLog.E("UI", "subtitles off failed", ex); }
        }));
        OpenFlyout((Button)sender, panel);
    }

    // ── Audio menu (multi-language streams — Android parity) ───────────────────
    private void OnAudioMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var panel = new StackPanel { Width = 280 };
        panel.Children.Add(FlyoutHeader("Audio track"));
        var tracks = _ctrl?.AudioTracks ?? new List<MpvTrack>();
        if (tracks.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "This stream has a single audio track.",
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            });
        }
        else
        {
            panel.Children.Add(FlyoutRow("Auto — default language", () =>
            {
                try { _ctrl!.SetAudioAuto(); }
                catch (Exception ex) { AppLog.E("UI", "audio auto failed", ex); }
            }));
            foreach (var t in tracks)
            {
                var id = t.Id;
                panel.Children.Add(FlyoutRow((t.Selected ? "✓ " : "") + t.DisplayLabel(), () =>
                {
                    try { _ctrl!.SetAudioTrack(id); }
                    catch (Exception ex) { AppLog.E("UI", "audio track failed", ex); }
                }, selected: t.Selected));
            }
        }
        OpenFlyout((Button)sender, panel);
    }

    // ── Sync menu ────────────────────────────────────────────────────────────
    private void OnSyncMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var panel = new StackPanel { Width = 320 };
        var offset = Try(() => _ctrl!.SyncOffsetMs, out var s) ? s : 0;
        panel.Children.Add(FlyoutHeader($"Subtitle sync · current {(offset >= 0 ? "+" : "")}{offset / 1000.0:0.0}s"));
        // Android fine-step parity: −5/−2/−1/−0.5/−0.25/−0.1 … +0.1/+0.25/+0.5/+1/+2/+5
        var fineRow = new WrapPanel();
        foreach (var (label, ms) in new[]
                 {
                     ("−5s", -5000), ("−2s", -2000), ("−1s", -1000), ("−0.5s", -500), ("−0.25s", -250), ("−0.1s", -100),
                     ("+0.1s", 100), ("+0.25s", 250), ("+0.5s", 500), ("+1s", 1000), ("+2s", 2000), ("+5s", 5000),
                 })
        {
            var delta = ms;
            var b = FlyoutRow(label, () => Nudge(delta));
            b.MinWidth = 62;
            b.Margin = new Thickness(0, 1, 6, 1);
            fineRow.Children.Add(b);
        }
        panel.Children.Add(fineRow);
        panel.Children.Add(FlyoutRow("Reset sync (0)", () =>
        {
            try { _ctrl!.NudgeSync(-offset); }
            catch (Exception ex) { AppLog.E("UI", "sync reset failed", ex); }
        }));
        panel.Children.Add(new TextBlock
        {
            Text = "− = earlier · + = later. The offset sticks per provider (Settings → Subtitle sync).",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
        OpenFlyout((Button)sender, panel);
    }

    private void Nudge(int deltaMs)
    {
        try { _ctrl!.NudgeSync(deltaMs); }
        catch (Exception ex) { AppLog.E("UI", "sync nudge failed", ex); }
    }

    // ── Episodes menu ────────────────────────────────────────────────────────
    private void OnEpisodesMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var panel = new StackPanel { Width = 340 };
        panel.Children.Add(FlyoutHeader("Episodes"));
        var d = _launch?.Details;
        if (d is null || d.Kind != MediaKind.Series)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Not a series.",
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                FontSize = 12.5,
            });
        }
        else
        {
            var scroller = new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            var list = new StackPanel();
            foreach (var season in d.Seasons.Where(s => s >= 1).OrderBy(s => s))
            {
                list.Children.Add(new TextBlock
                {
                    Text = $"Season {season}",
                    FontSize = 12.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
                    Margin = new Thickness(0, 8, 0, 2),
                });
                foreach (var ep in d.Episodes.Where(x => x.Season == season).OrderBy(x => x.Number))
                {
                    var watched = IsWatchedSafe(ep);
                    var current = _launch?.Season == season && _launch?.Episode == ep.Number;
                    var captured = ep;
                    list.Children.Add(FlyoutRow(
                        (watched ? "✓ " : current ? "▶ " : "") + $"S{ep.Season}E{ep.Number} · {ep.Name}",
                        () =>
                        {
                            try
                            {
                                _ctrl!.SwitchEpisode(captured.Season, captured.Number);
                                if (_launch is not null)
                                {
                                    _launch.Season = captured.Season;
                                    _launch.Episode = captured.Number;
                                }
                            }
                            catch (Exception ex) { AppLog.E("UI", "switch episode failed", ex); }
                        }, selected: current));
                }
            }
            scroller.Content = list;
            panel.Children.Add(scroller);
        }
        OpenFlyout((Button)sender, panel);
    }

    private static bool IsWatchedSafe(EpisodeInfo ep)
    {
        try { return ProgressStore.Current.IsWatched(ep); }
        catch { return false; }
    }

    // ── Aspect menu (mode + stretch sliders 100–160) ──────────────────────────
    private void OnAspectMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var s = SettingsStore.Current.S;
        var panel = new StackPanel { Width = 330 };
        panel.Children.Add(FlyoutHeader("Aspect ratio"));
        foreach (AspectMode mode in Enum.GetValues<AspectMode>())
        {
            var m = mode;
            panel.Children.Add(FlyoutRow(AspectLabel(m) + (s.Aspect == m ? "  ✓" : ""), () =>
            {
                Ui.Run(() =>
                {
                    s.Aspect = m;
                    SettingsStore.Current.Save();
                    ApplyAspect();
                }, "aspect set");
            }, selected: s.Aspect == m));
        }
        panel.Children.Add(FlyoutHeader("Manual stretch (100–160%)"));
        var xSlider = MakeStretchSlider(s.StretchXPct, v => s.StretchXPct = v);
        var ySlider = MakeStretchSlider(s.StretchYPct, v => s.StretchYPct = v);
        panel.Children.Add(xSlider);
        panel.Children.Add(ySlider);
        panel.Children.Add(FlyoutRow("Reset stretch (100%)", () =>
        {
            Ui.Run(() =>
            {
                s.StretchXPct = 100;
                s.StretchYPct = 100;
                SettingsStore.Current.Save();
                ApplyAspect();
            }, "stretch reset");
        }));
        OpenFlyout((Button)sender, panel, 340);
    }

    private static string AspectLabel(AspectMode m) => m switch
    {
        AspectMode.Auto => "Auto — no black bars",
        AspectMode.Fit => "Fit — letterbox",
        AspectMode.Fill => "Fill — stretch",
        AspectMode.Zoom => "Zoom — crop edges",
        _ => m.ToString(),
    };

    private StackPanel MakeStretchSlider(int initial, Action<int> onCommit)
    {
        var valueText = new TextBlock
        {
            Text = initial + "%",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            Width = 44,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var slider = new Slider
        {
            Minimum = 100,
            Maximum = 160,
            Value = initial,
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
        };
        slider.ValueChanged += (_, _) => valueText.Text = (int)slider.Value + "%";
        slider.LostMouseCapture += (_, _) => Ui.Run(() => onCommit((int)slider.Value), "stretch commit");
        slider.MouseLeftButtonUp += (_, _) => Ui.Run(() => { onCommit((int)slider.Value); ApplyAspect(); }, "stretch commit");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(slider);
        row.Children.Add(valueText);
        return row;
    }

    private void ApplyAspect()
    {
        var ctrl = _ctrl;
        if (ctrl is null) return;
        try
        {
            var s = SettingsStore.Current.S;
            ctrl.SetAspect(s.Aspect);
            ctrl.SetStretch(s.StretchXPct, s.StretchYPct);
        }
        catch (Exception ex) { AppLog.W("UI", "apply aspect failed: " + ex.Message); }
    }

    // ── Quality menu (honest ceilings from LadderTop) ───────────────────────
    private void OnQualityMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var s = SettingsStore.Current.S;
        var ladder = Try(() => _ctrl!.LadderTop, out var top) ? top : 0;
        var ceiling = ladder > 0 ? $"this source tops at {ladder}p" : "ladder unknown yet";
        var panel = new StackPanel { Width = 360 };
        panel.Children.Add(FlyoutHeader("Quality — " + ceiling));
        foreach (QualityMode mode in Enum.GetValues<QualityMode>())
        {
            var m = mode;
            panel.Children.Add(FlyoutRow(QualityLabel(m) + (s.Quality == m ? "  ✓" : ""), () =>
            {
                Ui.Run(() =>
                {
                    s.Quality = m;
                    SettingsStore.Current.Save();
                    try { _ctrl!.SetQuality(m, persist: true); }
                    catch (Exception ex) { AppLog.E("UI", "set quality failed", ex); }
                }, "quality set");
            }, selected: s.Quality == m));
        }
        panel.Children.Add(new TextBlock
        {
            Text = "4K lock always selects the top rendition, even on sources that top out lower.",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
        OpenFlyout((Button)sender, panel, 360);
    }

    private static string QualityLabel(QualityMode m) => m switch
    {
        QualityMode.Auto => "Auto — adaptive, up to 4K",
        QualityMode.Max => "4K lock — always top rendition",
        QualityMode.Cap1080 => "Cap at 1080p",
        QualityMode.Cap720 => "Cap at 720p",
        _ => m.ToString(),
    };

    // ── Source menu ──────────────────────────────────────────────────────────
    private void OnSourceMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var current = PropString("CurrentProvider");
        var panel = new StackPanel { Width = 300 };
        panel.Children.Add(FlyoutHeader("Source"));
        foreach (ProviderId p in Enum.GetValues<ProviderId>())
        {
            var provider = p;
            var isCurrent = string.Equals(current, p.ToString(), StringComparison.OrdinalIgnoreCase);
            panel.Children.Add(FlyoutRow((isCurrent ? "● " : "") + p.ToString(), () => RetryFrom(provider), selected: isCurrent));
        }
        panel.Children.Add(FlyoutRow("Open in WebView", () =>
        {
            Ui.Run(() =>
            {
                try { _ctrl!.OpenInWebView(); }
                catch (Exception ex) { AppLog.E("UI", "open in webview failed", ex); }
            }, "open in webview");
        }));
        panel.Children.Add(new TextBlock
        {
            Text = "Retry re-resolves from that provider (kept in the failed-providers memory).",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
        OpenFlyout((Button)sender, panel);
    }

    // ── Stats panel ──────────────────────────────────────────────────────────
    private void OnStatsMenu(object sender, RoutedEventArgs e)
    {
        ShowControls();
        var panel = new StackPanel { Width = 320 };
        panel.Children.Add(FlyoutHeader("Stats"));
        _statProvider = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statStream = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statVideo = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statQuality = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statBitrate = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statBandwidth = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statDrops = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statRebuffers = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        _statBuffer = new TextBlock { FontSize = 12.5, Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)), Margin = new Thickness(0, 2, 0, 2) };
        panel.Children.Add(_statProvider);
        panel.Children.Add(_statStream);
        panel.Children.Add(_statVideo);
        panel.Children.Add(_statQuality);
        panel.Children.Add(_statBitrate);
        panel.Children.Add(_statBandwidth);
        panel.Children.Add(_statDrops);
        panel.Children.Add(_statRebuffers);
        panel.Children.Add(_statBuffer);
        UpdateStatsFlyout();
        OpenFlyout((Button)sender, panel, 340);
    }

    // ── transport buttons ────────────────────────────────────────────────────
    private void OnSeekBackClick(object sender, RoutedEventArgs e) => Ui.Run(() => SeekRelative(-15), "seek back");

    private void OnSeekFwdClick(object sender, RoutedEventArgs e) => Ui.Run(() => SeekRelative(15), "seek fwd");

    private void SeekRelative(double seconds)
    {
        var ctrl = _ctrl;
        if (ctrl is null) return;
        try
        {
            ctrl.SeekBy(seconds);
            var pos = Try(() => ctrl.PositionSec, out var p) ? p : 0;
            FlashHint((seconds > 0 ? "+" : "") + seconds + " s · " + Ui.TimeHms(pos * 1000));
        }
        catch (Exception ex) { AppLog.E("UI", "seek failed", ex); }
        ResetHideTimer();
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => Ui.Run(TogglePause, "play pause");

    private void TogglePause()
    {
        var ctrl = _ctrl;
        if (ctrl is null) return;
        try
        {
            ctrl.PauseToggle();
            ShowControls();
        }
        catch (Exception ex) { AppLog.E("UI", "pause toggle failed", ex); }
    }

    // ── volume ───────────────────────────────────────────────────────────────
    private void SetVolume(int pct, bool flash = true)
    {
        _volume = Math.Clamp(pct, 0, 100);
        _muted = _volume == 0;
        _updatingVolume = true;
        VolumeSlider.Value = _volume;
        _updatingVolume = false;
        Invoke("SetVolume", _volume);
        if (flash) FlashHint("♪ " + (_muted ? "muted" : _volume + "%"));
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolume) return;
        Ui.Run(() => SetVolume((int)e.NewValue, flash: false), "volume change");
    }

    private void OnMuteClick(object sender, RoutedEventArgs e)
    {
        Ui.Run(() =>
        {
            if (_muted) SetVolume(Math.Max(20, _lastUnmutedVolume));
            else
            {
                _lastUnmutedVolume = _volume;
                SetVolume(0);
            }
        }, "mute");
    }

    private int _lastUnmutedVolume = 100;

    // ── input ────────────────────────────────────────────────────────────────
    private void OnRootKeyDown(object sender, KeyEventArgs e)
    {
        Ui.Run(() => HandleKey(e), "player key");
    }

    private void HandleKey(KeyEventArgs e)
    {
        var key = e.Key;
        switch (key)
        {
            case Key.Space:
                TogglePause();
                e.Handled = true;
                break;
            case Key.Left:
                SeekRelative(-15);
                e.Handled = true;
                break;
            case Key.Right:
                SeekRelative(15);
                e.Handled = true;
                break;
            case Key.Up:
                SetVolume(_volume + 5);
                e.Handled = true;
                break;
            case Key.Down:
                SetVolume(_volume - 5);
                e.Handled = true;
                break;
            case Key.Enter:
                if (!_controlsVisible) { ShowControls(); e.Handled = true; }
                break;
            case Key.F:
                ToggleFullscreen();
                e.Handled = true;
                break;
            case Key.Escape:
                if (_controlsVisible)
                {
                    HideControls();
                }
                else
                {
                    BackOut();
                }
                e.Handled = true;
                break;
        }
        if (e.Handled) ResetHideTimer();
    }

    private void ToggleFullscreen()
    {
        var window = Window.GetWindow(this) as MainWindow;
        if (window is null) return;
        Ui.Run(() => window.ToggleFullscreen(), "fullscreen toggle");
    }

    private void OnRootMouseMove(object sender, MouseEventArgs e)
    {
        // any mouse movement counts as interaction — refresh auto-hide window
        ResetHideTimer();
        if (!_controlsVisible && !_scrubbing) ShowControls();
    }

    private void OnVideoPreviewDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) OnVideoDoubleClick(sender, e);
    }

    private void OnVideoClick(object sender, MouseButtonEventArgs e)
    {
        Ui.Run(() =>
        {
            if (_controlsVisible) HideControls();
            else ShowControls();
        }, "video click");
        e.Handled = true;
    }

    private void OnVideoDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Android double-tap zones: left third −10 s, right third +10 s,
        // middle = fullscreen toggle (desktop mapping).
        Ui.Run(() =>
        {
            var width = Math.Max(1, ActualWidth);
            var x = e.GetPosition(this).X;
            if (x < width / 3) SeekRelative(-10);
            else if (x > width * 2 / 3) SeekRelative(10);
            else ToggleFullscreen();
        }, "video double click");
        e.Handled = true;
    }

    private void OnVideoWheel(object sender, MouseWheelEventArgs e)
    {
        Ui.Run(() => SetVolume(_volume + (e.Delta > 0 ? 5 : -5)), "wheel volume");
        e.Handled = true;
    }

    private void FlashHint(string text)
    {
        FloatingHint.Text = text;
        Ui.BeginFade(FloatingHint, 0, 1, 120);
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            Ui.BeginFade(FloatingHint, FloatingHint.Opacity, 0, 250);
        };
        t.Start();
    }

    // ── status toast (mid-playback status messages) ──────────────────────────
    private void ShowToast(string message)
    {
        StatusToast.Text = message;
        Ui.BeginFade(StatusToastHost, StatusToastHost.Opacity, 1, 180);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ── navigation / teardown ────────────────────────────────────────────────
    private void OnBackClick(object sender, RoutedEventArgs e) => Ui.Async(async () =>
    {
        await TeardownAsync();
        Services.Navigation.Back();
    }, "player back");

    private void OnOpenInWebViewClick(object sender, RoutedEventArgs e) => Ui.Run(() =>
    {
        try
        {
            _ctrl!.OpenInWebView();
        }
        catch (Exception ex) { AppLog.E("UI", "OpenInWebView failed", ex); }
    }, "open in webview");

    private void OnRetryClick(object sender, RoutedEventArgs e) => Ui.Run(() =>
    {
        var provider = Enum.TryParse<ProviderId>(PropString("CurrentProvider"), out var parsed)
            ? parsed
            : SettingsStore.Current.S.ProviderOrder.FirstOrDefault();
        RetryFrom(provider);
    }, "retry");

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Ui.Run(() =>
        {
            BuildOverlayLayer();
            Focus();
        }, "player overlay + focus on load");
    }

    // ── v1.2.0 airspace-safe chrome (see the OverlayPopup in PlayerView.xaml) ─

    private bool _overlayBuilt;

    /// <summary>Re-parents the whole player chrome into the overlay Popup.
    /// A child HWND (the mpv surface) always renders ABOVE WPF content in the
    /// same top-level window — so the loading spinner, the failed card, the
    /// top/bottom bars, subtitles and the toast were ALL covered by the black
    /// mpv child window (both pre-playback and during playback): that is the
    /// "black screen with no loading indicator / no visible error" report.
    /// The Popup is a separate top-level layered window and sits above the
    /// mpv surface — the same mechanism the app's flyout menus already use.</summary>
    private void BuildOverlayLayer()
    {
        if (_overlayBuilt) return;
        _overlayBuilt = true;
        try
        {
            // Order = the original RootGrid stacking order: InputLayer (the
            // full-bleed hit-test floor) first, chrome above it.
            var chrome = new UIElement[]
            {
                InputLayer, Subs, LoadingHost, TopBar, ControlsPanel,
                FailedHost, UpNextHost, FloatingHint, StatusToastHost,
            };
            foreach (var el in chrome) RootGrid.Children.Remove(el);
            foreach (var el in chrome) OverlayRoot.Children.Add(el);

            OverlayPopup.PlacementTarget = RootGrid;
            OverlayPopup.Placement = PlacementMode.Relative; // target top-left + offsets
            OverlayPopup.HorizontalOffset = 0;
            OverlayPopup.VerticalOffset = 0;
            SyncOverlaySize();
            RootGrid.SizeChanged += (_, _) => SyncOverlaySize();
            // v1.4.0: re-open hook — the popup HWND is recreated on every open
            // (PMv2) and its DPI can differ from the window's; the full physical
            // re-sync runs each time the popup opens.
            OverlayPopup.Opened += (_, _) => SyncOverlaySize();
            // Classic WPF quirk: an open Popup does not follow its target when
            // the window is moved/resized — the old ±0.01 nudge only
            // REPOSITIONED; v1.4.0 runs the full physical re-sync instead.
            // v1.4.0 review: the handlers are stored so Teardown can DETACH
            // them — the MainWindow outlives every PlayerView and anonymous
            // lambdas would leak each played title's whole visual tree onto
            // the window's event lists (dead views re-syncing on every move).
            var win = Window.GetWindow(this);
            if (win != null)
            {
                _overlayWindow = win;
                win.LocationChanged += OnOverlayWindowMoved;
                win.SizeChanged += OnOverlayWindowMoved;
                // v1.4.1 — THE maximized/fullscreen fix. StateChanged was never
                // hooked: entering maximize or app-fullscreen (WindowStyle.None +
                // Maximized) fired SizeChanged only sometimes (a style-only swap
                // keeps the outer size — no event), a mid-transition overlay sync
                // could fall to the DIP-based legacy path, and the popup ended
                // stale/misplaced: pointer events over the video went straight to
                // the mpv child HWND (airspace), the auto-hidden controls could
                // NEVER be re-shown by mouse, and the mpv surface kept a stale
                // rect (the field-reported left-band + invisible-controls state).
                // The re-sync now runs AFTER each transition settles, and the
                // video surface re-asserts its physical bounds alongside it.
                win.StateChanged += OnOverlayWindowStateChanged;
            }
            // v1.4.0: DPI changes — an open popup suppresses WM_DPICHANGED
            // (WPF marks it handled when IsOpen), so watch the window's own
            // HwndSource and re-sync explicitly.
            try
            {
                if (win != null)
                {
                    var hwndSource = (HwndSource)PresentationSource.FromVisual(win);
                    if (hwndSource != null)
                    {
                        _overlayHwndSource = hwndSource;
                        hwndSource.DpiChanged += OnOverlayDpiChanged;
                    }
                }
            }
            catch { /* never block the overlay on hook failure */ }
            OverlayPopup.IsOpen = true;
            AppLog.I("UI", "player overlay layer active — chrome renders above the mpv surface (airspace fix)");
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "overlay layer build failed", ex);
        }
    }

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;

    // v1.4.0 review: stored hooks so teardown can detach them (the MainWindow
    // outlives every PlayerView — anonymous lambdas would leak views).
    private Window? _overlayWindow;
    private HwndSource? _overlayHwndSource;
    private void OnOverlayWindowMoved(object? sender, EventArgs e) => SyncOverlaySize();
    private void OnOverlayDpiChanged(object? sender, HwndDpiChangedEventArgs e)
    {
        SyncOverlaySize();
        // the mpv surface must re-assert its physical rect at the new DPI too
        try { VideoPanel.SyncBoundsToLayout(); } catch { }
    }

    /// <summary>v1.4.1 — maximize / app-fullscreen / restore transitions:
    /// re-run the physical overlay sync AND the mpv-surface bounds re-assert
    /// once the transition has settled, then make the controls reachable
    /// again (visible + the hide timer re-armed) so the state can never end
    /// with a dead, mouse-invisible chrome layer.</summary>
    private void OnOverlayWindowStateChanged(object? sender, EventArgs e)
    {
        if (_torn) return;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                SyncOverlaySize();
                VideoPanel.SyncBoundsToLayout();
                ShowControls();
            }
            catch { /* never throw from a state hook */ }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private void SyncOverlaySize()
    {
        // v1.4.0 review: a torn-down view must never re-sync (its handlers are
        // also detached at teardown, but the guard is belt-and-braces).
        if (_torn) return;
        // ── v1.4.0 THE OVERLAY DPI FIX ─────────────────────────────────────
        // The Popup is its OWN top-level window with its OWN DPI scale
        // (dotnet/wpf #8091 / #9420: the popup HWND's DPI is derived from the
        // monitor of the placement target's top-left at creation and is never
        // refreshed while open). v1.3.1 sized OverlayRoot in the MAIN WINDOW's
        // DIPs — whenever the two scales differ (125/130% display scale), the
        // popup covered only ~96/popupScale of the window: the reported
        // ~200 px black band at the bottom with the control row's lower half
        // CLIPPED OFF (screenshot: seek row at 832 of 1035, buttons invisible,
        // dead black to the taskbar).
        //
        // The fix does ALL covering math in PHYSICAL pixels (per the field-
        // proven pattern from the WPF issues):
        //   1. desired physical rect = the hosting window's client rect in
        //      screen coordinates (GetClientRect + ClientToScreen);
        //   2. the popup's OWN device scale = its HwndSource's
        //      CompositionTarget.TransformToDevice (read live — the HWND is
        //      recreated per open);
        //   3. OverlayRoot.Width/Height = physicalSize / popupScale (DIPs in
        //      the POPUP's coordinate space — so WPF's own auto-size converges
        //      on exactly the desired physical rect);
        //   4. SetWindowPos the popup HWND to the exact physical rect as the
        //      belt-and-braces ground truth (position AND size).
        // Re-runs on: popup open, root size change, window move/resize, and
        // DPI change (the popup can't adapt live — we recompute against its
        // CURRENT scale, which still yields exact coverage).
        try
        {
            if (!OverlayPopup.IsOpen)
            {
                // pre-open: seed from the main-window DIPs (the popup HWND and
                // its real scale don't exist yet; SyncOverlaySize re-runs from
                // the Opened hook with ground truth)
                LegacySyncOverlaySize();
                return;
            }
            var src = PresentationSource.FromVisual(OverlayRoot) as HwndSource;
            if (src is null || src.CompositionTarget is null)
            {
                LegacySyncOverlaySize();
                return;
            }

            // 1. desired physical rect: the hosting window's client area
            var win = Window.GetWindow(this);
            var hwndMain = win != null ? new WindowInteropHelper(win).Handle : IntPtr.Zero;
            int px = 0, py = 0, pw = 0, ph = 0;
            RECT rc;
            var pt = new POINT { X = 0, Y = 0 };
            if (hwndMain != IntPtr.Zero && GetClientRect(hwndMain, out rc) && ClientToScreen(hwndMain, ref pt))
            {
                px = pt.X; py = pt.Y;
                pw = rc.Right - rc.Left;
                ph = rc.Bottom - rc.Top;
            }
            if (pw <= 0 || ph <= 0)
            {
                // no window handle yet — fall back to RootGrid bounds in device px
                var tlDevice = RootGrid.PointToScreen(new Point(0, 0));
                var rootSrc = PresentationSource.FromVisual(RootGrid);
                var m = rootSrc?.CompositionTarget?.TransformToDevice ?? Matrix.Multiply(Matrix.Identity, Matrix.Identity);
                pw = (int)Math.Round(RootGrid.ActualWidth * m.M11);
                ph = (int)Math.Round(RootGrid.ActualHeight * m.M22);
                px = (int)Math.Round(tlDevice.X);
                py = (int)Math.Round(tlDevice.Y);
            }
            if (pw <= 0 || ph <= 0) { LegacySyncOverlaySize(); return; }

            // 2. the popup's OWN live device scale
            var ps = src.CompositionTarget.TransformToDevice;
            var popupScale = Math.Max(0.05, Math.Min(8.0, (ps.M11 + ps.M22) / 2.0));

            // 3. content DIPs in the POPUP's coordinate space
            var wantW = pw / popupScale;
            var wantH = ph / popupScale;
            if (Math.Abs(OverlayRoot.Width - wantW) > 0.5) OverlayRoot.Width = wantW;
            if (Math.Abs(OverlayRoot.Height - wantH) > 0.5) OverlayRoot.Height = wantH;
            OverlayRoot.UpdateLayout();

            // 4. exact physical cover — position AND size ground truth
            SetWindowPos(src.Handle, IntPtr.Zero, px, py, pw, ph, SWP_NOACTIVATE | SWP_NOZORDER);
        }
        catch (Exception ex)
        {
            AppLog.W("UI", "overlay size sync failed (legacy path): " + ex.Message);
            LegacySyncOverlaySize();
        }
    }

    /// <summary>The pre-v1.4.0 behaviour — main-window DIP copy + nudge. Only
    /// used before the popup opens or if the physical sync path fails.</summary>
    private void LegacySyncOverlaySize()
    {
        // Popup children are not auto-constrained by the placement target —
        // carry the size explicitly.
        if (RootGrid.ActualWidth > 0) OverlayRoot.Width = RootGrid.ActualWidth;
        if (RootGrid.ActualHeight > 0) OverlayRoot.Height = RootGrid.ActualHeight;
        NudgeOverlay();
    }

    private void NudgeOverlay()
    {
        try
        {
            OverlayPopup.HorizontalOffset += 0.01;
            OverlayPopup.HorizontalOffset -= 0.01;
        }
        catch { }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Ui.Async(TeardownAsync, "player unloaded");
    }

    /// <summary>
    /// Synchronous best-effort teardown for App.Exit (the async path can lose
    /// the race with the dispatcher shutting down). Idempotent; safe when the
    /// async teardown already ran or runs later (the _torn guard arbitrates).
    /// </summary>
    internal static void TeardownNow()
    {
        try
        {
            var view = Current;
            if (view is null) return;
            view.StopTimers();
            view.DetachOverlayHooks();
            try { view.OverlayPopup.IsOpen = false; } catch { }
            var ctrl = view._ctrl;
            if (ctrl is not null && !view._syncTorn)
            {
                view._syncTorn = true;
                try { ctrl.Dispose(); }
                catch (Exception ex) { AppLog.E("UI", "sync controller dispose failed", ex); }
            }
        }
        catch { /* exit path — never throw */ }
    }

    private bool _syncTorn;
    private Titan.UI.WebViewPlayerView? _webView;

    private void StopTimers()
    {
        try
        {
            _uiTick.Stop();
            _subTick.Stop();
            _cueTick.Stop();
            _hideTimer.Stop();
            _upNextTick.Stop();
            _toastTimer.Stop();
        }
        catch { }
    }

    /// <summary>v1.4.0 review: detach the window-level overlay hooks — the
    /// MainWindow outlives every PlayerView; anonymous handlers would leak
    /// each played title's visual tree onto the window's event lists.</summary>
    private void DetachOverlayHooks()
    {
        try
        {
            if (_overlayWindow is { } w)
            {
                w.LocationChanged -= OnOverlayWindowMoved;
                w.SizeChanged -= OnOverlayWindowMoved;
                w.StateChanged -= OnOverlayWindowStateChanged;
            }
            if (_overlayHwndSource is { } hs)
            {
                hs.DpiChanged -= OnOverlayDpiChanged;
            }
        }
        catch { /* best-effort at teardown */ }
        _overlayWindow = null;
        _overlayHwndSource = null;
    }

    private async Task TeardownAsync()
    {
        if (_torn) return;
        _torn = true;
        StopTimers();
        DetachOverlayHooks();
        try { OverlayPopup.IsOpen = false; } catch { }

        if (Current == this) Current = null;

        // close the WebView2 fallback control (its browser process outlives the
        // view otherwise) and drop it from the host
        try
        {
            if (_webView is not null)
            {
                _webView.CloseControl();
                WebHost.Children.Remove(_webView);
                _webView = null;
            }
        }
        catch (Exception ex) { AppLog.W("UI", "webview fallback close failed: " + ex.Message); }

        var ctrl = _ctrl;
        if (ctrl is not null)
        {
            try
            {
                if (ctrl is IAsyncDisposable ad) await ad.DisposeAsync().ConfigureAwait(true);
                else ctrl.Dispose();
            }
            catch (Exception ex) { AppLog.E("UI", "controller dispose failed", ex); }
            _ctrl = null;
        }
        AppLog.I("UI", "player torn down");
    }

    private void BackOut() => Ui.Async(async () =>
    {
        await TeardownAsync();
        Services.Navigation.Back();
    }, "player back (esc)");
}
