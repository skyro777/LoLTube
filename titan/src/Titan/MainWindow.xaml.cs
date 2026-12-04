using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using Titan.Data;
using Titan.Util;

namespace Titan;

public partial class MainWindow : Window
{
    private bool _fullscreen;
    private WindowState _preFullscreenState = WindowState.Maximized;
    private WindowStyle _preFullscreenStyle = WindowStyle.SingleBorderWindow;

    // interface-scale recompute pacing (monitor move / DPI change is bursty)
    private readonly System.Windows.Threading.DispatcherTimer _scaleTick =
        new() { Interval = TimeSpan.FromMilliseconds(300) };

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        // small panels (768p laptops, unusual folds) must still fit the window
        MinWidth = 1024;
        MinHeight = 620;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Services.Navigation.Host = NavigationHost;

        // v1.4.1 — SELF-TEST hook (CI Windows-runner loop, AIReadThis.txt):
        // TITAN_TEST_MEDIA=<url> jumps straight into the player with that URL
        // (the provider resolver is bypassed inside PlayerController) so the
        // WHOLE playback pipeline — buffer engine, mpv spawn/IPC, video
        // surface, overlay chrome — is exercised and screenshotted headlessly.
        var testMedia = Environment.GetEnvironmentVariable("TITAN_TEST_MEDIA");
        if (!string.IsNullOrWhiteSpace(testMedia) && Uri.TryCreate(testMedia, UriKind.Absolute, out _))
        {
            AppLog.I("UI", "SELF-TEST launch — navigating straight to the player (TITAN_TEST_MEDIA is set)");
            Services.Navigation.Navigate(new Views.PlayerView(), new ViewModels.PlayerLaunch
            {
                Details = new MediaDetails
                {
                    ImdbId = "selftest",
                    TmdbId = "",
                    Kind = MediaKind.Movie,
                    Name = "Self-Test Stream",
                    Description = "TITAN_TEST_MEDIA playback verification.",
                },
                Season = -1,
                Episode = -1,
            });
        }
        else
        {
            Services.Navigation.Navigate(new Views.HomeView(), null);
        }

        // resolution/DPI adaptation — recompute when the window lands on a
        // different monitor (LocationChanged) or the DPI changes (HwndSource)
        _scaleTick.Tick += (_, _) =>
        {
            _scaleTick.Stop();
            UiScale.Recompute(this);
        };
        LocationChanged += (_, _) =>
        {
            if (!_scaleTick.IsEnabled) _scaleTick.Start();
        };
        try
        {
            if (PresentationSource.FromVisual(this) is HwndSource src)
                src.DpiChanged += (_, _) =>
                {
                    if (!_scaleTick.IsEnabled) _scaleTick.Start();
                };
        }
        catch (Exception ex) { AppLog.W("UI", "dpi hook failed: " + ex.Message); }
    }

    /// <summary>Browser-style live zoom (Ctrl+= bigger, Ctrl+- smaller, Ctrl+0 auto).</summary>
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var pct = SettingsStore.Current.S.UiScalePct;
            var current = pct != 0 ? pct : (int)Math.Round(UiScale.Current * 100);
            switch (e.Key)
            {
                case Key.OemPlus:
                case Key.Add:
                    SetUiScale(Math.Min(160, current + 5));
                    e.Handled = true;
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    SetUiScale(Math.Max(90, current - 5));
                    e.Handled = true;
                    return;
                case Key.D0:
                    // Ctrl+0 — back to Auto (resolution-adaptive)
                    SettingsStore.Current.S.UiScalePct = 0;
                    SettingsStore.Current.Save();
                    UiScale.SetAuto(this);
                    AppLog.I("UI", "ui scale reset to auto");
                    e.Handled = true;
                    return;
            }
        }
    }

    private void SetUiScale(int pct)
    {
        SettingsStore.Current.S.UiScalePct = pct;
        SettingsStore.Current.Save();
        UiScale.SetManual(pct);
        AppLog.I("UI", $"ui scale → {pct}%");
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        DwmHelper.ApplyDarkChrome(this);
    }

    /// <summary>Fullscreen toggle used by PlayerView (F key / double-click).</summary>
    public void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _fullscreen = true;
            _preFullscreenState = WindowState;
            _preFullscreenStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            _fullscreen = false;
            WindowStyle = _preFullscreenStyle;
            ResizeMode = ResizeMode.CanResize;
            WindowState = _preFullscreenState;
        }
        DwmHelper.ApplyDarkChrome(this);
    }

    /// <summary>True while the window is in app-managed fullscreen.</summary>
    public bool IsFullscreen => _fullscreen;
}

/// <summary>
/// Dark title bar via DwmSetWindowAttribute — DWMWA_USE_IMMERSIVE_DARK_MODE(20,
/// falling back to 19 for 1809), caption + border colors (#0A0B14).
/// Guarded for Windows 10 1809+; every call wrapped — never throws.
/// </summary>
internal static class DwmHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_ALT = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    [DllImport("dwmapi.dll", PreserveSig = false)]
    private static extern void DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyDarkChrome(Window window)
    {
        try
        {
            var major = Environment.OSVersion.Version.Major;
            var build = Environment.OSVersion.Version.Build;
            if (major < 10 || build < 17763) return; // needs Win10 1809+

            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            var one = 1;
            TrySet(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref one);
            TrySet(handle, DWMWA_USE_IMMERSIVE_DARK_MODE_ALT, ref one);

            // COLORREF is 0x00BBGGRR: #0A0B14 → 0x00140B0A
            var caption = unchecked((int)0x00140B0A);
            TrySet(handle, DWMWA_CAPTION_COLOR, ref caption);
            TrySet(handle, DWMWA_BORDER_COLOR, ref caption);

            // #E9EAF6 → 0x00F6EAE9
            var text = unchecked((int)0x00F6EAE9);
            TrySet(handle, DWMWA_TEXT_COLOR, ref text);
        }
        catch (Exception ex)
        {
            AppLog.W("UI", "DWM dark chrome not applied: " + ex.Message);
        }
    }

    private static void TrySet(IntPtr handle, int attribute, ref int value)
    {
        try
        {
            DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        }
        catch
        {
            // Attribute unsupported on this OS build — ignore silently.
        }
    }
}
