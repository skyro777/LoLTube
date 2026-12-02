using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Titan.Data;

namespace Titan.Util;

/// <summary>
/// Resolution + DPI adaptive interface scale ("fit to this PC").
///
/// The Android app targeted a TV across the room; a desktop monitor at arm's
/// length needs bigger chrome. WPF renders 1 dip = 1 physical px at 100%
/// scaling, so a 1920x1080/100% desktop renders the design at true pixel
/// scale — which reads small. This system applies a global zoom.
///
/// Resolution of the scale:
///   · S.UiScalePct == 0  → AUTO: tiered by the work-area height (in dips)
///     of the monitor the window is on (Win32 MonitorFromWindow +
///     GetMonitorInfoW + GetDpiForWindow — SystemParameters.WorkArea is
///     primary-monitor only and stale under PMv2, dotnet/wpf#10459):
///         h <  850 → 1.00   (small laptop panels)
///         h < 1350 → 1.25   (1080p class desktop — the reported case: reading
///                            distance demands a TV-like 25% zoom)
///         h ≥ 1350 → 1.30   (1440p/4K class desktops)
///   · S.UiScalePct 90–160 → manual override (5% steps), persisted.
///
/// Application is per-view root LayoutTransform (NEVER around the MpvPanel
/// HwndHost — child HWNDs are not transform-scaled, dotnet/wpf airspace;
/// the video surface sizes itself through its layout slot). Popup flyouts
/// are separate top-level windows, so Flyouts.Open scales its own content.
/// Recompute triggers: monitor change (LocationChanged), DPI change, and
/// settings commits. Ctrl+= / Ctrl+- / Ctrl+0 shortcuts adjust live.
/// </summary>
public static class UiScale
{
    private const double MinScale = 0.90;
    private const double MaxScale = 1.60;
    private const double Step = 0.05;

    /// <summary>Current resolved scale (1.0 until the first recompute).</summary>
    public static double Current { get; private set; } = 1.0;

    /// <summary>True when the current value came from the AUTO tiers (not a manual pct).</summary>
    public static bool IsAuto { get; private set; } = true;

    /// <summary>Raised after the scale changes; re-applies to all live roots.</summary>
    public static event Action? Changed;

    // live roots (views are cached/recreated; weak so this never leaks a view)
    private static readonly List<WeakReference> _roots = new();
    private static readonly object _gate = new();
    private static bool _computed;

    // ── Win32 (per-monitor geometry; SystemParameters.WorkArea is unreliable) ──
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    /// <summary>Shared for MpvPanel: the EXE module handle is the semantically exact
    /// WNDCLASS.hInstance (Marshal.GetHINSTANCE returns -1 for bundled modules).</summary>
    public static IntPtr ExeModuleHandle => GetModuleHandleW(null);

    // ── API ─────────────────────────────────────────────────────────────────────

    /// <summary>Register a view root to be zoomed (call once per view, right after
    /// InitializeComponent). PlayerView passes its chrome containers instead —
    /// never an ancestor of the MpvPanel.</summary>
    public static void Apply(FrameworkElement root)
    {
        if (root is null) return;
        lock (_gate)
        {
            _roots.RemoveAll(w => !w.IsAlive);
            if (_roots.All(w => w.Target != root)) _roots.Add(new WeakReference(root));
        }
        SetTransform(root);
    }

    /// <summary>Resolve the scale for the given window (AUTO tiers or the manual
    /// pct) and re-apply to all live roots when it changed. Safe off the UI
    /// thread — Changed handlers marshal themselves.</summary>
    public static void Recompute(Window? window)
    {
        double value;
        try { value = Resolve(window); }
        catch (Exception ex)
        {
            AppLog.W("UiScale", "recompute failed, keeping " + Current.ToString("0.00") + ": " + ex.Message);
            return;
        }

        if (!_computed || Math.Abs(value - Current) > 0.001)
        {
            Current = value;
            _computed = true;
            var pct = (int)Math.Round(Current * 100);
            AppLog.I("UiScale", $"interface scale → {pct}% ({(IsAuto ? "auto" : "manual")})");
            try { Changed?.Invoke(); }
            catch (Exception ex) { AppLog.E("UiScale", "changed handlers failed", ex); }
        }
        else
        {
            _computed = true;
        }
    }

