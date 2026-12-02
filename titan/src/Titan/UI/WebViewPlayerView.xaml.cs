using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Titan.Providers;
using Titan.Util;

namespace Titan.UI;

/// <summary>
/// WebViewPlayerView — the last-resort VISIBLE provider player (port of
/// ui/WebViewPlayerScreen.kt, spec section 4.7): run the provider's own player inside a
/// visible WebView2. Popups are blocked, cross-origin navigation is blocked, the video is
/// stretched to fill by the verbatim section 4.7 chrome inject, and the immersive loader
/// stays up until ~900 ms after NavigationCompleted (the player mounts its video right
/// after the DOM is ready), then fades out.
///
/// On top of the Android screen (which injects nothing but the chrome), the Android
/// harvest hook + the WebView2 shim are injected at document start so PlayerController can
/// watch for a verifiable manifest and upgrade to native playback: <see cref="SubtitleCaptured"/>,
/// <see cref="CandidateCaptured"/> and <see cref="Probe4kDetected"/> (the Android had no
/// such upgrade — the events are raised and logged until a consumer wires them).
/// <see cref="FullscreenChanged"/> lets the host window switch to borderless-maximize
/// when the page toggles HTML5 fullscreen.
/// </summary>
public partial class WebViewPlayerView : UserControl
{
    private const string Tag = "WebViewPlayer";

    /// <summary>The provider embed page to load (set by the hosting PlayerView).</summary>
    public static readonly DependencyProperty EmbedUrlProperty = DependencyProperty.Register(
        nameof(EmbedUrl), typeof(string), typeof(WebViewPlayerView),
        new PropertyMetadata(string.Empty, OnEmbedUrlChanged));

    /// <summary>
    /// Preferred subtitle language — seeds the page's stored language through the hook
    /// (set BEFORE <see cref="EmbedUrl"/>; the document-start inject bakes it in).
    /// </summary>
    public static readonly DependencyProperty PrefLangProperty = DependencyProperty.Register(
        nameof(PrefLang), typeof(string), typeof(WebViewPlayerView),
        new PropertyMetadata("en"));

    public string EmbedUrl
    {
        get => (string)GetValue(EmbedUrlProperty);
        set => SetValue(EmbedUrlProperty, value);
    }

    public string PrefLang
    {
        get => (string)GetValue(PrefLangProperty);
        set => SetValue(PrefLangProperty, value);
    }

    /// <summary>A subtitle file the page itself downloaded — (url, body). The native upgrade path.</summary>
    public event Action<string, string>? SubtitleCaptured;

    /// <summary>A stream manifest candidate appeared in the page's network layer. The native upgrade path.</summary>
    public event Action? CandidateCaptured;

    /// <summary>The mapple probe confirmed a 4K (height ≥ 2000) source. The native upgrade path.</summary>
    public event Action? Probe4kDetected;

    /// <summary>Raised when the page enters/leaves HTML5 fullscreen — the host window should
    /// switch to borderless maximize (MainWindow listens).</summary>
    public event Action<bool>? FullscreenChanged;

    private string _pageHost = "";
    private bool _coreReady;
    private string _pendingUrl = "";

