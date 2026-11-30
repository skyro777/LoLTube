using System.Net.Http;

namespace Titan.Data;

/// <summary>
/// Shared networking primitives for the whole app (port of com.loltube.app.data.Net +
/// the playback client config from StreamResolver.kt §2.6).
///
/// Two clients:
///  - <see cref="PlaybackClient"/> — the playback/manifest/subtitle client: connect 12 s,
///    read 90 s, NO overall call timeout (the proxy engine streams long bodies through it),
///    16 connections per server, pooled connection lifetime 5 min, Chrome/131 desktop UA.
///    4K segments are big and some CDN nodes are slow — a short timeout kills in-flight
///    segment loads and surfaces as a rebuffer.
///  - <see cref="ApiClient"/> — catalog + posters: connect 8 s / read 15 s.
///
/// Per-request timeouts (verify ~12 s, ladder 6 s, wyzie listing 10 s) are enforced at the
/// call sites with CancellationTokenSources, since "read 90 s / call ∞" cannot be expressed
/// as a single HttpClient.Timeout.
/// </summary>
public static class Net
{
    /// <summary>Chrome/131 desktop UA — verbatim Net.UA from the Kotlin (the sites' players
    /// fingerprint this; every app-side request uses it, Android parity).</summary>
    public const string UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    /// <summary>Playback read budget per request (Kotlin readTimeout 90 s) — call sites
    /// that need a tighter bound pass their own CancellationToken.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// The playback client: connect 12 s / read 90 s / call ∞, pool 16 conns × 5 min
    /// (contract §2.6 / §3: OkHttp parity — OkHttp's 5-per-host default serializes 4K
    /// segment loads and starves throughput, hence 16).
    /// </summary>
    public static HttpClient PlaybackClient { get; }

    /// <summary>Catalog + poster client: 8 s connect / 15 s read.</summary>
    public static HttpClient ApiClient { get; }

    static Net()
    {
        PlaybackClient = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // OkHttp dispatcher: maxRequests 32 / maxRequestsPerHost 16 — the per-host
            // knob is the one that matters for segment throughput.
            MaxConnectionsPerServer = 16,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan, // call timeout 0 = infinite
        };
        // No default UA here: every playback call site (verifier, wyzie, proxy,
        // ladder probe) sets the UA per-request — a default header would merge
        // into a doubled "UA, UA" value the CDNs may fingerprint.

        ApiClient = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        ApiClient.DefaultRequestHeaders.UserAgent.ParseAdd(UA);
    }

    /// <summary>
    /// Headers the player/verifier should send when fetching the harvested stream
    /// (Kotlin Providers.playbackHeaders): UA + per-provider Referer/Origin.
    /// </summary>
    public static Dictionary<string, string> SiteHeaders(ProviderId p)
    {
        var origin = p switch
        {
            ProviderId.Vidfast => "https://vidfast.vc",
            ProviderId.Vidcore => "https://vidcore.io",
            ProviderId.Mapple => "https://mapple.fun",
            _ => "",
        };
        return new Dictionary<string, string>
        {
            ["User-Agent"] = UA,
            ["Referer"] = origin + "/",
            ["Origin"] = origin,
        };
    }
}
