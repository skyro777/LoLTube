using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Titan.UI;

/// <summary>
/// Fx — the tactile micro-interaction kit (immersive-response pass).
///
/// One consistent "feel" applied to every clickable surface in Titan:
///   · PRESS   — the element squashes to ~0.96 within 70 ms; releasing springs
///     back with a BackEase overshoot (Amplitude 1.4, ~260 ms) so the click
///     is FELT, not just seen.
///   · HOVER   — gentle lift to ~1.03–1.06 with a fast ease-out.
///   · STAGGER — fade + 12 px rise, one card at a time (25 ms apart), for
///     grids and search results appearing.
///   · SLIDE/FADE — panel entrances (flyouts, up-next, failed cards).
///
/// Everything animates RenderTransform/Opacity only (render-thread composited,
/// zero layout passes — the docs-verified rule), and every animation is
/// interruptible-safe: a new BeginAnimation hands off from the current value.
/// </summary>
internal static class Fx
{
    private static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly IEasingFunction Spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 1.4 };

    /// <summary>Ensure the element has a ScaleTransform child in its RenderTransform.</summary>
    private static ScaleTransform EnsureScale(FrameworkElement el)
    {
        if (el.RenderTransform is ScaleTransform s) return s;
        if (el.RenderTransform is TransformGroup g)
        {
            foreach (var t in g.Children)
                if (t is ScaleTransform s2) return s2;
            var sc = new ScaleTransform(1, 1);
            g.Children.Add(sc);
            return sc;
        }
        var fresh = new ScaleTransform(1, 1);
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = fresh;
        return fresh;
    }

    private static void AnimateScale(ScaleTransform sc, double to, int ms, IEasingFunction? ease)
    {
        var a = new DoubleAnimation(sc.ScaleX, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        sc.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        var b = new DoubleAnimation(sc.ScaleY, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        sc.BeginAnimation(ScaleTransform.ScaleYProperty, b);
    }

    /// <summary>
    /// Press feedback: squash on mouse-down, spring back on mouse-up/leave.
    /// Safe on any FrameworkElement (cards, chips, rows); multiple attach calls
    /// are ignored (attached once per element via the Tag).
    /// </summary>
    public static void Press(FrameworkElement el, double scale = 0.96, int downMs = 70, int upMs = 260)
    {
        if (el.Tag is string tag && tag.Contains("fx-press")) return;
        el.Tag = (el.Tag as string ?? "") + "fx-press";
        var sc = EnsureScale(el);
        void Down()
        {
            AnimateScale(sc, scale, downMs, null);
        }
        void Up()
        {
            AnimateScale(sc, 1.0, upMs, Spring);
        }
        el.PreviewMouseLeftButtonDown += (_, _) => Down();
        el.PreviewMouseLeftButtonUp += (_, _) => Up();
        el.MouseLeave += (_, _) => Up();
        el.LostMouseCapture += (_, _) => Up();
    }

    /// <summary>
    /// Hover lift: scale up while the pointer is over the element.
    /// Combine with <see cref="Press"/> (they share one ScaleTransform — the
    /// last gesture wins, which is exactly the desired feel).
    /// </summary>
    public static void HoverScale(FrameworkElement el, double scale = 1.04, int ms = 130)
    {
        if (el.Tag is string tag && tag.Contains("fx-hover")) return;
        el.Tag = (el.Tag as string ?? "") + "fx-hover";
        var sc = EnsureScale(el);
        el.MouseEnter += (_, _) => AnimateScale(sc, scale, ms, EaseOut);
        el.MouseLeave += (_, _) => AnimateScale(sc, 1.0, ms, EaseOut);
    }

    /// <summary>One-shot entrance: fade in + rise <paramref name="dy"/> px.</summary>
    public static void Rise(FrameworkElement el, double dy = 12, int ms = 220, int delayMs = 0)
    {
        try
        {
            if (el.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform(0, dy);
                el.RenderTransform = tt;
            }
            var rise = new DoubleAnimation(dy, 0, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = EaseOut,
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
            };
            tt.BeginAnimation(TranslateTransform.YProperty, rise);
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms))
                {
                    EasingFunction = EaseOut,
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                });
        }
        catch { /* never let a cosmetic animation break a view */ }
    }

    /// <summary>
    /// Staggered entrance for a panel's NEW children (fade + rise, ~25 ms
    /// apart, capped so huge lists stay snappy). Call AFTER adding children.
    /// </summary>
    public static void Stagger(System.Collections.IEnumerable children, int from = 0, int perMs = 25, int ms = 220)
    {
        try
        {
            var i = 0;
            foreach (var c in children)
            {
                if (c is not FrameworkElement el) { i++; continue; }
                var idx = i;
                if (idx < from) { i++; continue; }
                var delay = Math.Min(idx - from, 18) * perMs; // cap the cascade
                Rise(el, 14, ms, delay);
                i++;
            }
        }
        catch { }
    }

    /// <summary>Entrance for floating panels: fade + slide up + slight scale.</summary>
    public static void PanelIn(FrameworkElement el, int ms = 200, double dy = 14)
    {
        try
        {
            if (el.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform(0, dy);
                el.RenderTransform = tt;
            }
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(dy, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut });
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut });
        }
        catch { }
    }

    /// <summary>Crossfade a SolidColorBrush's Color (animated selection swaps).</summary>
    public static void ColorTo(Brush? brush, Color to, int ms = 160)
    {
        if (brush is not SolidColorBrush sc || sc.IsFrozen) return; // frozen → static swap
        try
        {
            sc.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(sc.Color, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut });
        }
        catch { }
    }
}
