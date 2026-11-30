using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Titan.Util;

namespace Titan;

public partial class MainWindow : Window
{
    private bool _fullscreen;
    private WindowState _preFullscreenState = WindowState.Maximized;
    private WindowStyle _preFullscreenStyle = WindowStyle.SingleBorderWindow;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Services.Navigation.Host = NavigationHost;
        Services.Navigation.Navigate(new Views.HomeView(), null);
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
