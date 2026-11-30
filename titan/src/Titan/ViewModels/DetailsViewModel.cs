using Titan.Data;
using Titan.Services;
using Titan.UI;
using Titan.Util;

namespace Titan.ViewModels;

/// <summary>
/// Details screen state (DetailsViewModel.kt port): Cinemeta details, watch
/// progress, watched-episode set, selected season + provider choice, and the
/// resume-aware Play action (first-unwatched episode for series).
/// </summary>
public class DetailsViewModel : ObservableBase
{
    private bool _loading = true;
    private string? _error;
    private MediaDetails? _details;
    private int _selectedSeason = 1;
    private ProviderId? _provider;
    private WatchProgress? _movieProgress;
    private HashSet<string> _watchedEpisodes = new();
    private Dictionary<string, WatchProgress> _episodeProgress = new();

    public bool Loading { get => _loading; private set => SetProperty(ref _loading, value); }
    public string? Error { get => _error; private set => SetProperty(ref _error, value); }
    public MediaDetails? Details
    {
        get => _details;
        private set
        {
            if (SetProperty(ref _details, value)) { Rise(nameof(EpisodesForSeason)); }
        }
    }
    public int SelectedSeason { get => _selectedSeason; set { if (SetProperty(ref _selectedSeason, value)) Rise(nameof(EpisodesForSeason)); } }
    public ProviderId? Provider { get => _provider; private set => SetProperty(ref _provider, value); }
    public WatchProgress? MovieProgress { get => _movieProgress; private set { if (SetProperty(ref _movieProgress, value)) Rise(nameof(PlayLabel)); } }
    public HashSet<string> WatchedEpisodes { get => _watchedEpisodes; private set => SetProperty(ref _watchedEpisodes, value); }
    public Dictionary<string, WatchProgress> EpisodeProgress { get => _episodeProgress; private set => SetProperty(ref _episodeProgress, value); }

    public bool IsSeries => Details?.Kind == MediaKind.Series;
    public long MovieResumeMs => MovieProgress?.PositionMs > 30_000 ? (long)MovieProgress!.PositionMs : 0;

    public List<EpisodeInfo> EpisodesForSeason
        => Details?.Episodes.Where(e => e.Season == SelectedSeason).OrderBy(e => e.Number).ToList() ?? new List<EpisodeInfo>();

    /// <summary>The episode the big Play button should start (first unwatched).
    /// Kotlin port: first episode of each season (≥1) until one is unwatched;
    /// fallback = first episode of the first regular season.</summary>
    public EpisodeInfo? NextEpisode
    {
        get
        {
            var d = Details;
            if (d is null || d.Kind != MediaKind.Series) return null;
            var seasons = d.Seasons.Where(s => s >= 1).OrderBy(s => s).ToList();
            var firstRegular = seasons.FirstOrDefault();
            foreach (var s in seasons)
            {
                var candidate = d.Episodes.Where(e => e.Season == s).OrderBy(e => e.Number).FirstOrDefault();
                if (candidate is not null && !WatchedEpisodes.Contains(WatchedKey(candidate))) return candidate;
            }
            return d.Episodes.Where(e => e.Season == firstRegular).OrderBy(e => e.Number).FirstOrDefault()
                   ?? d.Episodes.FirstOrDefault();
        }
    }

    private static string WatchedKey(EpisodeInfo e) => $"{e.Season}:{e.Number}";

    /// <summary>Big button label: "Resume (1h 12m)" / "Play movie" / "Play S1 E4".</summary>
    public string PlayLabel
    {
        get
        {
            var d = Details;
            if (d is null) return "Play";
            if (d.Kind != MediaKind.Series)
                return MovieResumeMs > 0 ? $"Resume ({Ui.TimeResume(MovieResumeMs)})" : "Play movie";
            var next = NextEpisode;
            return next is null ? "Play" : $"Play S{next.Season} E{next.Number}";
        }
    }

