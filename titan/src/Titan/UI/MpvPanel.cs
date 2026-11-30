using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Titan.Util;

namespace Titan.UI;

/// <summary>
/// Hosts a child HWND that mpv.exe reparents onto (--wid). Standard chrome
/// free video surface: CreateWindowEx child window with a black background
/// brush, sized by HwndHost layout. MpvHost.Attach(WindowHandle) glues the
/// player to it.
/// </summary>
public class MpvPanel : HwndHost
{
    private const string ClassName = "TitanMpvPanel";
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;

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
    private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", SetLastError = true)]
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
            _hwnd = CreateWindowEx(
                0, ClassName, "",
                WS_CHILD | WS_VISIBLE,
                0, 0, (int)ActualWidth > 0 ? (int)ActualWidth : 320, (int)ActualHeight > 0 ? (int)ActualHeight : 240,
                parentOverride.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
                AppLog.E("UI", "MpvPanel CreateWindowEx failed: " + Marshal.GetLastWin32Error());
        }
        catch (Exception ex)
        {
            AppLog.E("UI", "MpvPanel build failed", ex);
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
            hInstance = Marshal.GetHINSTANCE(typeof(MpvPanel).Module),
            hbrBackground = GetStockObject(4), // BLACK_BRUSH
            lpszClassName = ClassName,
        };
        RegisterClassW(ref wc);
        _classRegistered = true;
    }

    private static IntPtr DefWndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProc(hWnd, msg, wParam, lParam);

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
