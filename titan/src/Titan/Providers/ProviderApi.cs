using Titan.Data;

namespace Titan.Providers;

/// <summary>
/// Provider embed-URL templates and origins (verbatim port of Kotlin Providers.kt,
/// spec §4.1). ID rules (user-verified): movies → IMDb id everywhere. Series →
/// vidfast/vidcore accept both but the TMDB id routes to the episode's stream far
/// more reliably (used whenever Cinemeta provided a moviedb_id, IMDb as fallback).
/// Mapple is TMDB-only; without a TMDB id the provider is skipped with the error
/// "No TMDB id available (required by Mapple)" (here: an empty string).
/// </summary>
public static class ProviderApi
{
    /// <summary>
    /// The provider's embed page URL for this playback request. Returns an empty
    /// string when Mapple has no TMDB id (the resolver turns that into the attempt
    /// error "No TMDB id available (required by Mapple)").
    /// </summary>
    public static string EmbedUrl(PlayRequest r, ProviderId p)
    {
        switch (p)
        {
            case ProviderId.Vidfast:
                return r.Kind == MediaKind.Movie
                    ? $"https://vidfast.vc/movie/{r.ImdbId}"
                    : $"https://vidfast.vc/tv/{SeriesId(r)}/{SeasonOr1(r)}/{EpisodeOr1(r)}";

            case ProviderId.Vidcore:
                return r.Kind == MediaKind.Movie
                    ? $"https://vidcore.io/movie/{r.ImdbId}"
                    : $"https://vidcore.io/tv/{SeriesId(r)}/{SeasonOr1(r)}/{EpisodeOr1(r)}";

            case ProviderId.Mapple:
            {
                // Mapple is TMDB-only
                var tmdb = r.TmdbId;
                if (string.IsNullOrEmpty(tmdb)) return "";
                return r.Kind == MediaKind.Movie
                    ? $"https://mapple.fun/watch/movie/{tmdb}?autoPlay=true"
                    : $"https://mapple.fun/watch/tv/{tmdb}-{SeasonOr1(r)}-{EpisodeOr1(r)}?autoPlay=true";
            }

            default:
                return "";
        }
    }

    /// <summary>TMDB id when we have one (series), IMDb otherwise.</summary>
    private static string SeriesId(PlayRequest r) =>
        !string.IsNullOrEmpty(r.TmdbId) ? r.TmdbId : r.ImdbId;

    private static int SeasonOr1(PlayRequest r) => r.Season > 0 ? r.Season : 1;
    private static int EpisodeOr1(PlayRequest r) => r.Episode > 0 ? r.Episode : 1;

    /// <summary>The provider's site origin.</summary>
    public static string Origin(ProviderId p) => p switch
    {
        ProviderId.Vidfast => "https://vidfast.vc",
        ProviderId.Vidcore => "https://vidcore.io",
        ProviderId.Mapple => "https://mapple.fun",
        _ => "",
    };

    /// <summary>Display name (Kotlin ProviderId.label).</summary>
    public static string DisplayName(ProviderId p) => p switch
    {
        ProviderId.Vidfast => "Vidfast",
        ProviderId.Vidcore => "Vidcore",
        ProviderId.Mapple => "Mapple",
        _ => p.ToString(),
    };
}
