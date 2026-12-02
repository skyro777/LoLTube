using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Titan.Data;
using Titan.Services;
using Titan.UI;
using Titan.Util;
using Titan.ViewModels;

namespace Titan.Views;

/// <summary>
/// Details screen (DetailsScreen.kt port): 352-height Ken-Burns backdrop with
/// straddling poster + logo/title + meta chips, expandable description,
/// Cast/Director/Awards, resume-aware Play section with provider dropdown and
/// "Start over", season chips + episode list with watched marks/progress.
/// </summary>
public partial class DetailsView : UserControl, INavigationAware
{
    private readonly DetailsViewModel _vm = new();
    private bool _descriptionExpanded;

    public DetailsView()
    {
        InitializeComponent();
        // resolution/DPI adaptive zoom — applies to this whole view
        UiScale.Apply((Grid)Content);

        // Ken-Burns slow zoom on the backdrop (render-transform only — 60 fps)
        var zoom = new ScaleTransform(1, 1);
        BackdropImage.RenderTransform = zoom;
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 1.08, TimeSpan.FromSeconds(18))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        });
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 1.08, TimeSpan.FromSeconds(18))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        });

        PosterImage.Clip = Ui.RoundedClip(176, 264, 12);

        _vm.PropertyChanged += OnVmChanged;
        Loaded += (_, _) => Ui.Run(() => Focus(), "details focus");
    }

    public void OnNavigatedTo(object? param)
    {
        Ui.Run(() =>
        {
            switch (param)
            {
                case CatalogEntry entry:
                    _vm.Load(entry.ImdbId, entry.Kind);
                    break;
                case WatchProgress wp:
                    _vm.Load(wp.ImdbId, wp.Type);
                    break;
                case MediaDetails md:
                    _vm.Load(md.ImdbId, md.Kind);
                    break;
            }
        }, "details navigate");
    }

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        Ui.Run(() =>
        {
            switch (e.PropertyName)
            {
                case nameof(DetailsViewModel.Loading):
                case nameof(DetailsViewModel.Error):
                    UpdateLoading();
                    break;
                case nameof(DetailsViewModel.Details):
                case nameof(DetailsViewModel.MovieProgress):
                    RenderDetails();
                    break;
                case nameof(DetailsViewModel.SelectedSeason):
                    RenderSeasonChips();
                    RenderEpisodes();
                    break;
                case nameof(DetailsViewModel.PlayLabel):
                    UpdatePlayButton();
                    break;
            }
        }, "details vm update: " + e.PropertyName);
    }

    private void UpdateLoading()
    {
        if (_vm.Loading)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            LoadingText.Text = "Loading…";
            LoadingSpinner.ShowNow();
        }
        else if (_vm.Error is not null)
        {
            LoadingOverlay.Visibility = Visibility.Visible;
            LoadingSpinner.Hide();
            LoadingText.Text = _vm.Error;
        }
        else
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            LoadingSpinner.Hide();
        }
    }

    // ── main render ──────────────────────────────────────────────────────────
    private void RenderDetails()
    {
        var d = _vm.Details;
        if (d is null) return;

        // backdrop + poster + logo/title
        Ui.Async(async () =>
        {
            var backdropUrl = !string.IsNullOrWhiteSpace(d.Background)
                ? d.Background
                : $"https://images.metahub.space/background/medium/{d.ImdbId}/img";
            var src = await ImageCache.GetAsync(backdropUrl, 0).ConfigureAwait(true);
            if (src is not null) ImageCache.ApplyWithFade(BackdropImage, src);
        }, "details backdrop");

        Ui.Async(async () =>
        {
            var posterUrl = !string.IsNullOrWhiteSpace(d.Poster)
                ? d.Poster
                : $"https://images.metahub.space/poster/medium/{d.ImdbId}/img";
            var src = await ImageCache.GetAsync(posterUrl, 400).ConfigureAwait(true);
            if (src is not null) ImageCache.ApplyWithFade(PosterImage, src);
        }, "details poster");

        if (!string.IsNullOrWhiteSpace(d.Logo))
        {
            LogoImage.Visibility = Visibility.Visible;
            TitleText.Visibility = Visibility.Collapsed;
            Ui.Async(async () =>
            {
                var src = await ImageCache.GetAsync(d.Logo, 0).ConfigureAwait(true);
                if (src is not null)
                {
                    ImageCache.ApplyWithFade(LogoImage, src);
                    LogoImage.Stretch = Stretch.Uniform;
                }
            }, "details logo");
        }
        else
        {
            LogoImage.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Visible;
            TitleText.Text = d.Name;
        }

        // meta chips: year · runtime · rating · genres
        MetaChips.Children.Clear();
        if (!string.IsNullOrEmpty(d.ReleaseInfo)) MetaChips.Children.Add(new Chip(d.ReleaseInfo, highlight: true));
        if (!string.IsNullOrEmpty(d.Runtime)) MetaChips.Children.Add(new Chip(d.Runtime));
        if (d.ImdbRating > 0) MetaChips.Children.Add(new Chip("★ " + d.ImdbRating.ToString("0.0"), highlight: true));
        foreach (var g in d.Genres.Take(4)) MetaChips.Children.Add(new Chip(g));
        foreach (var child in MetaChips.Children) if (child is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 8, 8);

        // description (expandable to 3 lines + "more")
        _descriptionExpanded = false;
        DescriptionText.Text = d.Description;
        DescriptionText.MaxHeight = 66;
        MoreButton.Visibility = string.IsNullOrEmpty(d.Description) ? Visibility.Collapsed : Visibility.Visible;
        MoreButton.Content = "more";

        // cast / director / awards
        PeopleHost.Children.Clear();
        AddPeopleLine("Cast", d.Cast);
        AddPeopleLine("Director", d.Director);
        AddPeopleLine("Awards", d.Awards);

        // play section
        BuildProviderBox(d.Kind);
        UpdatePlayButton();
        StartOverButton.Visibility = d.Kind == MediaKind.Movie && _vm.MovieResumeMs > 0 ? Visibility.Visible : Visibility.Collapsed;

        // episodes
        EpisodesHost.Visibility = d.Kind == MediaKind.Series ? Visibility.Visible : Visibility.Collapsed;
        RenderSeasonChips();
        RenderEpisodes();
    }

    private void AddPeopleLine(string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
        var bold = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            Width = 90,
        };
        var text = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 760,
        };
        panel.Children.Add(bold);
        panel.Children.Add(text);
        PeopleHost.Children.Add(panel);
    }

    private void UpdatePlayButton()
    {
        PlayButton.Content = new TextBlock
        {
            Text = _vm.PlayLabel,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
        };
    }

    // provider dropdown: "Auto (Vidfast first)" series / "Auto (Vidcore first)" movies
    private void BuildProviderBox(MediaKind kind)
    {
        var autoLabel = kind == MediaKind.Series ? "Auto (Vidfast first)" : "Auto (Vidcore first)";
        ProviderBox.Items.Clear();
        ProviderBox.Items.Add(autoLabel);
        ProviderBox.Items.Add("Vidfast");
        ProviderBox.Items.Add("Vidcore");
        ProviderBox.Items.Add("Mapple");
        ProviderBox.SelectedIndex = 0;
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        Ui.Run(() =>
        {
            var idx = ProviderBox.SelectedIndex;
            _vm.SetProvider(idx switch
            {
                1 => ProviderId.Vidfast,
                2 => ProviderId.Vidcore,
                3 => ProviderId.Mapple,
                _ => null,
            });
        }, "provider changed");
    }

    private void OnPlayClick(object sender, RoutedEventArgs e) => Ui.Run(() => _vm.PlayPrimary(), "play click");

    private void OnStartOverClick(object sender, RoutedEventArgs e) => Ui.Run(() => _vm.PlayPrimary(startOver: true), "start over");

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        Ui.Run(() =>
        {
            _descriptionExpanded = !_descriptionExpanded;
            // animate the reveal instead of snapping MaxHeight
            var to = _descriptionExpanded ? double.PositiveInfinity : 66;
            try
            {
                if (_descriptionExpanded)
                {
                    // measure the full height first, then animate to it
                    DescriptionText.MaxHeight = double.PositiveInfinity;
                    DescriptionText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    var full = DescriptionText.DesiredSize.Height;
                    DescriptionText.BeginAnimation(TextBlock.MaxHeightProperty,
                        new DoubleAnimation(66, Math.Max(66, full), TimeSpan.FromMilliseconds(220))
                        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                }
                else
                {
                    DescriptionText.BeginAnimation(TextBlock.MaxHeightProperty, null);
                    DescriptionText.MaxHeight = 66;
                    DescriptionText.BeginAnimation(TextBlock.MaxHeightProperty,
                        new DoubleAnimation(DescriptionText.ActualHeight, 66, TimeSpan.FromMilliseconds(180))
                        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
                }
            }
            catch { DescriptionText.MaxHeight = to; }
            MoreButton.Content = _descriptionExpanded ? "less" : "more";
        }, "description toggle");
    }

    // ── episodes ─────────────────────────────────────────────────────────────
    private void RenderSeasonChips()
    {
        SeasonChips.Children.Clear();
        var d = _vm.Details;
        if (d is null || d.Kind != MediaKind.Series) return;
        foreach (var season in d.Seasons.Where(s => s >= 1).OrderBy(s => s))
        {
            var selected = season == _vm.SelectedSeason;
            var bd = new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(16, 6, 16, 7),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(selected
                    ? Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A)
                    : Color.FromArgb(0xE6, 0x1A, 0x1D, 0x2E)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xE6, 0x2A, 0x2D, 0x42)),
                BorderThickness = new Thickness(1),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1, 1),
                Child = new TextBlock
                {
                    Text = $"Season {season}",
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                },
            };
            if (selected)
            {
                bd.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x5D, 0xFF));
            }
            Fx.HoverScale(bd, 1.05, 110);
            Fx.Press(bd, 0.94, 60, 220);
            var s = season;
            bd.MouseLeftButtonUp += (_, _) => Ui.Run(() => _vm.SetSeason(s), "season select");
            SeasonChips.Children.Add(bd);
        }
    }

    private void RenderEpisodes()
    {
        EpisodeList.Children.Clear();
        var d = _vm.Details;
        if (d is null || d.Kind != MediaKind.Series) return;
        foreach (var ep in _vm.EpisodesForSeason) EpisodeList.Children.Add(BuildEpisodeRow(ep, d));
    }

    private UIElement BuildEpisodeRow(EpisodeInfo ep, MediaDetails d)
    {
        const int tw = 144, th = 81;
        var watched = _vm.IsWatched(ep);
        var progress = _vm.ProgressFor(ep);
        var startMs = _vm.EpisodeStartAtMs(ep);

        var root = new Grid { Margin = new Thickness(0, 0, 0, 10), Cursor = Cursors.Hand, Focusable = true };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(tw) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.MouseLeftButtonUp += (_, _) => Ui.Run(() => _vm.PlayEpisode(ep), "episode play");
        root.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Ui.Run(() => _vm.PlayEpisode(ep), "episode play"); e.Handled = true; } };

        // hover/press micro-interactions (the row now FEELS interactive)
        var hoverTint = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0x14, 0x16, 0x2A)),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        var accentBar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(-6, 2, 0, 2),
            Background = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC)),
            Opacity = 0,
            IsHitTestVisible = false,
        };
        Grid.SetColumnSpan(hoverTint, 2);
        Grid.SetColumnSpan(accentBar, 2);
        root.Children.Add(hoverTint);
        root.Children.Add(accentBar);

        // thumb with progress + watched mark
        var thumbHost = new Grid { Width = tw, Height = th };
        var thumbBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
        };
        var thumbClip = new Grid { Clip = Ui.RoundedClip(tw, th, 8) };
        var img = new Image { Stretch = Stretch.UniformToFill };
        thumbClip.Children.Add(img);
        Ui.Async(async () =>
        {
            var url = !string.IsNullOrWhiteSpace(ep.Thumbnail)
                ? ep.Thumbnail
                : !string.IsNullOrWhiteSpace(d.Poster) ? d.Poster : "";
            if (url.Length == 0) return;
            var src = await ImageCache.GetAsync(url, 100).ConfigureAwait(true);
            if (src is not null) ImageCache.ApplyWithFade(img, src);
        }, "episode thumb");

        // episode progress bar over the thumb
        if (progress is not null && progress.DurationMs > 0)
        {
            var track = new Border
            {
                Height = 3,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            };
            var fill = new Border
            {
                Height = 3,
                Width = Math.Max(3, tw * Math.Clamp(progress.PositionMs / progress.DurationMs, 0, 1)),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = GradientUtil.Grad(Color.FromRgb(0x4A, 0x5D, 0xFF), Color.FromRgb(0x8A, 0x3F, 0xFC)),
            };
            thumbClip.Children.Add(track);
            thumbClip.Children.Add(fill);
        }
        if (watched)
        {
            var mark = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(999),
                Margin = new Thickness(6, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x3A, 0x3F, 0x6A)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x5B, 0x6E, 0xFF)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "✓",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            thumbClip.Children.Add(mark);
        }
        thumbBorder.Child = thumbClip;
        thumbHost.Children.Add(thumbBorder);
        Grid.SetColumn(thumbHost, 0);
        root.Children.Add(thumbHost);

        // hover: tint fades in, thumb lifts, accent bar appears; press: squash
        root.MouseEnter += (_, _) => Ui.Run(() =>
        {
            hoverTint.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            accentBar.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            if (thumbBorder.RenderTransform is ScaleTransform sc)
            {
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 1.04, TimeSpan.FromMilliseconds(140)));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 1.04, TimeSpan.FromMilliseconds(140)));
            }
            thumbBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0x5D, 0xFF));
        }, "episode hover in");
        root.MouseLeave += (_, _) => Ui.Run(() =>
        {
            hoverTint.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            accentBar.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)));
            if (thumbBorder.RenderTransform is ScaleTransform sc)
            {
                sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
                sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(140)));
            }
            thumbBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36));
        }, "episode hover out");
        Fx.Press(root, 0.985, 60, 200);

        // text side
        var textPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        Grid.SetColumn(textPanel, 1);
        root.Children.Add(textPanel);

        var name = new TextBlock
        {
            Text = $"{ep.Number}. {ep.Name}",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = watched
                ? new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5))
                : new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        textPanel.Children.Add(name);

        var metaBits = new List<string> { $"S{ep.Season}E{ep.Number}" };
        if (!string.IsNullOrEmpty(ep.FirstAired)) metaBits.Add(ep.FirstAired);
        if (ep.RuntimeMin > 0) metaBits.Add($"{ep.RuntimeMin}m");
        if (ep.Rating > 0) metaBits.Add(ep.Rating.ToString("0.0"));
        var meta = new TextBlock
        {
            Text = string.Join(" · ", metaBits),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            Margin = new Thickness(0, 2, 0, 0),
        };
        textPanel.Children.Add(meta);

        // episode overview (2-line, Android parity — was missing entirely)
        if (!string.IsNullOrWhiteSpace(ep.Overview))
        {
            var overview = new TextBlock
            {
                Text = ep.Overview,
                FontSize = 11.5,
                FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
                Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 32,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0),
                Opacity = 0.85,
            };
            textPanel.Children.Add(overview);
        }

        if (startMs > 0)
        {
            var resume = new TextBlock
            {
                Text = "Resume " + Ui.TimeResume(startMs),
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0xC4, 0xFF)),
                Margin = new Thickness(0, 2, 0, 0),
            };
            textPanel.Children.Add(resume);
        }
        return root;
    }

    // ── chrome ───────────────────────────────────────────────────────────────
    private void OnBackClick(object sender, RoutedEventArgs e) => Ui.Run(Services.Navigation.Back, "details back");

    private void OnRootKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Services.Navigation.Back();
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            FocusFlow.HandleHorizontal(EpisodeList, e);
        }
    }
}
