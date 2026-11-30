using System.Text.RegularExpressions;
using Titan.Data;
using Titan.Util;

namespace Titan.Providers;

/// <summary>
/// Orchestrates stream resolution across providers: embed page in an offscreen
/// WebView → harvest manifests → verify natively → hand to the player.
/// Port of Kotlin StreamResolver (spec §4.2/§4.5).
///
/// For each provider in the routing order (SERIES: saved order with Vidcore
/// demoted LAST — its series POSTs hard-404 server-side; MOVIES: saved order):
/// build the embed URL, harvest, junk-filter the captured candidates, verify
/// the best one natively. Mapple additionally gets DIRECT SOURCE CONTROL — the
/// injected 13-source probe's table is verified best-first (4K-first) before the
/// page's own captures.
///
/// Host-exclusion (the watchdog auto-switch): providers often share one CDN
/// backend — vidcore + vidfast both serve movies from moon.goldenkite.top, and
/// vidfast series grants from sun2.warmsquare.top are born-dead — so switching
/// between them changes nothing. When <paramref name="excludeHost"/> is set (or
/// derived internally from the stream this same episode previously resolved to),
/// providers landing on that same backend are kept as a FALLBACK while the rest
/// are tried; if every provider sits on the excluded backend, the fallback is
/// still a fresh token/copy, which sometimes is all the CDN needed.
/// </summary>
public sealed class StreamResolver
{
    private const int LadderProbeTimeoutMs = 6_000;
    private const int LadderProbeMaxBytes = 512 * 1024;

    private readonly HashSet<ProviderId> _failedProviders = new();

    /// <summary>
    /// The episode key whose stream this resolver served last (host-exclusion
    /// memory) — a re-resolve of the SAME episode prefers a different backend.
    /// </summary>
    private string? _lastHostKey;
    private string? _lastHost;

    /// <summary>
    /// Providers that hard-failed during this resolver's lifetime (per-episode
    /// memory, cleared when the episode changes). Informational surface: the
    /// routing order the controller passes is already pre-filtered, and this
    /// set never auto-skips a provider the caller explicitly asks for.
    /// </summary>
    public IReadOnlyCollection<ProviderId> FailedProviders => _failedProviders;

    /// <summary>Clear the failure memory (retry / episode switch semantics).</summary>
    public void ResetFailures() => _failedProviders.Clear();

    /// <summary>
    /// Dedicated Mapple probe (the series quality hunt): resolve ONLY Mapple with
    /// its long wait profile. Kotlin: resolver.resolve([MAPPLE]).
    /// </summary>
    public Task<ResolvedStream?> ResolveMappleOnlyAsync(
        PlayRequest req, string prefLang, Action<string>? onStatus = null) =>
        ResolveAsync(req, new List<ProviderId> { ProviderId.Mapple }, prefLang, onStatus);

