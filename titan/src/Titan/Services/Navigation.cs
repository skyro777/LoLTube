using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Titan.Util;

namespace Titan.Services;

/// <summary>
/// View navigation host glue (AppNav.kt port): Navigate(view, param) with a
/// back-stack, view-cache for Home, and 250 ms fade/slide transitions.
/// </summary>
public static class Navigation
{
    private static ContentControl? _host;
    private static readonly Stack<UserControl> BackStack = new();
    private static readonly Dictionary<Type, UserControl> ViewCache = new();

    /// <summary>Fired after a view is hosted (views use it to grab focus).</summary>
    public static event Action<UserControl, object?>? Navigated;

    public static UserControl? CurrentView { get; private set; }
    public static object? LastParam { get; private set; }
    public static bool CanGoBack => BackStack.Count > 0;

    public static ContentControl? Host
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

            _host.Content = view;
            CurrentView = view;
            LastParam = param;
            NavigationTransition.AnimateIn(view);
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
                    _host!.Content = home;
                    CurrentView = home;
                    NavigationTransition.AnimateIn(home);
                    PassParam(home, null);
                    Navigated?.Invoke(home, null);
                }
                return;
            }
            var target = BackStack.Pop();
            _host!.Content = target;
            CurrentView = target;
            NavigationTransition.AnimateIn(target);
            PassParam(target, null);
            Navigated?.Invoke(target, null);
        }
        catch (Exception ex)
        {
            AppLog.E("Nav", "back failed", ex);
        }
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
}

/// <summary>Views implementing this receive navigation params.</summary>
public interface INavigationAware
{
    void OnNavigatedTo(object? param);
}

/// <summary>
/// 250 ms fade + slide-in transition (opacity + TranslateTransform — no
/// layout animations, smooth at 60 fps).
/// </summary>
public static class NavigationTransition
{
    public static void AnimateIn(UIElement view)
    {
        try
        {
            if (view.RenderTransform is not TranslateTransform)
                view.RenderTransform = new TranslateTransform();
            view.RenderTransformOrigin = new Point(0.5, 0.5);
            view.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            ((TranslateTransform)view.RenderTransform).BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        catch (Exception ex)
        {
            AppLog.W("Nav", "transition failed: " + ex.Message);
        }
    }
}
