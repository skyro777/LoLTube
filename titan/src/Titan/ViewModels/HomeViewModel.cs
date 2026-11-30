using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Threading;
using Titan.Data;
using Titan.Services;
using Titan.UI;
using Titan.Util;

namespace Titan.ViewModels;

// ─────────────────────────────────────────────────────────────────────────────
// Observable base (MVVM-lite).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Minimal INotifyPropertyChanged helper shared by the view models.</summary>
public abstract class ObservableBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Rise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name ?? ""));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name ?? ""));
        return true;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// CinemetaRows — the six home catalog feeds + genre grid paging.
// The shared Titan.Data.Cinemeta contract surface covers search/details;
// these extra catalog variants (spec §5.1, verbatim endpoints) live here so
// the Home rows work regardless of the data layer's catalog shape.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Cinemeta catalog variants (endpoints verbatim from spec §5.1).</summary>
internal static class CinemetaRows
{
    private const string Base = "https://v3-cinemeta.strem.io";
    internal static readonly string[] Genres =
    {
        "Action", "Adventure", "Animation", "Comedy", "Crime", "Documentary", "Drama",
        "Family", "Fantasy", "History", "Horror", "Music", "Mystery", "Romance",
        "Sci-Fi", "Thriller", "War", "Western",
    };

    private static readonly HttpClient Http = BuildClient();

