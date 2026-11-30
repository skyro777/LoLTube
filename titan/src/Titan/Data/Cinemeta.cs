using System.Text.Json;
using Titan.Util;

namespace Titan.Data;

/// <summary>
/// Cinemeta (Stremio's public metadata API) — keyless catalog &amp; details.
/// Port of com.loltube.app.data.Cinemeta. Endpoints verified live:
/// /catalog/{type}/{catalogId}[/genre=X&amp;skip=N].json, /meta/{type}/{imdb}.json.
/// Catalog ids in use: top (Popular), imdbRating (Top Rated), year (New Releases —
/// genre=YEAR is required there). Every meta carries `moviedb_id` (TMDB id) which
/// the Mapple provider needs.
/// </summary>
public static class Cinemeta
{
    private const string Base = "https://v3-cinemeta.strem.io";

    /// <summary>Cinemeta's catalog page size — one page == one `skip` step of 100.</summary>
    private const int PageSize = 100;

    /// <summary>Metahub poster fallback (images.metahub.space ships no cache headers).</summary>
    private static string PosterFallback(string imdbId) =>
        $"https://images.metahub.space/poster/medium/{imdbId}/img";

    private static string Type(MediaKind kind) => kind == MediaKind.Series ? "series" : "movie";
    private static string OtherType(MediaKind kind) => kind == MediaKind.Series ? "movie" : "series";

    // ─────────────────────────────────────────────────────────────────────────────
    // Catalog / search
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Browse a catalog page (0-based; page 0 == no skip filter). catalogId "top"
    /// (Popular), genre=null. Pagination = Cinemeta's `skip` param (page × 100).
    /// </summary>
    public static Task<List<CatalogEntry>> CatalogAsync(MediaKind kind, int page) =>
        CatalogAsync(kind, genre: null, skip: Math.Max(0, page) * PageSize, catalogId: "top");

    /// <summary>Highest-rated titles of a type (the "Featured" catalog, catalogId imdbRating).</summary>
    public static Task<List<CatalogEntry>> TopRatedAsync(MediaKind kind) =>
        CatalogAsync(kind, genre: null, skip: 0, catalogId: "imdbRating");

    /// <summary>
    /// New releases of a type for the current year (Cinemeta's "year" catalog — the
    /// genre parameter carries the YEAR there). Early in a year the feed can still be
    /// thin, so it falls back to last year.
    /// </summary>
    public static async Task<List<CatalogEntry>> NewReleasesAsync(MediaKind kind)
    {
        var year = DateTime.UtcNow.Year;
        var cur = await CatalogAsync(kind, genre: year.ToString(), skip: 0, catalogId: "year").ConfigureAwait(false);
        if (cur.Count > 0) return cur;
        return await CatalogAsync(kind, genre: (year - 1).ToString(), skip: 0, catalogId: "year").ConfigureAwait(false);
    }

    /// <summary>
    /// Core catalog fetch (Kotlin Cinemeta.catalog): filters = [genre={g}] + [skip={n}]
    /// joined by &amp; — only the non-null parts; the bare form when none.
    /// </summary>
    public static async Task<List<CatalogEntry>> CatalogAsync(
        MediaKind kind, string? genre, int skip, string catalogId = "top")
    {
        var type = Type(kind);
        try
        {
            var filters = new List<string>();
            if (!string.IsNullOrEmpty(genre)) filters.Add("genre=" + Uri.EscapeDataString(genre));
            if (skip > 0) filters.Add("skip=" + skip);
            var url = filters.Count == 0
                ? $"{Base}/catalog/{type}/{catalogId}.json"
                : $"{Base}/catalog/{type}/{catalogId}/{string.Join("&", filters)}.json";
            var body = await GetAsync(url).ConfigureAwait(false);
            return ParseEntries(body, type);
        }
        catch (OperationCanceledException)
        {
            throw; // cancelled searches (user kept typing) are not errors
        }
        catch (Exception ex)
        {
            AppLog.E("Cinemeta", $"catalog {catalogId}/{type} failed: {ex.Message}");
            return new List<CatalogEntry>();
        }
    }

