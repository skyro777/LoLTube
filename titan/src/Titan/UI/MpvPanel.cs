using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Titan.Util;

namespace Titan.UI;

/// <summary>
/// Hosts a child HWND that mpv.exe reparents onto (--wid). Standard chrome
/// free video surface: CreateWindowEx child window with a black background
/// brush, sized by HwndHost layout. MpvHost.Attach(WindowHandle) glues the
/// player to it.
///
/// v1.0.1 — the black-screen fix: GetStockObject was imported from
/// user32.dll but it is a GDI32 export (Wingdi.h / gdi32.lib). The
/// EntryPointNotFoundException made EnsureClass throw inside
/// BuildWindowCore → the returned child handle was IntPtr.Zero →
/// HwndHost threw InvalidOperationException → WPF retried the build on
/// every layout pass (395 identical log pairs) and the video region stayed
/// empty/black. Fix: import from gdi32.dll; class registration now treats
/// ERROR_CLASS_ALREADY_EXISTS (1410) as benign, hInstance comes from
/// GetModuleHandleW(null) (Marshal.GetHINSTANCE may return -1 for
/// bundled modules), and a native failure falls back to a window of the
/// "STATIC" class before ever returning a zero handle (WPF throws on a
/// zero handle anyway — never let that path run).
/// </summary>
public class MpvPanel : HwndHost
{
    private const string ClassName = "TitanMpvPanel";
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    private IntPtr _hwnd = IntPtr.Zero;
    private static bool _classRegistered;

    /// <summary>The hosted window handle (IntPtr.Zero until built).</summary>
    public IntPtr WindowHandle => _hwnd;

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    // GetStockObject is a GDI function: Wingdi.h / Gdi32.lib / gdi32.dll —
    // never user32.dll (that DllImport mistake was the v1.0.0 black screen).
    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int i); // BLACK_BRUSH = 4

    // Rooted forever — keeps the WNDCLASS function pointer valid.
    private static readonly WndProc DefWndProcField = DefWndProc;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public int style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string? lpszClassName;
    }

    private delegate IntPtr WndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override HandleRef BuildWindowCore(HandleRef parentOverride)
    {
        try
        {
            EnsureClass();
            // A local (non-CS_GLOBALCLASS) class is keyed by (hInstance, name) —
            // CreateWindowEx MUST pass the same instance handle used at
            // RegisterClass time, or the lookup fails (ERROR_CANNOT_FIND 1407).
            _hwnd = CreateWindowEx(
                0, ClassName, "",
                WS_CHILD | WS_VISIBLE,
                0, 0, (int)ActualWidth > 0 ? (int)ActualWidth : 320, (int)ActualHeight > 0 ? (int)ActualHeight : 240,
                parentOverride.Handle, IntPtr.Zero, UiScale.ExeModuleHandle, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                AppLog.E("UI", "MpvPanel CreateWindowEx failed (" + ClassName + "): " + Marshal.GetLastWin32Error());
            }
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "MpvPanel build failed", ex);
        }

        // Last-resort fallback: a "STATIC"-class child is a valid hosted window
        // (black under our OnRender fill) so HwndHost NEVER receives a zero
        // handle — the zero-handle path is what produced the 395-fold WPF
        // retry storm + black screen in the first place.
        if (_hwnd == IntPtr.Zero)
        {
            try
            {
                _hwnd = CreateWindowEx(
                    0, "STATIC", "",
                    WS_CHILD | WS_VISIBLE,
                    0, 0, (int)ActualWidth > 0 ? (int)ActualWidth : 320, (int)ActualHeight > 0 ? (int)ActualHeight : 240,
                    parentOverride.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (_hwnd != IntPtr.Zero)
                    AppLog.W("UI", "MpvPanel fell back to a STATIC-class window (class build failed above)");
            }
            catch (Exception ex)
            {
                AppLog.E("UI", "MpvPanel STATIC fallback failed", ex);
            }
        }

        if (_hwnd == IntPtr.Zero)
        {
            // Nothing more we can do — make the failure explicit ONCE instead of
            // returning a zero handle (WPF throws on zero handles on every retry).
            throw new InvalidOperationException(
                "MpvPanel could not create the mpv child window (see Logs screen).");
        }
        return new HandleRef(this, _hwnd);
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        var wc = new WNDCLASS
        {
            style = 0,
            lpfnWndProc = DefWndProcField,
            hInstance = UiScale.ExeModuleHandle, // GetModuleHandleW(null): the EXE image — exact for a per-process class
            hbrBackground = GetStockObject(4),   // BLACK_BRUSH (stock objects need no lifetime management)
            lpszClassName = ClassName,
        };
        var atom = RegisterClassW(ref wc);
        if (atom == 0)
        {
            var err = Marshal.GetLastWin32Error();
            if (err != ERROR_CLASS_ALREADY_EXISTS) // 1410 = ours, already registered in-process → benign
            {
                AppLog.W("UI", "MpvPanel RegisterClassW failed: " + err);
                return; // BuildWindowCore falls back to the STATIC class below
            }
        }
        _classRegistered = true;
    }

    private static IntPtr DefWndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hWnd, msg, wParam, lParam);

    protected override void DestroyWindowCore(HandleRef hwndOverride)
    {
        try
        {
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            AppLog.W("UI", "MpvPanel destroy failed: " + ex.Message);
        }
    }

    protected override void OnRender(System.Windows.Media.DrawingContext dc)
    {
        // Fill parent with black until mpv paints (window class brush is black too).
        dc.DrawRectangle(System.Windows.Media.Brushes.Black, null, new Rect(0, 0, ActualWidth, ActualHeight));
        base.OnRender(dc);
    }
}
