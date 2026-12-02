using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Titan.Services;
using Titan.Util;

namespace Titan.UI;

// ─────────────────────────────────────────────────────────────────────────────
// Small helpers shared by all code-built controls + views.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Guarded invocation + resource lookup + time formatting helpers.</summary>
internal static class Ui
{
    /// <summary>Every synchronous UI handler funnels through here (async void parity).</summary>
    public static void Run(Action a, string op = "ui")
    {
        try { a(); }
        catch (Exception ex) { AppLog.E("UI", $"{op} failed", ex); }
    }

    /// <summary>Guarded async void body.</summary>
    public static async void Async(Func<Task> f, string op = "ui")
    {
        try { await f(); }
        catch (Exception ex) { AppLog.E("UI", $"{op} failed", ex); }
    }

    public static Brush Res(FrameworkElement el, string key, string fallbackHex)
    {
        if (el.TryFindResource(key) is Brush b) return b;
        var c = (Color)ColorConverter.ConvertFromString(fallbackHex);
        var s = new SolidColorBrush(c);
        s.Freeze();
        return s;
    }

    /// <summary>3725000 ms → "1:02:05" (AppLog.kt Format.time port).</summary>
    public static string TimeHms(double ms)
    {
        if (ms <= 0) return "0:00";
        var totalSec = (long)(ms / 1000);
        var h = totalSec / 3600;
        var m = (totalSec % 3600) / 60;
        var s = totalSec % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";
    }

    /// <summary>4320000 ms → "1h 12m" · 2520000 → "42m" · 35000 → "35s".</summary>
    public static string TimeResume(double ms)
    {
        if (ms <= 0) return "0m";
        var totalSec = (long)(ms / 1000);
        var h = totalSec / 3600;
        var m = (totalSec % 3600) / 60;
        return h > 0 ? $"{h}h {m}m" : m > 0 ? $"{m}m" : $"{totalSec}s";
    }