    /// <summary>
    /// Full-text search across movies and series (Cinemeta's own search catalog).
    /// Both types fetched, merged, dedup by imdbId, rating desc, take 40.
    /// </summary>
    public static async Task<List<CatalogEntry>> SearchAsync(string query)
    {
        var q = query.Trim();
        if (q.Length < 2) return new List<CatalogEntry>();
        var enc = Uri.EscapeDataString(q);
        try
        {
            var movies = await FetchMetasAsync($"{Base}/catalog/movie/top/search={enc}.json", "movie").ConfigureAwait(false);
            var series = await FetchMetasAsync($"{Base}/catalog/series/top/search={enc}.json", "series").ConfigureAwait(false);
            return movies.Concat(series)
                .DistinctBy(e => e.ImdbId)
                .OrderByDescending(e => e.ImdbRating)
                .Take(40)
                .ToList();
        }
        catch (OperationCanceledException)
        {
            throw; // cancelled searches (user kept typing) are not errors
        }
        catch (Exception ex)
        {
            AppLog.E("Cinemeta", $"search '{q}' failed: {ex.Message}");
            return new List<CatalogEntry>();
        }
    }

    private static async Task<List<CatalogEntry>> FetchMetasAsync(string url, string fallbackType)
    {
        try
        {
            var body = await GetAsync(url).ConfigureAwait(false);
            return ParseEntries(body, fallbackType);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.E("Cinemeta", $"fetch failed: {ex.Message}");
            return new List<CatalogEntry>();
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Meta / details
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Full metadata (details + episode list for series). metaAnyType semantics
    /// (spec §5.1): tries the claimed type, then the other — the DB type is
    /// sometimes wrong.
    /// </summary>
    public static async Task<MediaDetails?> DetailsAsync(string imdbId, MediaKind kind)
    {
        var primary = await MetaAsync(imdbId, Type(kind)).ConfigureAwait(false);
        if (primary is not null) return primary;
        return await MetaAsync(imdbId, OtherType(kind)).ConfigureAwait(false);
    }

    /// <summary>Full metadata for a claimed Cinemeta type ("movie"/"series").</summary>
    public static async Task<MediaDetails?> MetaAsync(string imdbId, string type)
    {
        try
        {
            var body = await GetAsync($"{Base}/meta/{type}/{imdbId}.json").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
                return null;
            return ToDetails(meta, type);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.E("Cinemeta", $"meta failed for {imdbId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Probe the TMDB id for an imdb id (used by the Mapple provider).</summary>
    public static async Task<string?> TmdbIdAsync(string imdbId, MediaKind kind)
    {
        var meta = await DetailsAsync(imdbId, kind).ConfigureAwait(false);
        return meta?.TmdbId;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // JSON helpers (tolerant — numbers-as-strings, missing keys, wrong shapes)
    // ─────────────────────────────────────────────────────────────────────────────

    private static async Task<string> GetAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        return await Net.ApiClient.GetStringAsync(url, cts.Token).ConfigureAwait(false);
    }

    /// <summary>Parse a {metas:[…]} response into entries — the elements are
    /// mapped while the JsonDocument is alive (JsonElement access after dispose is UB).</summary>
    private static List<CatalogEntry> ParseEntries(string body, string fallbackType)
    {
        var result = new List<CatalogEntry>();
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("metas", out var metas) || metas.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var m in metas.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) continue;
            var entry = ToEntry(m, fallbackType);
            if (entry is not null) result.Add(entry);
        }
        return result;
    }

    private static CatalogEntry? ToEntry(JsonElement m, string fallbackType)
    {
        try
        {
            var id = Prop(m, "id") ?? "";
            if (!id.StartsWith("tt", StringComparison.Ordinal))
                return null; // entries filtered to imdb ids
            var imdbId = id.StartsWith("tt", StringComparison.Ordinal) ? id : (Prop(m, "imdb_id") ?? id);
            var poster = Prop(m, "poster");
            var genres = ParseGenres(m);
            return new CatalogEntry
            {
                ImdbId = imdbId,
                TmdbId = Prop(m, "moviedb_id") ?? "",
                Kind = ParseKind(Prop(m, "type"), fallbackType),
                Name = Prop(m, "name") ?? "",
                Poster = string.IsNullOrEmpty(poster) ? PosterFallback(imdbId) : poster,
                Background = Prop(m, "background") ?? "",
                ReleaseInfo = Prop(m, "releaseInfo") ?? "",
                ImdbRating = ParseDouble(Prop(m, "imdbRating")),
                Genres = genres,
                Description = Prop(m, "description") ?? "",
            };
        }
        catch (Exception ex)
        {
            AppLog.W("Cinemeta", $"meta parse skipped: {ex.Message}");
            return null;
        }
    }

    private static MediaDetails ToDetails(JsonElement m, string fallbackType)
    {
        var id = Prop(m, "id") ?? "";
        var imdbId = id.StartsWith("tt", StringComparison.Ordinal) ? id : (Prop(m, "imdb_id") ?? id);
        var poster = Prop(m, "poster");
        var genres = ParseGenres(m);

        var eps = new List<EpisodeInfo>();
        if (m.TryGetProperty("videos", out var videos) && videos.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in videos.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                var season = ParseInt(Prop(v, "season"));
                var number = ParseInt(Prop(v, "number"));
                if (number <= 0) number = ParseInt(Prop(v, "episode"));
                var overview = Prop(v, "overview") ?? Prop(v, "description") ?? "";
                var firstAired = Prop(v, "firstAired") ?? Prop(v, "released") ?? "";
                eps.Add(new EpisodeInfo
                {
                    // Cinemeta video ids are "tt123456:1:2"-shaped; the Titan model
                    // carries an int — the (season, number) pair is unique per show.
                    Id = EpisodeId(Prop(v, "id") ?? "", season, number),
                    Season = season,
                    Number = number,
                    Name = Prop(v, "name") ?? "",
                    Overview = overview,
                    Thumbnail = Prop(v, "thumbnail") ?? "",
                    FirstAired = firstAired,
                    Rating = ParseDouble(Prop(v, "rating")),
                    RuntimeMin = ParseInt(Prop(v, "runtime")),
                });
            }
        }

        return new MediaDetails
        {
            ImdbId = imdbId,
            TmdbId = Prop(m, "moviedb_id") ?? "",
            Kind = ParseKind(Prop(m, "type"), fallbackType),
            Name = Prop(m, "name") ?? "",
            Poster = string.IsNullOrEmpty(poster) ? PosterFallback(imdbId) : poster,
            Background = Prop(m, "background") ?? "",
            Logo = Prop(m, "logo") ?? "",
            ReleaseInfo = Prop(m, "releaseInfo") ?? "",
            ImdbRating = ParseDouble(Prop(m, "imdbRating")),
            Runtime = Prop(m, "runtime") ?? "",
            Genres = genres,
            Description = Prop(m, "description") ?? "",
            Cast = string.Join(", ", ParseStringArray(m, "cast")),
            Director = string.Join(", ", ParseStringArray(m, "director")),
            Country = Prop(m, "country") ?? "",
            Awards = Prop(m, "awards") ?? "",
            Episodes = eps,
            Seasons = eps.Select(e => e.Season).Distinct().OrderBy(s => s).ToList(),
        };
    }

    private static int EpisodeId(string rawId, int season, int number)
    {
        if (int.TryParse(rawId, out var direct)) return direct;
        return season * 1000 + number;
    }

    private static MediaKind ParseKind(string? type, string fallbackType)
    {
        var t = string.IsNullOrEmpty(type) ? fallbackType : type;
        return t == "series" ? MediaKind.Series : MediaKind.Movie;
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

    private static double ParseDouble(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.0;

    private static int ParseInt(string? s) =>
        int.TryParse(s, out var i) ? i : 0;

    private static List<string> ParseGenres(JsonElement m)
    {
        var result = new List<string>();
        if (m.TryGetProperty("genres", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            result.AddRange(arr.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() ?? ""));
            if (result.Count > 0) return result;
        }
        if (m.TryGetProperty("genre", out var single))
        {
            if (single.ValueKind == JsonValueKind.Array)
                return single.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => v.GetString() ?? "").ToList();
            if (single.ValueKind == JsonValueKind.String)
                return new List<string> { single.GetString() ?? "" };
        }
        return result;
    }

    private static List<string> ParseStringArray(JsonElement m, string name)
    {
        if (m.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array)
            return arr.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString() ?? "").ToList();
        return new List<string>();
    }
}