    /// <summary>Manual override from settings (pct, 90–160, 5% steps).</summary>
    public static void SetManual(int pct)
    {
        pct = (int)Math.Clamp(Math.Round(pct / 5.0) * 5, 90, 160);
        IsAuto = false;
        Current = pct / 100.0;
        _computed = true;
        AppLog.I("UiScale", $"interface scale → {pct}% (manual)");
        try { Changed?.Invoke(); }
        catch (Exception ex) { AppLog.E("UiScale", "changed handlers failed", ex); }
    }

    /// <summary>Back to the AUTO tiers (window needed for the recompute).</summary>
    public static void SetAuto(Window? window) => Recompute(window);

    private static double Resolve(Window? window)
    {
        var pct = SettingsStore.Current.S.UiScalePct;
        if (pct != 0)
        {
            IsAuto = false;
            return Math.Clamp(pct / 100.0, MinScale, MaxScale);
        }
        IsAuto = true;
        return AutoFor(window);
    }

    private static double AutoFor(Window? window)
    {
        var h = WorkAreaDipHeight(window);
        var tier = h switch
        {
            < 850 => 1.00,
            < 1350 => 1.25,
            _ => 1.30,
        };
        return Snap(tier);
    }

    /// <summary>The work-area height in WPF dips of the monitor the window is on
    /// (primary-monitor fallback before the HWND exists).</summary>
    public static double WorkAreaDipHeight(Window? window)
    {
        var hwnd = window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
        double workPx = 0, dpi = 96;

        if (hwnd != IntPtr.Zero)
        {
            var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(mon, ref mi))
                {
                    workPx = Math.Max(0, mi.rcWork.Bottom - mi.rcWork.Top);
                    var d = GetDpiForWindow(hwnd);
                    if (d > 0) dpi = d;
                }
            }
        }

        if (workPx <= 0)
        {
            // No HWND yet (view built during startup) — primary screen estimate.
            workPx = SystemParameters.PrimaryScreenHeight * 0.94; // rough taskbar allowance
            dpi = 96;
        }
        return workPx * 96.0 / dpi;
    }

    private static double Snap(double v) => Math.Round(v / Step) * Step;

    internal static void SetTransform(FrameworkElement el)
    {
        var s = Current;
        if (Math.Abs(s - 1.0) < 0.001)
        {
            if (el.LayoutTransform is ScaleTransform or null) el.LayoutTransform = null;
            return;
        }
        if (el.LayoutTransform is ScaleTransform st)
        {
            st.ScaleX = s;
            st.ScaleY = s;
        }
        else
        {
            el.LayoutTransform = new ScaleTransform(s, s);
        }
    }

    /// <summary>Re-apply the current scale to every live registered root.</summary>
    public static void ReapplyAll()
    {
        List<FrameworkElement> live;
        lock (_gate)
        {
            _roots.RemoveAll(w => !w.IsAlive);
            live = _roots.Select(w => w.Target as FrameworkElement).Where(e => e != null).Cast<FrameworkElement>().ToList();
        }
        foreach (var el in live)
        {
            try
            {
                if (el.Dispatcher.CheckAccess()) SetTransform(el);
                else el.Dispatcher.Invoke(() => SetTransform(el));
            }
            catch { /* view being torn down */ }
        }
    }

    // ── diagnostics text (session header: screens + RAM) ────────────────────

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lpcClipRect, MonitorEnumProc lpfnEnum, IntPtr dwData);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPage, ullAvailPage, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    /// <summary>Human screen list for the session header, e.g.
    /// "1920x1080 + 2560x1440" (all monitors, bounds).</summary>
    public static string ScreenInfoText()
    {
        var parts = new List<string>();
        try
        {
            var capture = parts;
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                (IntPtr hMonitor, IntPtr hdc, ref RECT rc, IntPtr data) => MonitorEnumOne(hMonitor, capture, ref rc, data),
                IntPtr.Zero);
        }
        catch { }
        if (parts.Count == 0)
            return $"{(int)SystemParameters.PrimaryScreenWidth}x{(int)SystemParameters.PrimaryScreenHeight}*";
        return string.Join(" + ", parts);
    }

    private static bool MonitorEnumOne(IntPtr mon, List<string> capture, ref RECT rc, IntPtr data)
    {
        try
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(mon, ref mi))
            {
                var w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                var h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                capture.Add($"{w}x{h}{(mi.dwFlags != 0 ? "*" : "")}"); // * = primary
            }
        }
        catch { }
        return true;
    }

    /// <summary>Total physical RAM in MB (session header).</summary>
    public static long TotalRamMb()
    {
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref ms) ? (long)(ms.ullTotalPhys / (1024 * 1024)) : 0;
        }
        catch { return 0; }
    }
}
