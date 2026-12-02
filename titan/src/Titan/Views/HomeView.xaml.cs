using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Titan.Services;
using Titan.UI;
using Titan.Util;
using Titan.ViewModels;
using Titan.Data;

namespace Titan.Views;

/// <summary>
/// Home screen (HomeScreen.kt port): top bar with Titan gradient wordmark +
/// search, segmented pill tabs, 7 s hero carousel, Continue Watching row,
/// catalog poster rows, genre grid with infinite scroll, debounced search.
/// </summary>
public partial class HomeView : UserControl, INavigationAware
{
    private readonly HomeViewModel _vm = new();

    private readonly HorizontalRow _popularMoviesRow = new() { Title = "Popular Movies" };
    private readonly HorizontalRow _popularSeriesRow = new() { Title = "Popular Series" };
    private readonly HorizontalRow _topRatedMoviesRow = new() { Title = "Top Rated Movies" };
    private readonly HorizontalRow _topRatedSeriesRow = new() { Title = "Top Rated Series" };
    private readonly HorizontalRow _newMoviesRow = new() { Title = "New Movie Releases" };
    private readonly HorizontalRow _newSeriesRow = new() { Title = "New Series" };

    private readonly ScrollViewer _continueScroller;
    private readonly StackPanel _continuePanel;
    private readonly SectionHeader _continueHeader;

    private readonly DispatcherTimer _heroTimer;
    private readonly Grid _heroClip;
    private readonly Image _heroImage = new();
    private readonly TextBlock _heroTitle = new();
    private readonly TextBlock _heroMeta = new();
    private readonly GradientButton _heroPlay = new("Play");
    private readonly StackPanel _heroDots = new();
    private int _heroIndex;

    private readonly List<Border> _genreChipBorders = new();
    private readonly bool _bound;

    public HomeView()
    {
        InitializeComponent();
        // resolution/DPI adaptive zoom — applies to this whole view
        UiScale.Apply((Grid)Content);

        // ── continue watching row ────────────────────────────────────────────
        _continueHeader = new SectionHeader("Continue Watching");
        _continuePanel = new StackPanel { Orientation = Orientation.Horizontal };
        _continueScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Height = 148,
            PanningMode = PanningMode.HorizontalOnly,
            Content = _continuePanel,
        };
        _continueScroller.PreviewMouseWheel += OnContinueWheel;
        ContinueHost.Children.Add(_continueHeader);
        ContinueHost.Children.Add(_continueScroller);

        // ── catalog rows ─────────────────────────────────────────────────────
        RowsHost.Children.Add(_popularMoviesRow);
        RowsHost.Children.Add(_popularSeriesRow);
        RowsHost.Children.Add(_topRatedMoviesRow);
        RowsHost.Children.Add(_topRatedSeriesRow);
        RowsHost.Children.Add(_newMoviesRow);
        RowsHost.Children.Add(_newSeriesRow);

        // ── hero carousel ────────────────────────────────────────────────────
        _heroClip = new Grid();
        _heroImage.Stretch = Stretch.UniformToFill;
        _heroClip.Children.Add(_heroImage);
        _heroClip.SizeChanged += (_, _) => Ui.Run(() =>
            _heroClip.Clip = Ui.RoundedClip(Math.Max(200, _heroClip.ActualWidth), 360, 14), "hero clip");
        _heroClip.Clip = Ui.RoundedClip(1200, 360, 14);
        var scrim = new Border
        {
            Background = new LinearGradientBrush(
                new GradientStopCollection {
                    new GradientStop(Color.FromArgb(0x00, 0x06, 0x06, 0x09), 0),
                    new GradientStop(Color.FromArgb(0xD9, 0x06, 0x06, 0x09), 1),
                }, new Point(0, 0), new Point(0, 1)),
        };
        _heroClip.Children.Add(scrim);

        _heroTitle.FontSize = 34;
        _heroTitle.FontWeight = FontWeights.Bold;
        _heroTitle.FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI");
        _heroTitle.Foreground = Brushes.White;
        _heroTitle.TextWrapping = TextWrapping.Wrap;
        _heroTitle.MaxHeight = 90;
        _heroTitle.TextTrimming = TextTrimming.CharacterEllipsis;