    public static void BeginFade(FrameworkElement el, double from, double to, int ms)
    {
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    /// <summary>Rounded-rect clip geometry (all corners).</summary>
    public static Geometry RoundedClip(double w, double h, double r)
    {
        var fig = new PathFigure { StartPoint = new Point(r, 0), IsClosed = true };
        fig.Segments.Add(new LineSegment(new Point(w - r, 0), true));
        fig.Segments.Add(new ArcSegment(new Point(w, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(new Point(w, h - r), true));
        fig.Segments.Add(new ArcSegment(new Point(w - r, h), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(new Point(r, h), true));
        fig.Segments.Add(new ArcSegment(new Point(0, h - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(new Point(0, r), true));
        fig.Segments.Add(new ArcSegment(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        var g = new PathGeometry();
        g.Figures.Add(fig);
        g.Freeze();
        return g;
    }

    /// <summary>Rounded-rect clip with rounding on the TOP corners only.</summary>
    public static Geometry RoundedTopClip(double w, double h, double r)
    {
        var fig = new PathFigure { StartPoint = new Point(0, h), IsClosed = true };
        fig.Segments.Add(new LineSegment(new Point(0, r), true));
        fig.Segments.Add(new ArcSegment(new Point(r, 0), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(new Point(w - r, 0), true));
        fig.Segments.Add(new ArcSegment(new Point(w, r), new Size(r, r), 0, false, SweepDirection.Clockwise, true));
        fig.Segments.Add(new LineSegment(new Point(w, h), true));
        var g = new PathGeometry();
        g.Figures.Add(fig);
        g.Freeze();
        return g;
    }
}

/// <summary>Arrow-key focus movement across focusable children of a container.</summary>
internal static class GradientUtil
{
    internal static LinearGradientBrush Grad(Color a, Color b, double x1 = 0, double y1 = 0, double x2 = 1, double y2 = 0)
    {
        var g = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(x1, y1),
            EndPoint = new System.Windows.Point(x2, y2)
        };
        g.GradientStops.Add(new GradientStop(a, 0.0));
        g.GradientStops.Add(new GradientStop(b, 1.0));
        return g;
    }

    internal static LinearGradientBrush AccentGradient() => GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC));
}

internal static class FocusFlow
{

    /// <summary>LEFT/RIGHT move focus between a container's focusable children
    /// (visual order). Returns true when handled.</summary>
    public static bool HandleHorizontal(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return false;
        if (sender is not FrameworkElement container) return false;
        var focusables = CollectFocusables(container);
        if (focusables.Count == 0) return false;

        var current = Keyboard.FocusedElement as DependencyObject;
        var idx = -1;
        var c = current;
        while (c is not null)
        {
            idx = (c is UIElement uc) ? focusables.IndexOf(uc) : -1;
            if (idx >= 0) break;
            c = System.Windows.Media.VisualTreeHelper.GetParent(c);
        }
        if (idx < 0) { focusables[0].Focus(); e.Handled = true; return true; }

        var next = e.Key == Key.Right ? idx + 1 : idx - 1;
        if (next >= 0 && next < focusables.Count)
        {
            focusables[next].Focus();
            (focusables[next] as FrameworkElement)?.BringIntoView();
            e.Handled = true;
        }
        return e.Handled;
    }

    private static List<UIElement> CollectFocusables(FrameworkElement container)
    {
        var result = new List<UIElement>();
        Collect(container, result);
        return result;
    }

    private static void Collect(DependencyObject node, List<UIElement> acc)
    {
        var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < n; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
            if (child is UIElement u && u.Focusable && u.IsEnabled && u.Visibility == Visibility.Visible) acc.Add(u);
            Collect(child, acc);
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Controls (all code-built visuals — pure C#, no templates needed)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Poster card (contract: 2:3, 160×240): rounded poster image, rating chip,
/// year chip, 2-line title, hover scale 1.02 + accent glow border + tooltip.
/// </summary>
public class PosterCard : ContentControl
{
    public static readonly DependencyProperty PosterUrlProperty =
        DependencyProperty.Register(nameof(PosterUrl), typeof(string), typeof(PosterCard),
            new PropertyMetadata(string.Empty, OnPosterChanged));
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PosterCard),
            new PropertyMetadata(string.Empty, OnMetaChanged));
    public static readonly DependencyProperty YearProperty =
        DependencyProperty.Register(nameof(Year), typeof(string), typeof(PosterCard),
            new PropertyMetadata("", OnMetaChanged));
    public static readonly DependencyProperty RatingProperty =
        DependencyProperty.Register(nameof(Rating), typeof(double), typeof(PosterCard),
            new PropertyMetadata(0.0, OnMetaChanged));

    public string PosterUrl { get => (string)GetValue(PosterUrlProperty); set => SetValue(PosterUrlProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string Year { get => (string)GetValue(YearProperty); set => SetValue(YearProperty, value); }
    public double Rating { get => (double)GetValue(RatingProperty); set => SetValue(RatingProperty, value); }

    public event EventHandler? Click;

    private readonly Border _card;
    private readonly Image _image;
    private readonly TextBlock _title;
    private readonly Border _ratingChip;
    private readonly Border _yearChip;
    private readonly ScaleTransform _scale = new(1, 1);

    public PosterCard()
    {
        Width = 160;
        Height = 240;
        Focusable = true;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;

        _card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x10, 0x12, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = _scale,
        };
        _card.Effect = new DropShadowEffect { Color = Color.FromRgb(0x4A, 0x5D, 0xFF), BlurRadius = 16, ShadowDepth = 0, Opacity = 0.0 };

        var grid = new Grid();
        _image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Height = 196,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Clip = Ui.RoundedTopClip(160, 196, 12),
        };
        grid.Children.Add(_image);

        // bottom scrim over the poster
        var scrim = new Border
        {
            Height = 44,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 152, 0, 0),
            Background = new LinearGradientBrush(
                new GradientStopCollection {
                    new GradientStop(Color.FromArgb(0x00, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(0x99, 0x05, 0x06, 0x0A), 1),
                }, new Point(0, 0), new Point(0, 1)),
        };
        grid.Children.Add(scrim);

        _ratingChip = MakeChip("★", highlight: true);
        _ratingChip.Margin = new Thickness(8, 8, 0, 0);
        _ratingChip.HorizontalAlignment = HorizontalAlignment.Left;
        _ratingChip.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(_ratingChip);

        _yearChip = MakeChip("");
        _yearChip.Margin = new Thickness(0, 8, 8, 0);
        _yearChip.HorizontalAlignment = HorizontalAlignment.Right;
        _yearChip.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(_yearChip);

        _title = new TextBlock
        {
            Margin = new Thickness(6, 198, 6, 0),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 38,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        grid.Children.Add(_title);

        _card.Child = grid;
        Content = _card;
        MouseEnter += (_, _) => Hover(true);
        MouseLeave += (_, _) => Hover(false);
        PreviewMouseLeftButtonDown += (_, _) => Press(true);
        PreviewMouseLeftButtonUp += (_, _) => Press(false);
        MouseLeftButtonUp += OnClickUp;
        UpdateMetaVisual();
    }

    /// <summary>Press micro-interaction: squash to 0.96, spring back with
    /// BackEase overshoot — the click is FELT (Fx.Press semantics inlined so
    /// it shares the hover ScaleTransform: last gesture wins).</summary>
    private void Press(bool down)
    {
        var to = down ? 0.96 : 1.0;
        var ms = down ? 70 : 260;
        var ease = down ? null : (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 1.3 };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(_scale.ScaleX, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_scale.ScaleY, to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
    }

    private static Border MakeChip(string text, bool highlight = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = highlight ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
        };
        return new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(7, 2, 7, 3),
            Background = highlight
                ? new SolidColorBrush(Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A))
                : new SolidColorBrush(Color.FromArgb(0xE6, 0x1A, 0x1D, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0x2A, 0x2D, 0x42)),
            BorderThickness = new Thickness(1),
            Child = tb,
        };
    }

    private void UpdateMetaVisual()
    {
        _title.Text = Title;
        var rating = Rating > 0 ? "★ " + Rating.ToString("0.0") : "";
        _ratingChip.Visibility = rating.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)_ratingChip.Child).Text = rating;
        ((TextBlock)_yearChip.Child).Text = Year ?? "";
        _yearChip.Visibility = string.IsNullOrEmpty(Year) ? Visibility.Collapsed : Visibility.Visible;
        var tip = Title;
        if (!string.IsNullOrEmpty(Year)) tip += $" ({Year})";
        if (Rating > 0) tip += " · ★ " + Rating.ToString("0.0");
        ToolTip = tip.Length > 0 ? tip : null;
    }

    private static void OnMetaChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((PosterCard)d).UpdateMetaVisual();

    private static void OnPosterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => Ui.Async(() => ((PosterCard)d).LoadPoster(), "poster load");

    private async Task LoadPoster()
    {
        var url = PosterUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var src = await ImageCache.GetAsync(url, 300);
            if (src is not null && PosterUrl == url)
            {
                // crossfade 140 ms (Coil parity)
                _image.Opacity = 0;
                _image.Source = src;
                Ui.BeginFade(_image, 0, 1, 140);
            }
        }
        catch (Exception ex)
        {
            AppLog.E("Images", "poster load failed: " + url, ex);
        }
    }

    private void Hover(bool on)
    {
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, on ? 1.02 : 1.0, TimeSpan.FromMilliseconds(150)));
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, on ? 1.02 : 1.0, TimeSpan.FromMilliseconds(150)));
        if (_card.Effect is DropShadowEffect glow)
            glow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(on ? 0.45 : 0.0, TimeSpan.FromMilliseconds(150)));
        _card.BorderBrush = on
            ? GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC))
            : new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36));
    }

    private void OnClickUp(object sender, MouseButtonEventArgs e) => RaiseClick();

    private void RaiseClick()
    {
        try { Click?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { AppLog.E("UI", "PosterCard click handler failed", ex); }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Space)
        {
            RaiseClick();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _card.BorderBrush = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC));
        _card.BorderThickness = new Thickness(1.5);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _card.BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36));
        _card.BorderThickness = new Thickness(1);
    }
}