    /// <summary>Loads details + progress (guarded, never blocks UI).</summary>
    public void Load(string imdbId, MediaKind kind)
    {
        if (Details?.ImdbId == imdbId) return;
        Loading = true;
        Error = null;
        Ui.Async(async () =>
        {
            var details = await Cinemeta.DetailsAsync(imdbId, kind).ConfigureAwait(true);
            if (details is null)
            {
                Loading = false;
                Error = $"Couldn't load details for {imdbId}";
                AppLog.W("Details", "no details for " + imdbId);
                return;
            }
            Details = details;
            SelectedSeason = details.Seasons.Where(s => s >= 1).OrderBy(s => s).FirstOrDefault() is int sr && sr > 0 ? sr : 1;

            var store = ProgressStore.Current;
            WatchProgress? progress = null;
            HashSet<string> watched = new();
            var epProgress = new Dictionary<string, WatchProgress>();
            try
            {
                if (details.Kind != MediaKind.Series)
                {
                    progress = store.Get(imdbId, 0, 0) ?? store.Get(imdbId, -1, -1);
                }
                foreach (var ep in details.Episodes)
                {
                    try
                    {
                        if (store.IsWatched(ep)) watched.Add(WatchedKey(ep));
                        var p = store.Get(imdbId, ep.Season, ep.Number);
                        if (p is not null) epProgress[WatchedKey(ep)] = p;
                    }
                    catch (Exception ex) { AppLog.W("Details", "progress probe failed for ep: " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                AppLog.E("Details", "progress lookups failed", ex);
            }
            MovieProgress = progress;
            WatchedEpisodes = watched;
            EpisodeProgress = epProgress;
            Loading = false;
        }, "details load");
    }

    public void SetSeason(int season) => SelectedSeason = season;

    public void SetProvider(ProviderId? provider) => Provider = provider;

    // ── play actions ─────────────────────────────────────────────────────────
    public void PlayPrimary(bool startOver = false)
    {
        var d = Details;
        if (d is null) return;
        Ui.Run(() =>
        {
            if (d.Kind != MediaKind.Series)
            {
                if (startOver)
                {
                    // reset stored position → controller auto-resume finds none → fresh start
                    try
                    {
                        ProgressStore.Current.Save(new WatchProgress
                        {
                            ImdbId = d.ImdbId, Type = MediaKind.Movie, Season = 0, Episode = 0,
                            PositionMs = 0, DurationMs = MovieProgress?.DurationMs ?? 0,
                            Title = d.Name, Poster = d.Poster, UpdatedAt = DateTime.UtcNow,
                        });
                    }
                    catch (Exception ex) { AppLog.W("Details", "start-over reset failed", ex); }
                }
                var view = new Views.PlayerView();
                Services.Navigation.Navigate(view, new PlayerLaunch
                {
                    Details = d,
                    Season = -1,
                    Episode = -1,
                    ForcedProvider = Provider,
                    StartOver = startOver,
                });
            }
            else
            {
                var next = NextEpisode;
                var view = new Views.PlayerView();
                Services.Navigation.Navigate(view, new PlayerLaunch
                {
                    Details = d,
                    Season = next?.Season ?? 1,
                    Episode = next?.Number ?? 1,
                    ForcedProvider = Provider,
                });
            }
        }, "play primary");
    }

    public void PlayEpisode(EpisodeInfo ep)
    {
        var d = Details;
        if (d is null) return;
        Ui.Run(() =>
        {
            var view = new Views.PlayerView();
            Services.Navigation.Navigate(view, new PlayerLaunch
            {
                Details = d,
                Season = ep.Season,
                Episode = ep.Number,
                ForcedProvider = Provider,
            });
        }, "play episode");
    }

    public long EpisodeStartAtMs(EpisodeInfo ep)
        => EpisodeProgress.TryGetValue($"{ep.Season}:{ep.Number}", out var p) && p.PositionMs > 30_000
            ? (long)p.PositionMs : 0;

    public WatchProgress? ProgressFor(EpisodeInfo ep)
        => EpisodeProgress.TryGetValue($"{ep.Season}:{ep.Number}", out var p) ? p : null;

    public bool IsWatched(EpisodeInfo ep) => WatchedEpisodes.Contains($"{ep.Season}:{ep.Number}");
}