        _heroMeta.FontSize = 13.5;
        _heroMeta.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5));
        _heroMeta.FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text");
        _heroMeta.TextWrapping = TextWrapping.Wrap;

        _heroPlay.Click += OnHeroPlay;
        _heroDots.Orientation = Orientation.Horizontal;
        _heroDots.VerticalAlignment = VerticalAlignment.Bottom;
        _heroDots.HorizontalAlignment = HorizontalAlignment.Center;
        _heroDots.Margin = new Thickness(0, 0, 0, 14);

        var heroText = new StackPanel
        {
            Margin = new Thickness(28, 0, 220, 40),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        heroText.Children.Add(_heroTitle);
        heroText.Children.Add(_heroMeta);
        _heroClip.Children.Add(heroText);
        _heroClip.Children.Add(_heroDots);

        var playHost = new StackPanel
        {
            Margin = new Thickness(28, 0, 28, 18),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        _heroPlay.Width = 132;
        playHost.Children.Add(_heroPlay);
        _heroClip.Children.Add(playHost);

        HeroHost.Children.Add(_heroClip);

        _heroTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        _heroTimer.Tick += (_, _) => Ui.Run(NextHero, "hero advance");
        _heroTimer.Start();

        // ── genre chips ─────────────────────────────────────────────────────
        BuildGenreChips();

        _vm.PropertyChanged += OnVmChanged;
        _bound = true;
        UpdateShimmers(); // initial loading state (property fired before subscribe)
        Loaded += (_, _) => Ui.Run(() => Focus(), "home focus");
        UpdateTabVisuals();
        UpdateSearchVisibility();
    }

    public void OnNavigatedTo(object? param) => Ui.Run(_vm.RefreshIfStale, "home refresh-if-stale");

    // ── VM change plumbing ─────────────────────────────────────────────────
    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        Ui.Run(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(HomeViewModel.InitialLoading):
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.ContinueWatching):
                    UpdateContinue();
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.TopMovies):
                    FillRow(_popularMoviesRow, _vm.TopMovies);
                    UpdateHero();
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.TopSeries):
                    FillRow(_popularSeriesRow, _vm.TopSeries);
                    UpdateHero();
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.TopRatedMovies):
                    FillRow(_topRatedMoviesRow, _vm.TopRatedMovies);
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.TopRatedSeries):
                    FillRow(_topRatedSeriesRow, _vm.TopRatedSeries);
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.NewMovies):
                    FillRow(_newMoviesRow, _vm.NewMovies);
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.NewSeries):
                    FillRow(_newSeriesRow, _vm.NewSeries);
                    UpdateShimmers();
                    break;
                case nameof(HomeViewModel.Tab):
                    UpdateTabVisuals();
                    break;
                case nameof(HomeViewModel.Genre):
                    UpdateGenreChips();
                    break;
                case nameof(HomeViewModel.GridItems):
                case nameof(HomeViewModel.GridDone):
                    UpdateGrid();
                    break;
                case nameof(HomeViewModel.SearchQuery):
                case nameof(HomeViewModel.SearchResults):
                case nameof(HomeViewModel.Searching):
                case nameof(HomeViewModel.SearchError):
                    UpdateSearch();
                    UpdateSearchVisibility();
                    break;
            }
        }, "home vm update: " + e.PropertyName);
    }

    // ── continue watching ───────────────────────────────────────────────────
    private void UpdateContinue()
    {
        _continuePanel.Children.Clear();
        var list = _vm.ContinueWatching;
        ContinueHost.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var wp in list) _continuePanel.Children.Add(BuildContinueCard(wp));
    }

    private UIElement BuildContinueCard(WatchProgress wp)
    {
        const int w = 232, h = 130;
        var root = new Grid { Width = w, Height = h, Margin = new Thickness(0, 0, 12, 12), Cursor = Cursors.Hand, Focusable = true };
        root.MouseLeftButtonUp += (_, _) => Ui.Run(() => _vm.OpenContinueWatching(wp), "continue play");
        root.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Ui.Run(() => _vm.OpenContinueWatching(wp), "continue play"); e.Handled = true; } };
        var bd = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
        };
        bd.Effect = new DropShadowEffect { Color = Color.FromRgb(0x4A, 0x5D, 0xFF), BlurRadius = 16, ShadowDepth = 0, Opacity = 0 };
        // hover: lift + glow + accent border (parity with poster cards)
        root.MouseEnter += (_, _) => Ui.Run(() =>
        {
            if (bd.RenderTransform is ScaleTransform sc)
            {
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 1.03, TimeSpan.FromMilliseconds(140)));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 1.03, TimeSpan.FromMilliseconds(140)));
            }
            bd.BorderBrush = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC));
            if (bd.Effect is DropShadowEffect glow)
                glow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.4, TimeSpan.FromMilliseconds(140)));
        }, "continue hover in");
        root.MouseLeave += (_, _) => Ui.Run(() =>
        {
            if (bd.RenderTransform is ScaleTransform sc)
            {
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
            }
            bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36));
            if (bd.Effect is DropShadowEffect glow)
                glow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
        }, "continue hover out");
        // press: squash + spring back — the click is FELT
        root.PreviewMouseLeftButtonDown += (_, _) => Ui.Run(() =>
        {
            if (bd.RenderTransform is ScaleTransform sc)
            {
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(70)));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, TimeSpan.FromMilliseconds(70)));
            }
        }, "continue press");
        root.PreviewMouseLeftButtonUp += (_, _) => Ui.Run(() =>
        {
            if (bd.RenderTransform is ScaleTransform sc)
            {
                var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 1.3 };
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
            }
        }, "continue release");
        var clip = new Grid { Clip = Ui.RoundedClip(w, h, 10) };
        var img = new Image { Stretch = Stretch.UniformToFill };
        clip.Children.Add(img);
        Ui.Async(async () =>
        {
            var src = await ImageCache.GetAsync(wp.Poster, 160).ConfigureAwait(true);
            if (src is not null) ImageCache.ApplyWithFade(img, src);
        }, "continue card image");

        var scrim = new Border
        {
            Background = new LinearGradientBrush(
                new GradientStopCollection {
                    new GradientStop(Color.FromArgb(0x00, 0x06, 0x06, 0x09), 0),
                    new GradientStop(Color.FromArgb(0xCC, 0x06, 0x06, 0x09), 1),
                }, new Point(0, 0), new Point(0, 1)),
        };
        clip.Children.Add(scrim);

        var title = new TextBlock
        {
            Text = wp.Title + (string.IsNullOrEmpty(wp.EpisodeName) ? "" : " · " + wp.EpisodeName),
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(10, 0, 10, 22),
        };
        clip.Children.Add(title);

        var resume = new TextBlock
        {
            Text = "Resume " + Ui.TimeResume(wp.PositionMs),
            Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0xC4, 0xFF)),
            FontSize = 11.5,
            FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
            Margin = new Thickness(10, 0, 10, 8),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        clip.Children.Add(resume);

        // progress bar (accent over track)
        var track = new Border
        {
            Height = 3,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
        };
        var fraction = wp.DurationMs > 0 ? Math.Clamp(wp.PositionMs / wp.DurationMs, 0, 1) : 0;
        var fill = new Border
        {
            Height = 3,
            Width = Math.Max(4, w * fraction),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(2),
            Background = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC)),
        };
        clip.Children.Add(track);
        clip.Children.Add(fill);

        // remove X
        var close = new Button
        {
            Content = "✕",
            Width = 44,
            Height = 44,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0x10, 0x12, 0x20)),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
        };
        close.Click += (_, _) => Ui.Run(() => _vm.RemoveContinue(wp), "remove continue");
        var closeHost = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 6, 0) };
        closeHost.Children.Add(close);
        clip.Children.Add(closeHost);

        bd.Child = clip;
        root.Children.Add(bd);
        return root;
    }

    private void OnContinueWheel(object sender, MouseWheelEventArgs e)
    {
        if (_continueScroller.ExtentWidth > _continueScroller.ViewportWidth + 4)
        {
            e.Handled = true;
            _continueScroller.ScrollToHorizontalOffset(_continueScroller.HorizontalOffset - e.Delta * 1.6);
        }
    }

    // ── catalog rows ─────────────────────────────────────────────────────────
    private void UpdateRows()
    {
        FillRow(_popularMoviesRow, _vm.TopMovies);
        FillRow(_popularSeriesRow, _vm.TopSeries);
        FillRow(_topRatedMoviesRow, _vm.TopRatedMovies);
        FillRow(_topRatedSeriesRow, _vm.TopRatedSeries);
        FillRow(_newMoviesRow, _vm.NewMovies);
        FillRow(_newSeriesRow, _vm.NewSeries);
        UpdateTabVisuals();
    }

    private void FillRow(HorizontalRow row, List<CatalogEntry> entries)
    {
        row.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        row.Panel.Children.Clear();
        foreach (var entry in entries.Take(20))
        {
            var card = new PosterCard
            {
                PosterUrl = entry.Poster,
                Title = entry.Name,
                Year = YearOf(entry),
                Rating = entry.ImdbRating,
                Margin = new Thickness(0, 0, 12, 0),
                ToolTip = entry.Name,
            };
            card.Click += (_, _) => Ui.Run(() => _vm.OpenDetails(entry), "open details");
            row.Panel.Children.Add(card);
        }
    }

    private static string YearOf(CatalogEntry e)
        => !string.IsNullOrWhiteSpace(e.ReleaseInfo) && e.ReleaseInfo.Length >= 4 ? e.ReleaseInfo[..4] : "";

    // ── hero carousel ────────────────────────────────────────────────────────
    private void UpdateHero()
    {
        _heroIndex = 0;
        ShowHero();
        _heroTimer.Start();
    }

    private void ShowHero()
    {
        var items = _vm.HeroItems;
        if (items.Count == 0)
        {
            HeroHost.Visibility = Visibility.Collapsed;
            _heroDots.Children.Clear();
            return;
        }
        HeroHost.Visibility = Visibility.Visible;
        _heroIndex = (( _heroIndex % items.Count) + items.Count) % items.Count;
        var entry = items[_heroIndex];

        Ui.Async(async () =>
        {
            var src = await ImageCache.GetAsync(HomeViewModel.BackdropOrFallback(entry), 480).ConfigureAwait(true);
            if (src is not null)
            {
                ImageCache.ApplyWithFade(_heroImage, src);
                _heroImage.Stretch = Stretch.UniformToFill;
            }
        }, "hero image");

        // text transition: fade + slight slide on each hero change (the old
        // code swapped the text instantly while the image crossfaded)
        if (_heroTitle.Text.Length > 0)
        {
            Fx.PanelIn(_heroTitle, 260, 10);
            Fx.PanelIn(_heroMeta, 260, 10);
        }
        _heroTitle.Text = entry.Name;
        var meta = new List<string>();
        if (entry.ImdbRating > 0) meta.Add("★ " + entry.ImdbRating.ToString("0.0"));
        if (!string.IsNullOrEmpty(entry.ReleaseInfo)) meta.Add(entry.ReleaseInfo);
        if (entry.Genres.Count > 0) meta.Add(string.Join(" · ", entry.Genres.Take(2)));
        _heroMeta.Text = string.Join("    ", meta);

        _heroDots.Children.Clear();
        for (var i = 0; i < items.Count; i++)
        {
            var idx = i;
            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(4, 0, 4, 0),
                Cursor = Cursors.Hand,
                Fill = i == _heroIndex
                    ? GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC))
                    : new SolidColorBrush(Color.FromRgb(0x2E, 0x32, 0x42)),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1),
            };
            // dot hover: grow (the active dot also breathes)
            dot.MouseEnter += (_, _) => ((ScaleTransform)dot.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1.35, TimeSpan.FromMilliseconds(120)));
            dot.MouseEnter += (_, _) => ((ScaleTransform)dot.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1.35, TimeSpan.FromMilliseconds(120)));
            dot.MouseLeave += (_, _) => ((ScaleTransform)dot.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
            dot.MouseLeave += (_, _) => ((ScaleTransform)dot.RenderTransform).BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
            dot.MouseLeftButtonUp += (_, _) => Ui.Run(() => { _heroIndex = idx; ShowHero(); _heroTimer.Start(); }, "hero dot");
            _heroDots.Children.Add(dot);
        }
    }

    private void NextHero()
    {
        _heroIndex++;
        ShowHero();
    }

    private void OnHeroPlay(object sender, RoutedEventArgs e)
    {
        var items = _vm.HeroItems;
        if (items.Count == 0) return;
        var entry = items[(( _heroIndex % items.Count) + items.Count) % items.Count];
        Ui.Run(() => _vm.OpenDetails(entry), "hero play");
    }

    // ── genre chips + grid ──────────────────────────────────────────────────
    private void BuildGenreChips()
    {
        GenreChips.Children.Clear();
        _genreChipBorders.Clear();

        void AddChip(string? label)
        {
            var isAll = label is null;
            var bd = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(14, 5, 14, 6),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1A, 0x1D, 0x2E)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0x2A, 0x2D, 0x42)),
                BorderThickness = new Thickness(1),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1),
                Child = new TextBlock
                {
                    Text = isAll ? "All genres" : label!,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                },
            };
            // hover lift + press squash (Fx semantics — feels clickable)
            Fx.HoverScale(bd, 1.05, 110);
            Fx.Press(bd, 0.94, 60, 220);
            var captured = label;
            bd.MouseLeftButtonUp += (_, _) => Ui.Run(() => _vm.SetGenre(captured), "genre select");
            _genreChipBorders.Add(bd);
            GenreChips.Children.Add(bd);
        }

        AddChip(null);
        foreach (var g in CinemetaRows.Genres) AddChip(g);
        UpdateGenreChips();
    }

    private void UpdateGenreChips()
    {
        _gridCards = 0; // genre switch resets the grid
        GridPanel.Children.Clear();
        for (var i = 0; i < _genreChipBorders.Count; i++)
        {
            var label = i == 0 ? null : CinemetaRows.Genres[i - 1];
            var selected = _vm.Genre == label;
            var bd = _genreChipBorders[i];
            // animated selection swap (color crossfade instead of an instant brush jump)
            Fx.ColorTo(bd.Background, selected
                ? Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A)
                : Color.FromArgb(0xE6, 0x1A, 0x1D, 0x2E), 160);
            Fx.ColorTo(bd.BorderBrush, selected
                ? Color.FromRgb(0x4A, 0x5D, 0xFF)
                : Color.FromArgb(0xE6, 0x2A, 0x2D, 0x42), 160);
            if (bd.Child is TextBlock tb)
                tb.Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5));
        }
    }

    // ── genre grid (append-only rebuild for infinite scroll) ─────────────────
    private int _gridCards;

    private void UpdateGrid()
    {
        var items = _vm.GridItems;
        if (items.Count < _gridCards)
        {
            // genre/tab reset → full rebuild
            GridPanel.Children.Clear();
            _gridCards = 0;
        }
        var from = _gridCards;
        for (var i = _gridCards; i < items.Count; i++)
        {
            var entry = items[i];
            var card = new PosterCard
            {
                PosterUrl = entry.Poster,
                Title = entry.Name,
                Year = YearOf(entry),
                Rating = entry.ImdbRating,
                Margin = new Thickness(0, 0, 12, 12),
            };
            card.Click += (_, _) => Ui.Run(() => _vm.OpenDetails(entry), "open details");
            GridPanel.Children.Add(card);
        }
        _gridCards = items.Count;
        // staggered entrance for the newly added batch (fade + rise, 25 ms apart)
        if (items.Count > from) Fx.Stagger(GridPanel.Children, from: from);
        GridMoreHint.Visibility = _vm.GridLoading ? Visibility.Visible : Visibility.Collapsed;
    }

    // infinite scroll: last visible ≥ total − 12
    private void OnMainScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        Ui.Run(() =>
        {
            if (_vm is null || !_bound) return;
            if (SearchHost.Visibility == Visibility.Visible) return;
            if (GridHost.Visibility != Visibility.Visible || _vm.GridLoading || _vm.GridDone) return;

            var viewport = e.ViewportHeight;
            if (viewport <= 0) return;
            var remainingPx = Math.Max(0, e.ExtentHeight - (e.VerticalOffset + viewport));
            var cardW = 160 + 12;
            var cols = Math.Max(1, (int)(e.ViewportWidth / cardW));
            var rowsRemaining = remainingPx / 252.0;
            var itemsRemaining = rowsRemaining * cols;
            if (itemsRemaining <= 12) _vm.LoadMoreGrid();
        }, "infinite scroll");
    }

    private void OnMainPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // pass through — default vertical scrolling (rows intercept their own wheel)
    }

    // ── shimmer placeholders while fetching ─────────────────────────────────
    private void UpdateShimmers()
    {
        if (_vm.InitialLoading)
        {
            HeroHost.Opacity = 0.25;
            foreach (var row in AllRows())
            {
                if (row.Panel.Children.Count == 0)
                {
                    for (var i = 0; i < 8; i++) row.Panel.Children.Add(new PlaceholderShimmer { Margin = new Thickness(0, 0, 12, 0) });
                    row.Visibility = Visibility.Visible;
                }
            }
            RowsHost.Visibility = Visibility.Visible;
            if (GridPanel.Children.Count == 0)
            {
                for (var i = 0; i < 12; i++) GridPanel.Children.Add(new PlaceholderShimmer { Margin = new Thickness(0, 0, 12, 12) });
            }
            GridHost.Visibility = Visibility.Visible;
        }
        else
        {
            HeroHost.Opacity = 1;
        }
    }

    private IEnumerable<HorizontalRow> AllRows()
    {
        yield return _popularMoviesRow;
        yield return _popularSeriesRow;
        yield return _topRatedMoviesRow;
        yield return _topRatedSeriesRow;
        yield return _newMoviesRow;
        yield return _newSeriesRow;
    }

    // ── tabs ────────────────────────────────────────────────────────────────
    private void UpdateTabVisuals()
    {
        _gridCards = 0; // tab switch resets the grid
        GridPanel.Children.Clear();
        var selectedTab = _vm.Tab;
        // text color only — the sliding pill carries the selection visuals
        TabHome.Foreground = selectedTab == 0 ? Brushes.White : (Brush)FindResource("TextSecondaryBrush");
        TabMovies.Foreground = selectedTab == 1 ? Brushes.White : (Brush)FindResource("TextSecondaryBrush");
        TabSeries.Foreground = selectedTab == 2 ? Brushes.White : (Brush)FindResource("TextSecondaryBrush");
        MoveTabIndicator(animate: _tabIndicatorArmed);

        var home = _vm.Tab == 0;
        var movies = _vm.Tab == 1;
        // rows visibility by tab
        _popularMoviesRow.Visibility = home || movies ? Vis(_vm.TopMovies.Count) : Visibility.Collapsed;
        _popularSeriesRow.Visibility = home || _vm.Tab == 2 ? Vis(_vm.TopSeries.Count) : Visibility.Collapsed;
        _topRatedMoviesRow.Visibility = home || movies ? Vis(_vm.TopRatedMovies.Count) : Visibility.Collapsed;
        _topRatedSeriesRow.Visibility = home || _vm.Tab == 2 ? Vis(_vm.TopRatedSeries.Count) : Visibility.Collapsed;
        _newMoviesRow.Visibility = home || movies ? Vis(_vm.NewMovies.Count) : Visibility.Collapsed;
        _newSeriesRow.Visibility = home || _vm.Tab == 2 ? Vis(_vm.NewSeries.Count) : Visibility.Collapsed;
        RowsHost.Visibility = AnyRowVisible() ? Visibility.Visible : Visibility.Collapsed;

        if (_vm.GridItems.Count == 0) _vm.LoadMoreGrid();
    }

    private bool _tabIndicatorArmed;

    /// <summary>Slide the selection pill under the active tab (snap on first
    /// layout, animate on selection changes — position via TranslatePoint so
    /// it survives any margins/padding).</summary>
    private void MoveTabIndicator(bool animate)
    {
        try
        {
            var tab = _vm.Tab switch { 1 => (FrameworkElement)TabMovies, 2 => (FrameworkElement)TabSeries, _ => TabHome };
            if (tab.ActualWidth <= 0)
            {
                // not measured yet — snap once layout settles
                void OnLoadedOnce(object? s, EventArgs e)
                {
                    tab.Loaded -= OnLoadedOnce;
                    Dispatcher.BeginInvoke(() => MoveTabIndicator(false));
                }
                tab.Loaded += OnLoadedOnce;
                return;
            }
            var host = (FrameworkElement)TabIndicator.Parent!;
            var x = tab.TranslatePoint(new Point(0, 0), host).X;
            TabIndicator.Width = tab.ActualWidth;
            var move = (TranslateTransform)TabIndicator.RenderTransform;
            if (!animate)
            {
                move.BeginAnimation(TranslateTransform.XProperty, null);
                move.X = x;
            }
            else
            {
                move.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(move.X, x, TimeSpan.FromMilliseconds(190))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            _tabIndicatorArmed = true;
        }
        catch (Exception ex) { AppLog.W("UI", "tab indicator: " + ex.Message); }
    }

    private static Visibility Vis(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private bool AnyRowVisible() => _popularMoviesRow.Visibility == Visibility.Visible
        || _popularSeriesRow.Visibility == Visibility.Visible
        || _topRatedMoviesRow.Visibility == Visibility.Visible
        || _topRatedSeriesRow.Visibility == Visibility.Visible
        || _newMoviesRow.Visibility == Visibility.Visible
        || _newSeriesRow.Visibility == Visibility.Visible;

    private void OnTabClick(object sender, RoutedEventArgs e)
    {
        Ui.Run(() =>
        {
            var tab = ReferenceEquals(sender, TabHome) ? 0 : ReferenceEquals(sender, TabMovies) ? 1 : 2;
            _vm.SetTab(tab);
        }, "tab click");
    }

    // ── search ──────────────────────────────────────────────────────────────
    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var text = SearchBox.Text;
        Ui.Run(() =>
        {
            SearchHint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _vm.SetSearchText(text);
        }, "search text");
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void UpdateSearchVisibility()
    {
        var active = _vm.SearchQuery.Trim().Length >= 2;
        SearchHost.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        HeroHost.Visibility = active ? Visibility.Collapsed : (_vm.HeroItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed);
        ContinueHost.Visibility = active ? Visibility.Collapsed : (_vm.ContinueWatching.Count > 0 ? Visibility.Visible : Visibility.Collapsed);
        RowsHost.Visibility = active ? Visibility.Collapsed : (AnyRowVisible() ? Visibility.Visible : Visibility.Collapsed);
        GridHost.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        _heroTimer.IsEnabled = !active;
        if (active) SearchHeader.Text = $"Search results · “{_vm.SearchQuery.Trim()}”";
    }

    private void UpdateSearch()
    {
        SearchPanel.Children.Clear();
        var results = _vm.SearchResults;
        SearchEmpty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchEmpty.Text = _vm.Searching ? "Searching…" : "No results.";
        foreach (var entry in results)
        {
            var card = new PosterCard
            {
                PosterUrl = entry.Poster,
                Title = entry.Name,
                Year = YearOf(entry),
                Rating = entry.ImdbRating,
                Margin = new Thickness(0, 0, 12, 12),
            };
            card.Click += (_, _) => Ui.Run(() => _vm.OpenDetails(entry), "open details");
            SearchPanel.Children.Add(card);
        }
        // results cascade in
        if (results.Count > 0) Fx.Stagger(SearchPanel.Children, 0, 30, 200);
    }

    // ── top bar buttons ─────────────────────────────────────────────────────
    private void OnSettingsClick(object sender, RoutedEventArgs e)
        => Ui.Run(() => Services.Navigation.Navigate(new SettingsView(), null), "open settings");

    private void OnLogsClick(object sender, RoutedEventArgs e)
        => Ui.Run(() => Services.Navigation.Navigate(new LogsView(), null), "open logs");

    // ── root keyboard ───────────────────────────────────────────────────────
    private void OnRootKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm.SearchQuery.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
        if (e.Key is Key.Left or Key.Right)
        {
            // focus flow inside rows/grid handles these; fall back to first row
            if (Keyboard.FocusedElement is not PosterCard)
                FocusFlow.HandleHorizontal(GridPanel, e);
        }
    }
}
