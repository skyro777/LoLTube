using System.Text.Json;
using System.Text.RegularExpressions;
using Titan.Util;

namespace Titan.Data;

/// <summary>
/// Wyzie subtitles — the token-free subtitle listing exposed by the vidfast/vidcore
/// players (port of com.loltube.app.data.Wyzie, spec §3.3). Verified live:
/// GET https://vidfast.vc/wyzie?id={imdb}&amp;season=&amp;episode=
///
/// Fresh-token doctrine: /wyzie token URLs ROTATE server-side — a token captured
/// during a harvest can be dead seconds later, so callers re-fetch the listing and
/// download the site's pick immediately (the PlayerController's fresh-listing layer
/// does exactly that on top of these primitives).
/// </summary>
public static class WyzieApi
{
    /// <summary>Referer-first then no-referer, per-origin (Kotlin Wyzie.fetch).</summary>
    private const int ListingTimeoutMs = 10_000;

    /// <summary>Per-referer-attempt budget for subtitle downloads (Kotlin Net.client read 20 s).</summary>
    private const int DownloadTimeoutMs = 20_000;

    /// <summary>The wyzie listing JSON shape (Kotlin Wyzie.Sub).</summary>
    private sealed class JsonTrack
    {
        public string display { get; set; } = "";
        public string? language { get; set; }
        public string url { get; set; } = "";
        public string? encoding { get; set; }
        public bool? isHearingImpaired { get; set; }
    }

    private static string Origin(ProviderId p) => p switch
    {
        ProviderId.Vidfast => "https://vidfast.vc",
        ProviderId.Vidcore => "https://vidcore.io",
        ProviderId.Mapple => "https://mapple.fun",
        _ => "https://vidfast.vc",
    };

    // ─────────────────────────────────────────────────────────────────────────────
    // Listing
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetch the subtitle listing for an episode from ONE origin:
    /// {origin}/wyzie?id={imdb}&amp;season={s}&amp;episode={e} — season/episode are
    /// appended only when &gt; 0 (movies list without them, Kotlin null semantics).
    /// Referer {origin}/ first (matches the browser), then without (the endpoint is
    /// documented to be hot-link agnostic — belt and braces). Returns the parsed
    /// tracks with non-blank URLs; empty list when the origin yields nothing.
    /// </summary>
    public static async Task<List<WyzieTrack>> ListingAsync(
        ProviderId origin, string imdbId, int season, int episode)
    {
        var originUrl = Origin(origin);
        var url = BuildListingUrl(originUrl, imdbId, season, episode);

        // referer first, then no-referer
        var withReferer = await TryListingAsync(url, referer: originUrl + "/").ConfigureAwait(false);
        if (withReferer is { Count: > 0 }) return withReferer;
        var noReferer = await TryListingAsync(url, referer: null).ConfigureAwait(false);
        if (noReferer is { Count: > 0 }) return noReferer;
        return new List<WyzieTrack>();
    }