    /// <summary>
    /// Tries each provider in <paramref name="order"/> until one yields a verified
    /// stream. Status callback receives per-provider progress/attempt errors
    /// ("Vidfast: Loading player page…" etc.).
    /// </summary>
    public async Task<ResolvedStream?> ResolveAsync(
        PlayRequest req,
        IReadOnlyList<ProviderId> order,
        string prefLang,
        Action<string>? onStatus = null,
        string? excludeHost = null)
    {
        // Episode change → reset the per-episode memory (failures + host exclusion).
        var key = $"{req.ImdbId}:{req.Season}:{req.Episode}:{req.Kind}";
        if (key != _lastHostKey)
        {
            _lastHostKey = key;
            _lastHost = null;
            _failedProviders.Clear();
        }
        // Internal host-exclusion: the watchdog auto-switch re-resolves the SAME
        // episode — prefer a backend different from the one that stalled. A
        // single-provider order (quality hunt / user-forced retry / probe) has no
        // cross-provider exclusion semantics (Kotlin passes no excludeHost there).
        excludeHost ??= order.Count > 1 ? _lastHost : null;

        ResolvedStream? fallback = null;

        foreach (var id in RoutingOrder(req, order))
        {
            var label = ProviderApi.DisplayName(id);
            var embed = ProviderApi.EmbedUrl(req, id);
            if (string.IsNullOrEmpty(embed))
            {
                _failedProviders.Add(id);
                OnStatus(onStatus, $"{label}: No TMDB id available (required by Mapple)");
                continue;
            }
            OnStatus(onStatus, $"{label}: Loading player page…");
            AppLog.I("Resolver", $"=== {label}: {embed}");

            // Mapple: the DIRECT source probe (injected JS resolves every one of
            // the 13 sources itself) usually finishes the harvest in 10–30 s; the
            // wide window below stays as the fallback for the page's own rotation
            // (13 sources, per-source timeouts 5–25 s, worst case ≈ 2 minutes).
            var isMapple = id == ProviderId.Mapple;
            var isSeries = req.Kind == MediaKind.Series;
            HarvestResult harvest;
            try
            {
                var waits = new HarvestWaits(
                    timeoutMs: isMapple && isSeries ? 150_000 : isMapple ? 75_000 : 45_000,
                    deadPageBreakMs: isMapple ? 60_000 : 20_000,
                    manifestGraceMs: isMapple ? 25_000 : 12_000,
                    requirePlaying: isMapple);
                var harvester = new WebViewHarvester();
                harvest = await harvester.HarvestAsync(embed, prefLang, waits).ConfigureAwait(false);
            }
            catch (Exception t)
            {
                AppLog.E("Resolver", $"{label} harvest crashed: {t.Message}", t);
                _failedProviders.Add(id);
                OnStatus(onStatus, $"{label}: Harvester error: {t.Message}");
                continue;
            }

            // junk filter (§4.3) — belt and braces on top of the harvester's own filter
            var candidates = FilterJunk(harvest.Candidates);
            var probeLive = harvest.MappleProbe.Where(p => !string.IsNullOrWhiteSpace(p.MasterUrl)).ToList();

            if (candidates.Count == 0 && probeLive.Count == 0)
            {
                _failedProviders.Add(id);
                OnStatus(onStatus, $"{label}: No video requests captured (player blocked or slow)");
                continue;
            }

            var headers = Net.SiteHeaders(id);
            foreach (var c in candidates) c.Headers = headers;

            // ===== DIRECT SOURCE CONTROL (mapple, §4.5) =====
            // The injected probe resolved every one of mapple's 13 sources
            // (encrypted URL per source → stream_url → master playlist →
            // RESOLUTION ladder). Verify the BEST ones natively and play the
            // winner — instead of whatever mapple's "first online wins"
            // rotation landed on. The page's own captures stay as fallback.
            if (id == ProviderId.Mapple && probeLive.Count > 0)
            {
                var ordered = probeLive
                    .OrderByDescending(p => p.Height >= 2000 ? 1 : 0)
                    .ThenByDescending(p => p.Height)
                    .ToList();
                if (ordered.Count > 0)
                {
                    var best = ordered[0];
                    var bestLabel = best.Height > 0 ? $"{best.Height}p" : "mp4";
                    OnStatus(onStatus, $"{label}: Source {best.Source} looks best ({bestLabel}) — verifying…");
                    AppLog.I("MappleProbe", "probe table: " + string.Join(", ",
                        ordered.Select(p => $"{p.Source}={ProbeLabel(p)}")));

                    foreach (var p in ordered)
                    {
                        var probeCandidate = new StreamCandidate
                        {
                            Url = p.MasterUrl,
                            Kind = StreamKind.M3U8Variant,
                            CapturedAtMs = Environment.TickCount64,
                            Headers = headers,
                            MappleSource = p.Source,
                            MappleSourceHeight = p.Height,
                            FromProbe = true,
                        };
                        var verified = await StreamVerifier.VerifyOneAsync(probeCandidate, $"{label}/{p.Source}")
                            .ConfigureAwait(false);
                        if (verified is null) continue;

                        AppLog.I("MappleProbe",
                            $"DIRECT source control: {p.Source} ({(p.Height > 0 ? $"{p.Height}p" : "mp4")}) verified — using it");
                        var probeStream = await BuildResolvedStreamAsync(verified, id, harvest, headers).ConfigureAwait(false);
                        var host = HostOf(verified.Url);
                        if (excludeHost is null || host != excludeHost)
                        {
                            _lastHost = host;
                            return probeStream;
                        }
                        if (fallback is null) fallback = probeStream;
                        break; // same-backend: stop, fall through to the page captures
                    }

                    if (candidates.Count == 0)
                    {
                        AppLog.I("MappleProbe", "no probe source verified natively — reporting it");
                        _failedProviders.Add(id);
                        OnStatus(onStatus, $"{label}: Probe found sources but none verified (expired/blocked)");
                        continue;
                    }
                    AppLog.I("MappleProbe", "no probe source verified natively — falling back to the page's own captures");
                }
            }

            OnStatus(onStatus, $"{label}: Verifying {candidates.Count} stream candidate(s)…");
            var winner = await StreamVerifier.PickBestAsync(candidates, label).ConfigureAwait(false);
            if (winner is null)
            {
                _failedProviders.Add(id);
                OnStatus(onStatus,
                    $"{label}: Found {candidates.Count} candidate(s) but none playable (expired/blocked)");
                continue;
            }

            var stream = await BuildResolvedStreamAsync(winner, id, harvest, headers).ConfigureAwait(false);
            var winnerHost = HostOf(winner.Url);
            if (excludeHost is null || winnerHost != excludeHost)
            {
                _lastHost = winnerHost;
                return stream;
            }
            if (fallback is null)
            {
                fallback = stream;
                AppLog.I("Resolver", $"{label} resolved to the stalled backend ({winnerHost}) — trying the other provider(s)…");
            }
        }

        // every provider sits on the excluded backend — the fallback is still
        // a fresh token/copy, which sometimes is all the CDN needed
        if (fallback is not null)
        {
            AppLog.I("Resolver", "every provider sits on the stalled backend — using the fresh-token fallback");
        }
        return fallback;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // routing
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Routing order for THIS content (Kotlin routingOrder): SERIES = the given
    /// order with Vidcore demoted LAST (vidcore hard-404s many series
    /// server-side); MOVIES = the given order as-is. Idempotent — safe when the
    /// caller already routed.
    /// </summary>
    private static IReadOnlyList<ProviderId> RoutingOrder(PlayRequest req, IReadOnlyList<ProviderId> order)
    {
        var list = order.Where(p => Enum.IsDefined(p)).Distinct().ToList();
        if (list.Count == 0) return list;
        if (req.Kind != MediaKind.Series) return list;
        var withoutVidcore = list.Where(p => p != ProviderId.Vidcore).ToList();
        if (list.Contains(ProviderId.Vidcore)) withoutVidcore.Add(ProviderId.Vidcore);
        return withoutVidcore;
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // resolved-stream assembly + ladder probe
    // ─────────────────────────────────────────────────────────────────────────────

    private static async Task<ResolvedStream> BuildResolvedStreamAsync(
        StreamCandidate winner, ProviderId id, HarvestResult harvest, Dictionary<string, string> headers)
    {
        var stream = new ResolvedStream
        {
            Url = winner.Url,
            Headers = headers,
            Provider = id,
            MappleSource = winner.MappleSource,
            MappleSourceHeight = winner.MappleSourceHeight,
            SiteSubs = harvest.SiteSubs.ToList(),
            ListingTracks = harvest.ListingTracks.ToList(),
        };
        // LadderTop: probe candidates already know their height (the probe parsed
        // the master); page-captured winners get the honest GET-based probe.
        stream.LadderTop = winner.FromProbe && winner.MappleSourceHeight > 0
            ? winner.MappleSourceHeight
            : await ProbeLadderTopAsync(winner, headers).ConfigureAwait(false);
        return stream;
    }

    /// <summary>
    /// GET the chosen master playlist (6 s) and scan its RESOLUTION=WxH variants
    /// for the top height (spec §2.10 / §4.5 ladderTopOf). 0 = unknown (mp4 or a
    /// plain media playlist).
    /// </summary>
    private static async Task<int> ProbeLadderTopAsync(
        StreamCandidate winner, Dictionary<string, string> headers)
    {
        if (winner.Kind is not (StreamKind.M3U8Master or StreamKind.M3U8Variant)) return 0;
        try
        {
            using var cts = new CancellationTokenSource(LadderProbeTimeoutMs);
            using var request = new HttpRequestMessage(HttpMethod.Get, winner.Url);
            foreach (var (k, v) in headers)
                request.Headers.TryAddWithoutValidation(k, v);
            if (!request.Headers.Contains("User-Agent"))
                request.Headers.TryAddWithoutValidation("User-Agent", Net.UA);
            using var response = await Net.PlaybackClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[LadderProbeMaxBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cts.Token)
                    .ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
            var body = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
            var top = 0;
            foreach (Match m in Regex.Matches(body, @"RESOLUTION=(\d+)x(\d+)"))
            {
                if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var h) && h > top) top = h;
            }
            if (top > 0) AppLog.I("Ladder", $"site ladder top: {top}p");
            return top;
        }
        catch (Exception ex)
        {
            AppLog.W("Ladder", $"ladder probe failed: {ex.Message}");
            return 0;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // candidate junk filtering (§4.3 — same patterns as the in-page classifier)
    // ─────────────────────────────────────────────────────────────────────────────

    private static List<StreamCandidate> FilterJunk(IEnumerable<StreamCandidate> candidates)
    {
        var result = new List<StreamCandidate>();
        foreach (var c in candidates)
        {
            if (c.Kind is not (StreamKind.M3U8Master or StreamKind.M3U8Variant
                or StreamKind.Mpd or StreamKind.Mp4)) continue;
            if (IsJunkUrl(c.Url)) continue;
            result.Add(c);
        }
        return result;
    }

    private static readonly string[] JunkHostSuffixes =
    {
        "doubleclick.net", "googlesyndication.com", "google-analytics.com",
        "googleadservices.com", "adservice.google.com", "googletagmanager.com",
        "gstatic.com", "googleapis.com", "google.com", "youtube.com", "youtu.be",
        "cloudflareinsights.com", "facebook.com", "facebook.net", "hotjar.com",
        "histats.com", "scorecardresearch.com", "adsrvr.org", "taboola.com",
        "outbrain.com", "popads.net", "llvpn.com", "urbanfungose.com",
        "rapidadexchange.com", "exoclick.com", "exosrv.com", "juicyads.com",
        "trafficjunky.net", "propellerads.com", "mgid.com", "revcontent.com",
        "ythd.org", "aclib.net", "llkdb.com", "adtraction.com", "adroll.com",
        "criteo.com", "bidswitch.net", "sharethrough.com", "openx.net",
        "rubiconproject.com", "pubmatic.com", "smartadserver.com", "casalemedia.com",
    };

    private static bool IsJunkUrl(string url)
    {
        var u = url.ToLowerInvariant();
        if (u.StartsWith("blob:") || u.StartsWith("data:")) return true;
        if (u.Contains("/wyzie")) return true; // subtitles endpoint, not video
        if (u.Contains("clearkey") || u.Contains("/ads/") || u.Contains("/ad/")) return true;
        string host;
        try
        {
            host = new Uri(url).Host;
        }
        catch (Exception)
        {
            return true;
        }
        if (string.IsNullOrEmpty(host)) return true;
        return JunkHostSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // plumbing
    // ─────────────────────────────────────────────────────────────────────────────

    private static string ProbeLabel(MappleProbeEntry p) =>
        p.Height > 0 ? $"{p.Height}p"
            : !string.IsNullOrWhiteSpace(p.MasterUrl) ? "mp4"
            : "offline";

    private static void OnStatus(Action<string>? onStatus, string message) =>
        onStatus?.Invoke(message);

    private static string HostOf(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) return uri.Host;
        }
        catch (Exception) { }
        return "";
    }
}