/// <summary>Bold section header with a slim accent bar on the leading edge.</summary>
public class SectionHeader : ContentControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(SectionHeader), new PropertyMetadata(""));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    public SectionHeader() : this("") { }

    public SectionHeader(string text)
    {
        Text = text;
        Focusable = false;
        IsHitTestVisible = false;
        var bar = new Rectangle
        {
            Width = 4, Height = 18, RadiusX = 2, RadiusY = 2,
            Fill = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC), 0, 0, 1, 1),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var tb = new TextBlock
        {
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        var bind = new System.Windows.Data.Binding(nameof(Text)) { Source = this };
        tb.SetBinding(TextBlock.TextProperty, bind);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(tb, 1);
        grid.Children.Add(bar);
        grid.Children.Add(tb);
        Content = grid;
    }
}

/// <summary>Small pill chip (rating/year/meta).</summary>
public class Chip : ContentControl
{
    public Chip(string text, bool highlight = false)
    {
        Focusable = false;
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = highlight ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
        };
        var bd = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 3, 10, 4),
            Background = highlight
                ? new SolidColorBrush(Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A))
                : new SolidColorBrush(Color.FromArgb(0xE6, 0x1A, 0x1D, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0x2A, 0x2D, 0x42)),
            BorderThickness = new Thickness(1),
            Child = tb,
        };
        Content = bd;
    }
}