    private static string BuildListingUrl(string origin, string imdbId, int season, int episode)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(origin).Append("/wyzie?id=").Append(imdbId);
        if (season > 0) sb.Append("&season=").Append(season);
        if (episode > 0) sb.Append("&episode=").Append(episode);
        return sb.ToString();
    }

    private static async Task<List<WyzieTrack>?> TryListingAsync(string url, string? referer)
    {
        try
        {
            var body = await GetAsync(url, referer, ListingTimeoutMs).ConfigureAwait(false);
            var tracks = JsonSerializer.Deserialize<List<JsonTrack>>(body, JsonOpts);
            if (tracks is null) return null;
            return tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.url))
                .Select(t => new WyzieTrack
                {
                    Lang = t.language ?? "",
                    Label = t.display ?? "",
                    Url = t.url,
                    IsHearingImpaired = t.isHearingImpaired == true,
                    Ext = t.encoding ?? "",
                })
                .ToList();
        }
        catch (Exception ex)
        {
            AppLog.W("Wyzie",
                $"{TryHost(url)} {(referer is null ? "no-referer" : "with referer")} failed: {ex.Message}");
            return null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Download (referer ladder)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Download a subtitle file body (Kotlin Wyzie.download minus the cache-file step —
    /// Titan parses the body in memory). Retries the referer ladder: the track URL's
    /// own host, the resolving origin, mappletv.uk (mapple's own track URLs are served
    /// under its origins), mapple.fun, vidfast.vc, vidcore.io and finally no referer at
    /// all — the subtitle hosts' hot-link rules vary. Validates the payload actually
    /// looks like a subtitle. Returns (body, ext) or null.
    /// </summary>
    public static async Task<(string body, string ext)?> DownloadAsync(ProviderId origin, WyzieTrack track)
    {
        var referers = new List<string>();
        if (track.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var host = TryHost(track.Url);
            if (!string.IsNullOrEmpty(host)) referers.Add($"https://{host}/");
        }
        // the resolving origin gets a shot right after the track's own host
        referers.Add(Origin(origin) + "/");
        // mapple's own track URLs are served under its origins
        referers.Add("https://mappletv.uk/");
        referers.Add("https://mapple.fun/");
        referers.Add("https://vidfast.vc/");
        referers.Add("https://vidcore.io/");
        referers.Add(""); // no referer at all

        var lastStatus = 0;
        foreach (var referer in referers.Distinct())
        {
            string? body = null;
            try
            {
                body = await GetAsync(track.Url, referer.Length > 0 ? referer : null, DownloadTimeoutMs).ConfigureAwait(false);
            }
            catch (WyzieHttpException ex)
            {
                lastStatus = ex.Code;
                continue;
            }
            catch (Exception)
            {
                continue;
            }
            if (body is null || !LooksLikeSubtitle(body)) continue;

            var isAss = LooksLikeAss(body);
            var startsVtt = body.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase);
            var ext = isAss ? "ass" : startsVtt ? "vtt" : "srt";
            AppLog.I("Wyzie",
                $"subtitle {track.Label} downloaded ({body.Length} chars, .{ext}, referer={(referer.Length == 0 ? "none" : referer)})");
            return (body, ext);
        }
        // full URL + the HTTP status on purpose: the status tells the next session
        // whether the token expired (404), Cloudflare challenged (403) or
        // rate-limited (429) — never truncate this log.
        AppLog.E("Wyzie", $"subtitle download failed (HTTP {lastStatus}): {track.Url}");
        return null;
    }

    private static async Task<string> GetAsync(string url, string? referer, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", Net.UA);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        if (!string.IsNullOrEmpty(referer))
            request.Headers.TryAddWithoutValidation("Referer", referer);
        using var response = await Net.PlaybackClient
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, cts.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new WyzieHttpException((int)response.StatusCode, $"HTTP {(int)response.StatusCode} for {Truncate(url, 140)}");
        return await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    private sealed class WyzieHttpException : Exception
    {
        public int Code { get; }
        public WyzieHttpException(int code, string message) : base(message) => Code = code;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // The SITE'S OWN selection algorithm (Kotlin Wyzie.siteOrdered)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The sort-key comparator of the site's own algorithm (used by the full
    /// ordering below, and by the PlayerController's local site-ordered pool):
    /// UTF-8-encoding-first, then non-HI before HI. A stable sort over an
    /// encoding-less listing preserves the site's original order (mapple picks
    /// the first en/english track that way).
    /// </summary>
    public static int CompareTracks(WyzieTrack a, WyzieTrack b, string prefLang)
    {
        _ = prefLang; // the language tiers are applied by SiteOrdered, not this key
        var aUtf8 = !string.Equals(a.Ext ?? "", "UTF-8", StringComparison.OrdinalIgnoreCase);
        var bUtf8 = !string.Equals(b.Ext ?? "", "UTF-8", StringComparison.OrdinalIgnoreCase);
        if (aUtf8 != bUtf8) return aUtf8 ? 1 : -1; // UTF-8 first
        if (a.IsHearingImpaired != b.IsHearingImpaired) return a.IsHearingImpaired ? 1 : -1; // non-HI first
        return 0;
    }

    /// <summary>
    /// The site's own ordered pool: sorted UTF-8-first / non-HI-first (STABLE —
    /// preserves the listing's original order within equal keys), then the
    /// preferred-language tracks followed by the English fallback, deduped by URL.
    /// </summary>
    public static List<WyzieTrack> SiteOrdered(IReadOnlyList<WyzieTrack> pool, string prefLang)
    {
        var pref = prefLang.ToLowerInvariant();
        var sorted = pool
            .OrderBy(t => !string.Equals(t.Ext ?? "", "UTF-8", StringComparison.OrdinalIgnoreCase))
            .ThenBy(t => t.IsHearingImpaired)
            .ToList();

        static string Lang(WyzieTrack t) => (t.Lang ?? "").ToLowerInvariant();
        static string Display(WyzieTrack t) => (t.Label ?? "").ToLowerInvariant();

        var langMatches = sorted.Where(s =>
            Lang(s) == pref ||
            Lang(s).StartsWith(pref, StringComparison.Ordinal) ||
            Display(s).StartsWith(pref, StringComparison.Ordinal)).ToList();
        var englishFallback = sorted.Where(s =>
            Lang(s) == "en" ||
            Display(s).Contains("english", StringComparison.Ordinal)).ToList();
        return langMatches.Concat(englishFallback).DistinctBy(s => s.Url).ToList();
    }

    /// <summary>The first track the site's own player would arm for this language.</summary>
    public static WyzieTrack? PickSiteTrack(IReadOnlyList<WyzieTrack> tracks, string prefLang)
    {
        var ordered = SiteOrdered(tracks, prefLang);
        return ordered.Count > 0 ? ordered[0] : null;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // Payload validation
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Payload heuristic (verbatim Kotlin): WEBVTT header, `--&gt;` timeline, a
    /// bare index-number line, or a full SubStation Alpha script.
    /// </summary>
    public static bool LooksLikeSubtitle(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length < 12) return false;
        var t = body.TrimStart('\uFEFF', ' ');
        return t.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
               || t.Contains("-->")
               || Regex.IsMatch(t, @"^\s*\d+\s*$", RegexOptions.Multiline)
               // SubStation Alpha — series tracks are frequently full ASS
               // scripts (header + Dialogue: events, zero `-->` lines)
               || LooksLikeAss(t);
    }

    /// <summary>SubStation Alpha detection (ASS/SSA).</summary>
    public static bool LooksLikeAss(string body) =>
        body.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
        Regex.IsMatch(body, "^Dialogue:", RegexOptions.IgnoreCase);

    // ─────────────────────────────────────────────────────────────────────────────
    // plumbing
    // ─────────────────────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static string TryHost(string url)
    {
        try { return new Uri(url).Host; }
        catch (Exception) { return ""; }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