    public WebViewPlayerView()
    {
        InitializeComponent();
        // The loader overlay follows the app-wide interface zoom (Popup-free,
        // plain child of the view — unlike flyouts it inherits the root scale
        // only if registered; register it here for parity with other views).
        UiScale.Apply((Grid)Content);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // navigation
    // ─────────────────────────────────────────────────────────────────────────────

    private static void OnEmbedUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WebViewPlayerView view)
        {
            view.OnEmbedUrlChanged((string?)e.NewValue ?? "");
        }
    }

    private void OnEmbedUrlChanged(string url)
    {
        _pageHost = TryHost(url);
        _pendingUrl = url;
        if (!string.IsNullOrEmpty(url) && IsLoaded)
        {
            _ = NavigateAsync(url);
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_pendingUrl))
        {
            _ = NavigateAsync(_pendingUrl);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Halt the site's autoplay first (audio stops with the page).
        try
        {
            var core = Web.CoreWebView2;
            try { core?.Stop(); } catch (Exception) { }
            try { core?.Navigate("about:blank"); } catch (Exception) { }
        }
        catch (Exception) { /* teardown */ }
    }

    /// <summary>
    /// Halt the fallback page without disposing the control (the WPF WebView2
    /// control of SDK 1.0.4370.26 exposes no Close/Dispose — the browser process
    /// is owned by the shared environment and lives with the app; navigating to
    /// about:blank stops the site's playback/audio and drops its renderer work).
    /// The one-instance-per-PlayerView reuse in the host view is what bounds the
    /// renderer lifetime.
    /// </summary>
    public void CloseControl()
    {
        try
        {
            var core = Web.CoreWebView2;
            try { core?.Stop(); } catch (Exception) { }
            try { core?.Navigate("about:blank"); } catch (Exception) { }
        }
        catch (Exception ex)
        {
            AppLog.W(Tag, "webview halt: " + ex.Message);
        }
    }

    private async Task NavigateAsync(string url)
    {
        ShowLoader();
        try
        {
            var core = await EnsureCoreAsync();
            if (core is null) return;
            core.Navigate(url);
        }
        catch (Exception t)
        {
            AppLog.E(Tag, $"navigation failed: {t.Message}");
        }
    }

    /// <summary>One-time WebView2 wiring: shared environment, UA, autoplay args (in the
    /// environment options), the document-start hook + shim, popup / cross-origin
    /// blocking, fullscreen and upgrade-path events.</summary>
    private async Task<CoreWebView2?> EnsureCoreAsync()
    {
        if (_coreReady)
        {
            return Web.CoreWebView2;
        }

        var env = await HookJs.GetSharedEnvironmentAsync();
        await Web.EnsureCoreWebView2Async(env);
        var core = Web.CoreWebView2;
        if (core is null)
        {
            AppLog.E(Tag, "CoreWebView2 unavailable");
            return null;
        }

        // settings port (Kotlin WebViewPlayerScreen): JS + DOM storage are defaults,
        // autoplay via the browser arguments; dev tools off
        core.Settings.UserAgent = HookJs.ChromeUserAgent;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsWebMessageEnabled = true;

        // Kotlin shouldOverrideUrlLoading: block cross-origin navigations (popunders)
        core.NavigationStarting += OnNavigationStarting;
        // Kotlin onCreateWindow → false: block window.open popunders
        core.NewWindowRequested += OnNewWindowRequested;
        // onPageFinished: the section 4.7 chrome inject + the immersive loader fade
        core.NavigationCompleted += OnNavigationCompleted;
        // the __loltube bridge (via the WebView2 shim) — the upgrade-path events
        core.WebMessageReceived += OnWebMessageReceived;
        // HTML5 fullscreen (the sites' own fullscreen button)
        core.ContainsFullScreenElementChanged += OnContainsFullScreenElementChanged;
        // renderer/browser crash visibility (recovery = fresh navigation on user retry)
        core.ProcessFailed += OnProcessFailed;

        // document-start injection: the Android hook + the WebView2 shim (the Android
        // visible player injects only the chrome — the hook is the Titan upgrade path)
        await core.AddScriptToExecuteOnDocumentCreatedAsync(HookJs.BuildCode(PrefLang));

        _coreReady = true;
        return core;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // WebView2 events
    // ─────────────────────────────────────────────────────────────────────────────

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
        var core = Web.CoreWebView2;
        if (core is null) return;
        // section 4.7 verbatim: black full-bleed page, video object-fit:fill + autoplay
        try { await core.ExecuteScriptAsync(HookJs.PlayerChromeJs); }
        catch (Exception t)
        {
            AppLog.W(Tag, $"chrome inject failed: {t.Message}");
        }
        // keep the immersive loader up a short beat past page-finished — the player
        // still mounts its video right after the DOM is ready (the Kotlin postDelayed 900)
        await Task.Delay(900);
        HideLoader();
    }

    private void OnContainsFullScreenElementChanged(object? sender, object e)
    {
        var core = Web.CoreWebView2;
        if (core is not null)
        {
            FullscreenChanged?.Invoke(core.ContainsFullScreenElement);
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        // A renderer crash shows as a permanent black page after the loader —
        // log it loudly; a fresh navigation (user retry) recreates the renderer.
        try
        {
            AppLog.E(Tag, $"WebView2 process failed ({e.ProcessFailedKind}) — renderer will be recreated on retry");
        }
        catch { }
    }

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
            case "onSiteSubtitle" when a.Count >= 2:
                AppLog.I(Tag, $"site subtitle captured ({(a[1] ?? "").Length}b) — native upgrade path");
                SubtitleCaptured?.Invoke(a[0] ?? "", a[1] ?? "");
                break;
            case "onCandidate" when a.Count >= 2:
                var kind = a[1] ?? "";
                if (kind != "fragment")
                {
                    AppLog.I(Tag, $"stream candidate captured [{kind}] — native upgrade path");
                    CandidateCaptured?.Invoke();
                }
                break;
            case "onMappleSource" when a.Count >= 3:
                if (int.TryParse(a[1] ?? "", out var h) && h >= 2000)
                {
                    AppLog.I(Tag, $"4K source ({a[0]}) detected by the probe — native upgrade path");
                    Probe4kDetected?.Invoke();
                }
                break;
            default:
                // onState / onSiteSubListing / onMappleProbeDone — harvest-side concerns
                break;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // the immersive loader
    // ─────────────────────────────────────────────────────────────────────────────

    private void ShowLoader()
    {
        LoaderOverlay.BeginAnimation(OpacityProperty, null); // cancel any running fade-out
        LoaderOverlay.Opacity = 1;
        LoaderOverlay.Visibility = Visibility.Visible;
    }

    private void HideLoader()
    {
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        fade.Completed += (_, _) => LoaderOverlay.Visibility = Visibility.Collapsed;
        LoaderOverlay.BeginAnimation(OpacityProperty, fade);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // plumbing
    // ─────────────────────────────────────────────────────────────────────────────

    private static string TryHost(string url)
    {
        try { return new Uri(url).Host; }
        catch (Exception) { return ""; }
    }
}