/// <summary>Accent-gradient button (gradient bg + hover brightness + glow).</summary>
public class GradientButton : Button
{
    public GradientButton()
    {
        try { Style = (Style)FindResource("GradientButtonStyle"); }
        catch (Exception ex) { AppLog.W("UI", "GradientButton style missing: " + ex.Message); }
    }

    public GradientButton(string text) : this()
    {
        Content = new TextBlock { Text = text };
    }
}

/// <summary>44×44 glyph button (Segoe MDL2 Assets).</summary>
public class IconButton : Button
{
    public IconButton() : this("")
    {
    }

    public IconButton(string glyph)
    {
        Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)(TryFindResource("GlyphFont") ?? new FontFamily("Segoe MDL2 Assets")) };
        try { Style = (Style)FindResource("IconButtonStyle"); }
        catch (Exception ex) { AppLog.W("UI", "IconButton style missing: " + ex.Message); }
    }
}

/// <summary>Pill badge (provider / resolution).</summary>
public class Badge : ContentControl
{
    public Badge(string text, bool accent = false)
    {
        Focusable = false;
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
        };
        var bd = new Border
        {
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 3, 8, 4),
            Child = tb,
        };
        if (accent)
        {
            bd.Background = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC));
            bd.Effect = new DropShadowEffect { Color = Color.FromRgb(0x8A, 0x3F, 0xFC), BlurRadius = 12, ShadowDepth = 0, Opacity = 0.5 };
        }
        else
        {
            bd.Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x1A, 0x1D, 0x2E));
            bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42));
            bd.BorderThickness = new Thickness(1);
        }
        Content = bd;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// ToggleSwitch — 48×24 pill with animated thumb.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Custom toggle switch (44 px minimum target, animated thumb).</summary>
