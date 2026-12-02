using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Titan.Util;

namespace Titan.Services;

/// <summary>
/// View navigation host glue (AppNav.kt port): Navigate(view, param) with a
/// back-stack, view-cache for Home, and DIRECTIONAL fade/slide transitions —
/// the outgoing view now animates out (opposite direction) while the incoming
/// view enters, both hosted together for the ~180 ms crossfade so the motion
/// reads as one continuous move (forward: right→left; back: left→right).
/// </summary>
public static class Navigation
{
    private static Grid? _host;
    private static readonly Stack<UserControl> BackStack = new();
    private static readonly Dictionary<Type, UserControl> ViewCache = new();

    /// <summary>Fired after a view is hosted (views use it to grab focus).</summary>
    public static event Action<UserControl, object?>? Navigated;

    public static UserControl? CurrentView { get; private set; }
    public static object? LastParam { get; private set; }
    public static bool CanGoBack => BackStack.Count > 0;

    public static Grid? Host
    {
        get => _host;
        set
        {
            _host = value;
            if (_host is null) return;
            // cache is intentionally cleared only by the window closing
        }
    }

    public static void Navigate(UserControl view, object? param)
    {
        if (view is null) throw new ArgumentNullException(nameof(view));
        if (_host is null)
        {
            AppLog.W("Nav", "no host yet — navigation deferred");
            return;
        }
        if (ReferenceEquals(CurrentView, view))
        {
            // re-navigating to the live view (e.g. Home): just re-pass the param
            PassParam(view, param);
            return;
        }

        try
        {
            // Home is cached & reused; everything else is fresh per navigation.
            if (CurrentView is Views.HomeView && view is not Views.HomeView)
                BackStack.Push(CurrentView);

            if (view is Views.HomeView && ViewCache.TryGetValue(typeof(Views.HomeView), out var cached))
                view = cached;
            else if (view is Views.HomeView)
                ViewCache[typeof(Views.HomeView)] = view;

            Swap(view, forward: true);
            CurrentView = view;
            LastParam = param;
            PassParam(view, param);
            Navigated?.Invoke(view, param);
        }
        catch (Exception ex)
        {
            AppLog.E("Nav", "navigate failed for " + view.GetType().Name, ex);
        }
    }

    public static void Back()
    {
        try
        {
            if (!CanGoBack)
            {
                // Nothing behind (e.g. Settings opened from Home) → Home.
                if (CurrentView is not Views.HomeView)
                {
                    var home = ObtainHome();
                    Swap(home, forward: false);
                    CurrentView = home;
                    PassParam(home, null);
                    Navigated?.Invoke(home, null);
                }
                return;
            }
            var target = BackStack.Pop();
            Swap(target, forward: false);
            CurrentView = target;
            PassParam(target, null);
            Navigated?.Invoke(target, null);
        }
        catch (Exception ex)
        {
            AppLog.E("Nav", "back failed", ex);
        }
    }

    /// <summary>
    /// Host the next view and animate the transition: the outgoing view fades
    /// + slides toward −dir, the incoming fades + slides in from +dir. The old
    /// view stays in the host (input-disabled) until its fade completes, then
    /// it is removed — so the two overlap for one continuous motion.
    /// </summary>
    private static void Swap(UserControl next, bool forward)
    {
        var host = _host!;
        var old = CurrentView;
        var dir = forward ? 1 : -1; // forward: new enters from the right; back: from the left

        host.Children.Add(next);
        AnimateIn(next, dir);

        if (old is null || ReferenceEquals(old, next))
        {
            return; // first view, or the same instance re-hosted — nothing to fade out
        }

        // disable input on the outgoing view for the transition window
        old.IsEnabled = false;
        AnimateOut(old, -dir, onDone: () =>
        {
            try
            {
                host.Children.Remove(old);
                old.IsEnabled = true;
                // clear the transition transforms so the view is pristine if reused
                if (old.RenderTransform is TranslateTransform tt)
                {
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.X = 0;
                }
            }
            catch { /* view already gone */ }
        });
    }

    private static Views.HomeView ObtainHome()
    {
        if (ViewCache.TryGetValue(typeof(Views.HomeView), out var cached)) return (Views.HomeView)cached;
        var home = new Views.HomeView();
        ViewCache[typeof(Views.HomeView)] = home;
        return home;
    }

    private static void PassParam(UserControl view, object? param)
    {
        LastParam = param;
        if (view is INavigationAware aware) aware.OnNavigatedTo(param);
    }

    // ── transition animations (opacity + TranslateTransform only — no layout) ──

    private static void EnsureTranslate(UIElement view)
    {
        if (view.RenderTransform is not TranslateTransform)
            view.RenderTransform = new TranslateTransform();
    }

    private static void AnimateIn(UIElement view, int dir)
    {
        try
        {
            EnsureTranslate(view);
            view.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            ((TranslateTransform)view.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(18 * dir, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        catch (Exception ex)
        {
            AppLog.W("Nav", "in transition failed: " + ex.Message);
        }
    }

    private static void AnimateOut(UIElement view, int dir, Action onDone)
    {
        try
        {
            EnsureTranslate(view);
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            fade.Completed += (_, _) => onDone();
            view.BeginAnimation(UIElement.OpacityProperty, fade);
            ((TranslateTransform)view.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, 18 * dir, TimeSpan.FromMilliseconds(150)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        catch (Exception ex)
        {
            AppLog.W("Nav", "out transition failed: " + ex.Message);
            try { onDone(); } catch { }
        }
    }
}

/// <summary>Views implementing this receive navigation params.</summary>
public interface INavigationAware
{
    void OnNavigatedTo(object? param);
}
