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

    // v1.4.1 — the surface ground-truth re-assert (see SyncBoundsToLayout).
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOOWNERZORDER = 0x0200;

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
            // v1.4.1: the size must be PHYSICAL pixels — CreateWindowEx takes
            // device units, ActualWidth/Height are WPF DIPs (the "sized in
            // logical units" class of bug: at 130% scale a DIP-sized child
            // covers only 77% of the slot; the exposed remainder paints the
            // class brush black — the field-reported bottom band).
            var (w, h) = PhysicalSize();
            _hwnd = CreateWindowEx(
                0, ClassName, "",
                WS_CHILD | WS_VISIBLE,
                0, 0, w, h,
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
                var (w, h) = PhysicalSize();
                _hwnd = CreateWindowEx(
                    0, "STATIC", "",
                    WS_CHILD | WS_VISIBLE,
                    0, 0, w, h,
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

    /// <summary>The element's size in PHYSICAL pixels (DIPs × the current device
    /// transform). Falls back to 320×240 before the first measure/arrange.</summary>
    private (int w, int h) PhysicalSize()
    {
        double m11 = 1.0, m22 = 1.0;
        try
        {
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget != null)
            {
                var m = src.CompositionTarget.TransformToDevice;
                if (m.M11 > 0) m11 = m.M11;
                if (m.M22 > 0) m22 = m.M22;
            }
        }
        catch { }
        var w = (int)Math.Round(Math.Max(1, ActualWidth) * m11);
        var h = (int)Math.Round(Math.Max(1, ActualHeight) * m22);
        if (w < 1 || h < 1) { w = 320; h = 240; }
        return (w, h);
    }

    /// <summary>v1.4.1 — the surface GROUND-TRUTH re-assert. WPF's HwndHost
    /// layout normally repositions the hosted child, but state transitions
    /// (maximize / app-fullscreen / restore, DPI changes, mid-transition
    /// layout races) can leave the child HWND at a stale rect — and mpv's own
    /// grandchild (the ACTUAL video surface, a WS_CHILD of this HWND) re-syncs
    /// only via its EVENT_OBJECT_LOCATIONCHANGE hook on THIS window. An explicit
    /// SetWindowPos to the element's current physical rect both fixes the rect
    /// deterministically AND fires that event, so the video re-covers its
    /// parent. Callers: SizeChanged (auto, below) and PlayerView on every
    /// Window.StateChanged / DpiChanged. Also re-covers any existing grandchild
    /// directly (mpv's window) — belt and braces if the hook path is dead.</summary>
    public void SyncBoundsToLayout()
    {
        var hwnd = _hwnd;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var win = Window.GetWindow(this);
            if (win == null) return;
            Point rel; // element origin in the window's DIP space
            try { rel = TransformToAncestor(win).Transform(new Point(0, 0)); }
            catch { rel = new Point(0, 0); } // detached mid-teardown — skip
            double m11 = 1.0, m22 = 1.0;
            try
            {
                var src = PresentationSource.FromVisual(win) ?? PresentationSource.FromVisual(this);
                if (src?.CompositionTarget?.TransformToDevice is { } m)
                {
                    if (m.M11 > 0) m11 = m.M11;
                    if (m.M22 > 0) m22 = m.M22;
                }
            }
            catch { }
            var x = (int)Math.Round(rel.X * m11);
            var y = (int)Math.Round(rel.Y * m22);
            var w = (int)Math.Round(Math.Max(1, ActualWidth) * m11);
            var h = (int)Math.Round(Math.Max(1, ActualHeight) * m22);
            if (w < 1 || h < 1) return;
            SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER);
            // mpv's own child window (class "mpv") must cover this HWND fully —
            // resize it directly if present (idempotent with mpv's own hook).
            try
            {
                var child = FindWindowExW(hwnd, IntPtr.Zero, null, null);
                while (child != IntPtr.Zero)
                {
                    SetWindowPos(child, IntPtr.Zero, 0, 0, w, h, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOOWNERZORDER);
                    child = FindWindowExW(hwnd, child, null, null);
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            AppLog.W("UI", "MpvPanel bounds sync failed: " + ex.Message);
        }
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

    static MpvPanel()
    {
        // v1.4.1: element-level size changes re-assert the HWND's physical rect.
        // WPF's HwndHost layout covers the common path; this closes the gap
        // when layout-only transitions (maximize/restore/DPI) re-measure the
        // element without re-parenting, and fires mpv's parent-tracking event.
        EventManager.RegisterClassHandler(typeof(MpvPanel), SizeChangedEvent,
            new SizeChangedEventHandler((s, _) => (s as MpvPanel)?.SyncBoundsToLayout()));
    }
}