public class ToggleSwitch : ContentControl
{
    public static readonly DependencyProperty IsCheckedProperty =
        DependencyProperty.Register(nameof(IsChecked), typeof(bool), typeof(ToggleSwitch),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnCheckedChanged));

    public bool IsChecked { get => (bool)GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }

    public event EventHandler? Toggled;

    private readonly Border _thumb;
    private readonly Border _trackOverlay; // animated ON-state gradient (crossfades)
    private readonly Border _trackBase;    // permanent OFF-state track + focus ring
    private readonly TranslateTransform _thumbX = new();
    private readonly ScaleTransform _pressScale = new(1, 1);

    public ToggleSwitch()
    {
        Width = 48;
        Height = 24;
        Focusable = true;
        Cursor = Cursors.Hand;
        Background = Brushes.Transparent;

        _trackBase = new Border
        {
            Width = 48, Height = 24,
            CornerRadius = new CornerRadius(999),
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42)),
        };
        _trackOverlay = new Border
        {
            Width = 48, Height = 24,
            CornerRadius = new CornerRadius(999),
            Background = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC)),
            Opacity = 0,
        };
        _thumb = new Border
        {
            Width = 18, Height = 18,
            CornerRadius = new CornerRadius(999),
            Background = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(3, 0, 0, 0),
            RenderTransform = _thumbX,
        };
        var host = new Grid();
        host.Children.Add(_trackBase);
        host.Children.Add(_trackOverlay);
        host.Children.Add(_thumb);
        Content = host;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _pressScale;
        PreviewMouseLeftButtonDown += (_, _) => _pressScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(_pressScale.ScaleX, 0.96, TimeSpan.FromMilliseconds(60)));
        PreviewMouseLeftButtonDown += (_, _) => _pressScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_pressScale.ScaleY, 0.96, TimeSpan.FromMilliseconds(60)));
        PreviewMouseLeftButtonUp += (_, _) => ReleasePressScale();
        MouseLeave += (_, _) => ReleasePressScale();
        MouseLeftButtonUp += (_, _) => Toggle();
        KeyDown += (_, e) => { if (e.Key == Key.Enter || e.Key == Key.Space) { Toggle(); e.Handled = true; } };
        UpdateVisual(instant: true);
    }

    private void ReleasePressScale()
    {
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 1.3 };
        _pressScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(_pressScale.ScaleX, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        _pressScale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(_pressScale.ScaleY, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
    }

    private static void OnCheckedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (ToggleSwitch)d;
        c.UpdateVisual(instant: false);
        try { c.Toggled?.Invoke(c, EventArgs.Empty); }
        catch (Exception ex) { AppLog.E("UI", "ToggleSwitch handler failed", ex); }
    }

    public void Toggle() => IsChecked = !IsChecked;

    private void UpdateVisual(bool instant)
    {
        var on = IsChecked;
        if (instant)
        {
            _trackOverlay.BeginAnimation(UIElement.OpacityProperty, null);
            _trackOverlay.Opacity = on ? 1 : 0;
        }
        else
        {
            // animated track crossfade in sync with the thumb
            _trackOverlay.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(_trackOverlay.Opacity, on ? 1 : 0, TimeSpan.FromMilliseconds(150))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        _trackBase.BorderBrush = on
            ? new SolidColorBrush(Color.FromRgb(0x5B, 0x6E, 0xFF))
            : new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42));
        var to = on ? 22.0 : 0.0;
        if (instant)
        {
            _thumbX.BeginAnimation(TranslateTransform.XProperty, null);
            _thumbX.X = to;
            return;
        }
        _thumbX.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(_thumbX.X, to, TimeSpan.FromMilliseconds(150)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _trackBase.BorderBrush = new SolidColorBrush(Color.FromRgb(0x8A, 0x3F, 0xFC));
        _trackBase.BorderThickness = new Thickness(1.6);
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _trackBase.BorderBrush = IsChecked
            ? new SolidColorBrush(Color.FromRgb(0x5B, 0x6E, 0xFF))
            : new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42));
        _trackBase.BorderThickness = new Thickness(1);
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// ModernBuffering — rotating gradient arc, 400 ms delayed fade-in.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Modern mid-playback buffering indicator: rotating gradient arc ring with
/// glow; fade-in delayed by 400 ms so quick seeks don't flash it.
/// </summary>
public class ModernBufferingControl : ContentControl
{
    private bool _visible;
    private readonly DispatcherTimer _delayTimer;
    private readonly DispatcherTimer _hideTimer;