    private static HttpClient BuildClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8),
        };
        var c = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }
        catch (Exception ex) { AppLog.W("Home", "UA setup: " + ex.Message); }
        return c;
    }

    private static string Type(MediaKind kind) => kind == MediaKind.Series ? "series" : "movie";

    private static async Task<string?> GetStringAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            return await Http.GetStringAsync(url, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.W("Home", "catalog request failed: " + url + " — " + ex.Message);
            return null;
        }
    }

    /// <summary>catalogId `top` — popular.</summary>
    public static Task<List<CatalogEntry>> PopularAsync(MediaKind kind)
        => FetchAsync($"{Base}/catalog/{Type(kind)}/top.json");

    /// <summary>catalogId `imdbRating` — top rated.</summary>
    public static Task<List<CatalogEntry>> TopRatedAsync(MediaKind kind)
        => FetchAsync($"{Base}/catalog/{Type(kind)}/imdbRating.json");

    /// <summary>catalogId `year` with genre={YEAR}; falls back to previous year when empty.</summary>
    public static async Task<List<CatalogEntry>> NewReleasesAsync(MediaKind kind)
    {
        var year = DateTime.UtcNow.Year;
        var result = await FetchAsync($"{Base}/catalog/{Type(kind)}/year/genre={year}.json").ConfigureAwait(false);
        if (result.Count == 0)
        {
            result = await FetchAsync($"{Base}/catalog/{Type(kind)}/year/genre={year - 1}.json").ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>Genre grid page: filters = genre={g}&amp;skip={n} joined by &amp; (only non-null parts).</summary>
    public static Task<List<CatalogEntry>> GridAsync(MediaKind kind, string? genre, int skip)
    {
        var filters = new List<string>();
        if (!string.IsNullOrEmpty(genre)) filters.Add("genre=" + Uri.EscapeDataString(genre));
        if (skip > 0) filters.Add("skip=" + skip);
        var suffix = filters.Count > 0 ? "/" + string.Join("&", filters) : "";
        return FetchAsync($"{Base}/catalog/{Type(kind)}/top{suffix}.json");
    }

    private static async Task<List<CatalogEntry>> FetchAsync(string url)
    {
        var body = await GetStringAsync(url).ConfigureAwait(false);
        if (body is null) return new List<CatalogEntry>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("metas", out var metas)) return new List<CatalogEntry>();
            var list = new List<CatalogEntry>();
            foreach (var m in metas.EnumerateArray())
            {
                var entry = ParseMeta(m);
                if (entry is not null) list.Add(entry);
            }
            AppLog.I("Home", $"catalog {url[(url.LastIndexOf('/') + 1)..]} → {list.Count}");
            return list;
        }
        catch (Exception ex)
        {
            AppLog.W("Home", "catalog parse failed: " + ex.Message);
            return new List<CatalogEntry>();
        }
    }

    private static CatalogEntry? ParseMeta(JsonElement m)
    {
        try
        {
            var id = Prop(m, "id") ?? Prop(m, "imdb_id") ?? "";
            if (!id.StartsWith("tt")) return null; // entries filtered to imdb ids
            var type = Prop(m, "type") == "series" ? MediaKind.Series : MediaKind.Movie;
            var imdbId = id.StartsWith("tt") ? id : (Prop(m, "imdb_id") ?? id);
            return new CatalogEntry
            {
                ImdbId = imdbId,
                TmdbId = Prop(m, "moviedb_id") ?? "",
                Kind = type,
                Name = Prop(m, "name") ?? "",
                Poster = Prop(m, "poster") ?? "",
                Background = Prop(m, "background") ?? "",
                ReleaseInfo = Prop(m, "releaseInfo") ?? "",
                ImdbRating = ParseRating(Prop(m, "imdbRating")),
                Genres = ParseGenres(m),
                Description = Prop(m, "description") ?? "",
            };
        }
        catch (Exception ex)
        {
            AppLog.W("Home", "meta parse skipped: " + ex.Message);
            return null;
        }
    }

    private static string? Prop(JsonElement m, string name)
    {
        if (!m.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static double ParseRating(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        return double.TryParse(s, out var d) ? d : 0;
    }

    private static List<string> ParseGenres(JsonElement m)
    {
        if (m.TryGetProperty("genres", out var arr) && arr.ValueKind == JsonValueKind.Array)
            return arr.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString() ?? "").ToList();
        if (m.TryGetProperty("genre", out var single) && single.ValueKind == JsonValueKind.String)
            return new List<string> { single.GetString() ?? "" };
        return new List<string>();
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// HomeViewModel — 7 parallel loads + search debounce + genre grid paging.
// (HomeViewModel.kt port)
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Home state: continue-watching + six catalog rows (popular/top-rated/new for
/// movies and series), hero items from the popular feeds, genre grid with
/// infinite scroll, 350 ms debounced search with a stale-response guard.
/// </summary>
public class HomeViewModel : ObservableBase
{
    private bool _initialLoading = true;
    private List<WatchProgress> _continueWatching = new();
    private List<CatalogEntry> _topMovies = new();
    private List<CatalogEntry> _topSeries = new();
    private List<CatalogEntry> _topRatedMovies = new();
    private List<CatalogEntry> _topRatedSeries = new();
    private List<CatalogEntry> _newMovies = new();
    private List<CatalogEntry> _newSeries = new();
    private List<CatalogEntry> _heroItems = new();
    private int _tab;
    private string? _genre;
    private List<CatalogEntry> _gridItems = new();
    private bool _gridLoading;
    private bool _gridDone;
    private string _searchQuery = "";
    private List<CatalogEntry> _searchResults = new();
    private bool _searching;
    private string? _searchError;

    private int _gridSkip;
    private CancellationTokenSource? _searchCts;
    private long _lastRefreshMs;
    private readonly DispatcherTimer _searchDebounce;

    public HomeViewModel()
    {
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); RunSearch(); };
        Refresh();
    }

    // ── state ─────────────────────────────────────────────────────────────────
    public bool InitialLoading { get => _initialLoading; private set => SetProperty(ref _initialLoading, value); }
    public List<WatchProgress> ContinueWatching { get => _continueWatching; private set => SetProperty(ref _continueWatching, value); }
    public List<CatalogEntry> TopMovies { get => _topMovies; private set => SetProperty(ref _topMovies, value); }
    public List<CatalogEntry> TopSeries { get => _topSeries; private set => SetProperty(ref _topSeries, value); }
    public List<CatalogEntry> TopRatedMovies { get => _topRatedMovies; private set => SetProperty(ref _topRatedMovies, value); }
    public List<CatalogEntry> TopRatedSeries { get => _topRatedSeries; private set => SetProperty(ref _topRatedSeries, value); }
    public List<CatalogEntry> NewMovies { get => _newMovies; private set => SetProperty(ref _newMovies, value); }
    public List<CatalogEntry> NewSeries { get => _newSeries; private set => SetProperty(ref _newSeries, value); }
    public List<CatalogEntry> HeroItems { get => _heroItems; private set => SetProperty(ref _heroItems, value); }
    public int Tab { get => _tab; private set => SetProperty(ref _tab, value); }
    public string? Genre { get => _genre; private set => SetProperty(ref _genre, value); }
    public List<CatalogEntry> GridItems { get => _gridItems; private set => SetProperty(ref _gridItems, value); }
    public bool GridLoading { get => _gridLoading; private set => SetProperty(ref _gridLoading, value); }
    public bool GridDone { get => _gridDone; private set => SetProperty(ref _gridDone, value); }
    public string SearchQuery { get => _searchQuery; private set => SetProperty(ref _searchQuery, value); }
    public List<CatalogEntry> SearchResults { get => _searchResults; private set => SetProperty(ref _searchResults, value); }
    public bool Searching { get => _searching; private set => SetProperty(ref _searching, value); }
    public string? SearchError { get => _searchError; private set => SetProperty(ref _searchError, value); }

    public bool HasSearchResults => SearchQuery.Trim().Length >= 2;

    public MediaKind GridType => Tab == 2 ? MediaKind.Series : MediaKind.Movie;

    // ── refresh: 7 parallel fetches (~1 round-trip instead of 7 sequential) ────
    public void Refresh()
    {
        _lastRefreshMs = Environment.TickCount64;
        InitialLoading = true;
        Ui.Async(async () =>
        {
            var cont = SafeList(() => ProgressStore.Current.ContinueWatching());
            var movies = CinemetaRows.PopularAsync(MediaKind.Movie);
            var series = CinemetaRows.PopularAsync(MediaKind.Series);
            var ratedMovies = CinemetaRows.TopRatedAsync(MediaKind.Movie);
            var ratedSeries = CinemetaRows.TopRatedAsync(MediaKind.Series);
            var newMovies = CinemetaRows.NewReleasesAsync(MediaKind.Movie);
            var newSeries = CinemetaRows.NewReleasesAsync(MediaKind.Series);

            ContinueWatching = cont;
            TopMovies = await movies.ConfigureAwait(true);
            TopSeries = await series.ConfigureAwait(true);
            TopRatedMovies = await ratedMovies.ConfigureAwait(true);
            TopRatedSeries = await ratedSeries.ConfigureAwait(true);
            NewMovies = await newMovies.ConfigureAwait(true);
            NewSeries = await newSeries.ConfigureAwait(true);
            HeroItems = BuildHero(TopMovies, TopSeries);
            InitialLoading = false;
            AppLog.I("Home", "refresh complete");
        }, "home refresh");
    }

    /// <summary>Coming back to Home: refresh when stale, throttled to one per 30 s.</summary>
    public void RefreshIfStale()
    {
        var now = Environment.TickCount64;
        if (TopMovies.Count == 0 || now - _lastRefreshMs > 30_000) Refresh();
    }

    private static List<T> SafeList<T>(Func<List<T>> f)
    {
        try { return f(); }
        catch (Exception ex) { AppLog.E("Home", "list load failed", ex); return new List<T>(); }
    }

    private static List<CatalogEntry> BuildHero(List<CatalogEntry> movies, List<CatalogEntry> series)
    {
        var pool = new List<CatalogEntry>();
        var n = Math.Max(movies.Count, series.Count);
        for (var i = 0; i < n; i++)
        {
            if (i < movies.Count) pool.Add(movies[i]);
            if (i < series.Count) pool.Add(series[i]);
        }
        // hero needs a backdrop; metahub always has one per imdb id
        return pool.Take(8).ToList();
    }

    public static string BackdropOrFallback(CatalogEntry e)
        => !string.IsNullOrWhiteSpace(e.Background)
            ? e.Background
            : $"https://images.metahub.space/background/medium/{e.ImdbId}/img";

    // ── tabs & genre ─────────────────────────────────────────────────────────
    public void SetTab(int tab)
    {
        if (tab == Tab) return;
        Tab = tab;
        if (GridItems.Count == 0) LoadGrid(reset: true);
    }

    public void SetGenre(string? genre)
    {
        Genre = genre;
        LoadGrid(reset: true);
    }

    // ── genre grid paging (skip += max(items, 50); done when empty or > 400) ──
    public void LoadMoreGrid()
    {
        if (GridLoading || GridDone) return;
        LoadGrid(reset: false);
    }

    private void LoadGrid(bool reset)
    {
        if (reset) _gridSkip = 0;
        GridLoading = true;
        var kind = GridType;
        var genre = Genre;
        Ui.Async(async () =>
        {
            var items = await CinemetaRows.GridAsync(kind, genre, _gridSkip).ConfigureAwait(true);
            _gridSkip += Math.Max(items.Count, 50);
            var merged = reset ? items : GridItems.Concat(items).ToList();
            var dedup = merged.DistinctBy(e => e.ImdbId).ToList();
            GridItems = dedup;
            GridLoading = false;
            GridDone = items.Count == 0 || _gridSkip > 400;
            AppLog.I("Home", $"grid {kind}/{genre ?? "-"} → {dedup.Count} items, done={items.Count == 0}");
        }, "grid load");
    }

    // ── search (350 ms debounce + stale-response guard) ───────────────────────
    public void SetSearchText(string query)
    {
        SearchQuery = query;
        SearchError = null;
        _searchDebounce.Stop();
        if (query.Trim().Length < 2)
        {
            SearchResults = new List<CatalogEntry>();
            Searching = false;
            return;
        }
        _searchDebounce.Start();
    }

    private void RunSearch()
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var q = SearchQuery.Trim();
        if (q.Length < 2) return;
        Searching = true;
        Ui.Async(async () =>
        {
            // Primary: Cinemeta — same backend as the home feeds.
            List<CatalogEntry> results = new();
            try { results = await Cinemeta.SearchAsync(q).ConfigureAwait(true); }
            catch (Exception ex) { AppLog.E("Search", "cinemeta search failed", ex); }

            // Fallback: IMDb suggestion endpoint (different CDN, sometimes blocked).
            if (results.Count == 0)
            {
                try { results = await ImdbSuggest.SearchAsync(q).ConfigureAwait(true); }
                catch (Exception ex) { AppLog.E("Search", "imdb suggest failed", ex); }
                if (results.Count == 0) SearchError = "No results (Cinemeta + IMDb suggest)";
            }

            // ignore stale responses if the user kept typing
            if (SearchQuery.Trim() == q && !cts.IsCancellationRequested)
            {
                Searching = false;
                SearchResults = results.Take(40).ToList();
            }
        }, "search");
    }

    // ── commands ─────────────────────────────────────────────────────────────
    public void OpenDetails(CatalogEntry entry)
    {
        Ui.Run(() =>
        {
            var view = new Views.DetailsView();
            Services.Navigation.Navigate(view, entry);
        }, "open details");
    }

    public void OpenContinueWatching(WatchProgress wp)
    {
        Ui.Run(() =>
        {
            var view = new Views.PlayerView();
            Services.Navigation.Navigate(view, new PlayerLaunch
            {
                FromProgress = wp,
                Season = wp.Season,
                Episode = wp.Episode,
                ForcedProvider = null,
            });
        }, "open continue");
    }

    /// <summary>Removes an entry from Continue Watching (position reset → filter drops it).</summary>
    public void RemoveContinue(WatchProgress wp)
    {
        Ui.Async(async () =>
        {
            await Task.Delay(0).ConfigureAwait(true);
            try
            {
                ProgressStore.Current.Save(new WatchProgress
                {
                    ImdbId = wp.ImdbId,
                    Type = wp.Type,
                    Season = wp.Season,
                    Episode = wp.Episode,
                    PositionMs = 0, // < 30 s threshold → filtered out of Continue Watching
                    DurationMs = wp.DurationMs,
                    Title = wp.Title,
                    EpisodeName = wp.EpisodeName,
                    Poster = wp.Poster,
                    UpdatedAt = DateTime.UtcNow,
                });
                ContinueWatching = ProgressStore.Current.ContinueWatching().ToList();
            }
            catch (Exception ex)
            {
                AppLog.E("Home", "remove continue failed", ex);
            }
        }, "remove continue");
    }
}

/// <summary>Navigation payload for the player (contract §3 I-4 UI).</summary>
public sealed class PlayerLaunch
{
    public MediaDetails? Details { get; set; }
    /// <summary>Direct play from Continue Watching without a details stop.</summary>
    public WatchProgress? FromProgress { get; set; }
    public int Season { get; set; } = -1;   // −1 = movie
    public int Episode { get; set; } = -1;
    public ProviderId? ForcedProvider { get; set; }
    public bool StartOver { get; set; }
}