    public ModernBufferingControl()
    {
        Width = 64;
        Height = 64;
        Focusable = false;
        IsHitTestVisible = false;
        Opacity = 0;
        Visibility = Visibility.Collapsed;

        var track = new Ellipse
        {
            Width = 52, Height = 52,
            Stroke = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            StrokeThickness = 4,
        };
        var arc = new Ellipse
        {
            Width = 52, Height = 52,
            StrokeThickness = 4,
            StrokeDashArray = new DoubleCollection { 0.28, 0.72 },
            Stroke = new LinearGradientBrush(
                new GradientStopCollection {
                    new GradientStop(Color.FromRgb(0x4A, 0x5D, 0xFF), 0),
                    new GradientStop(Color.FromRgb(0x8A, 0x3F, 0xFC), 0.6),
                    new GradientStop(Color.FromRgb(0x4A, 0x5D, 0xFF), 1),
                }, new Point(0, 0), new Point(1, 1)),
        };
        arc.Effect = new DropShadowEffect { Color = Color.FromRgb(0x8A, 0x3F, 0xFC), BlurRadius = 14, ShadowDepth = 0, Opacity = 0.45 };
        var rot = new RotateTransform(0);
        arc.RenderTransformOrigin = new Point(0.5, 0.5);
        arc.RenderTransform = rot;
        rot.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });

        var root = new Grid { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        root.Children.Add(track);
        root.Children.Add(arc);
        Content = root;

        _delayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _delayTimer.Tick += (_, _) =>
        {
            _delayTimer.Stop();
            if (_visible) Ui.BeginFade(this, Opacity, 1, 200);
        };
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(230) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (!_visible) Visibility = Visibility.Collapsed;
        };
    }

    /// <summary>Shows after a 400 ms delay (no flash for quick seeks).</summary>
    public void ShowDelayed()
    {
        if (_visible) return;
        _visible = true;
        Visibility = Visibility.Visible;
        _hideTimer.Stop();
        _delayTimer.Stop();
        _delayTimer.Start();
    }

    /// <summary>Shows immediately (loading overlays that aren't seek-adjacent).</summary>
    public void ShowNow()
    {
        _visible = true;
        _delayTimer.Stop();
        _hideTimer.Stop();
        Visibility = Visibility.Visible;
        Opacity = 1;
    }

    public void Hide()
    {
        if (!_visible) return;
        _visible = false;
        _delayTimer.Stop();
        Ui.BeginFade(this, Opacity, 0, 200);
        _hideTimer.Stop();
        _hideTimer.Start();
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// Flyouts — dark popup panels (WPF-native MenuFlyout replacement).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Dark flyout helper: a rounded, blurred-border Popup anchored above a
/// control-bar button (PlacementMode.Top) that closes on outside clicks
/// (StaysOpen=false). Being a top-level HWND it also renders above the mpv
/// child panel.
/// </summary>
public static class Flyouts
{
    public static Popup Open(FrameworkElement anchor, FrameworkElement content, int width = 320)
    {
        // Popups are separate top-level windows — the view-root LayoutTransform
        // does NOT reach them, so they scale their own content explicitly
        // (UiScale current value; transient, set at open time).
        content.Width = width; // dips inside the (possibly scaled) content
        UiScale.SetTransform(content);
        var border = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0x14, 0x16, 0x26)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 12, 12, 14),
            Child = content,
            Margin = new Thickness(0, 0, 0, 14),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 26, ShadowDepth = 4, Opacity = 0.45 },
        };
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            AllowsTransparency = true,
            StaysOpen = false,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
            PlacementTarget = anchor,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
            Child = border,
        };
        popup.IsOpen = true;

        // entrance: fade + rise 10 px + slight scale settle (beyond the plain
        // WPF fade) — the menu FLOATS in instead of popping.
        try
        {
            border.RenderTransformOrigin = new Point(0.5, 0.5);
            var rise = new TranslateTransform(0, 10);
            var sc = new ScaleTransform(0.98, 0.98);
            var group = new TransformGroup();
            group.Children.Add(rise);
            group.Children.Add(sc);
            border.RenderTransform = group;
            rise.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            sc.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            sc.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        catch { /* cosmetic */ }
        return popup;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// PlaceholderShimmer — animated gradient block shown while fetching.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Loading shimmer placeholder (PosterCard-shaped or custom-sized).</summary>
public class PlaceholderShimmer : ContentControl
{
    public PlaceholderShimmer(double w = 160, double h = 240)
    {
        Width = w;
        Height = h;
        Focusable = false;
        IsHitTestVisible = false;

        var bd = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x10, 0x12, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
        };

        var clipHost = new Grid { ClipToBounds = true, Clip = Ui.RoundedClip(w, h, 12) };
        var sweep = new Rectangle
        {
            Width = w * 0.7,
            Height = h,
            Fill = new LinearGradientBrush(
                new GradientStopCollection {
                    new GradientStop(Color.FromArgb(0x00, 0x14, 0x16, 0x2A), 0),
                    new GradientStop(Color.FromArgb(0xFF, 0x23, 0x26, 0x3F), 0.5),
                    new GradientStop(Color.FromArgb(0x00, 0x14, 0x16, 0x2A), 1),
                }, new Point(0, 0), new Point(1, 0)),
        };
        var move = new TranslateTransform(-w * 0.7, 0);
        sweep.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-w * 0.7, w, TimeSpan.FromMilliseconds(1600))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        });
        clipHost.Children.Add(sweep);

        var grid = new Grid();
        grid.Children.Add(bd);
        grid.Children.Add(clipHost);
        Content = grid;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// HorizontalRow — title + horizontal carousel, wheel translation, focus flow.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Horizontal content row: section header + smooth horizontal scroll, vertical
/// mouse-wheel → horizontal translation, and LEFT/RIGHT focus flow across
/// children. Callers add PosterCards to <see cref="Panel"/>.
/// </summary>
public class HorizontalRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(HorizontalRow), new PropertyMetadata(""));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public StackPanel Panel { get; }
    private readonly ScrollViewer _scroller;

    public HorizontalRow()
    {
        Focusable = false;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new SectionHeader(Title);
        header.SetBinding(SectionHeader.TextProperty, new System.Windows.Data.Binding(nameof(Title)) { Source = this });
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Top,
            PanningMode = PanningMode.HorizontalOnly,
            Height = 250,
        };
        Panel = new StackPanel { Orientation = Orientation.Horizontal };
        _scroller.Content = Panel;
        Grid.SetRow(_scroller, 1);
        grid.Children.Add(_scroller);

        // wheel → horizontal translation (vertical delta becomes horizontal)
        _scroller.PreviewMouseWheel += OnWheel;
        // LEFT/RIGHT focus flow across cards in this row
        PreviewKeyDown += (s, e) => FocusFlow.HandleHorizontal(_scroller, e);

        Content = grid;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_scroller.ExtentWidth > _scroller.ViewportWidth + 4)
        {
            e.Handled = true;
            _scroller.ScrollToHorizontalOffset(_scroller.HorizontalOffset - e.Delta * 1.6);
        }
    }

    public void ScrollBy(double amount) => _scroller.ScrollToHorizontalOffset(_scroller.HorizontalOffset + amount);
}
