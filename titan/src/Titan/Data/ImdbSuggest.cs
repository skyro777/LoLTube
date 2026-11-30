using System.Text.Json;
using Titan.Util;

namespace Titan.Data;

/// <summary>
/// IMDb's own keyless suggestion API (powers the imdb.com search box).
/// Cinemeta's search catalog sometimes returns unrelated hits, so this is the
/// search fallback (different CDN). URL shape verified live:
/// https://v2.sg.media-imdb.com/suggestion/{first}/{query}.json
/// Port of com.loltube.app.data.ImdbSuggest (spec §5.2).
/// </summary>
public static class ImdbSuggest
{
    private static readonly HashSet<string> AcceptedTypes = new(StringComparer.Ordinal)
    {
        "feature", "TV series", "TV mini-series", "TV movie", "TV special",
    };

    /// <summary>
    /// Search the IMDb suggestion index. Filter: id starts with "tt" and q is one of
    /// the accepted title types; poster = i.imageUrl ?: metahub poster; take 30.
    /// </summary>
    public static async Task<List<CatalogEntry>> SearchAsync(string query)
    {
        var q = query.Trim();
        if (q.Length < 2) return new List<CatalogEntry>();
        try
        {
            var firstChar = char.ToLowerInvariant(q[0]);
            var first = char.IsLetterOrDigit(firstChar) ? firstChar.ToString() : "x";
            var enc = Uri.EscapeDataString(q);
            var url = $"https://v2.sg.media-imdb.com/suggestion/{first}/{enc}.json";
            var body = await GetAsync(url).ConfigureAwait(false);

            var result = new List<CatalogEntry>();
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("d", out var items) || items.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var it in items.EnumerateArray())
            {
                if (it.ValueKind != JsonValueKind.Object) continue;
                if (result.Count >= 30) break;
                var id = Str(it, "id");
                if (!id.StartsWith("tt", StringComparison.Ordinal)) continue;
                var typeQ = Str(it, "q");
                if (!AcceptedTypes.Contains(typeQ)) continue;
                var isMovie = typeQ == "feature" || typeQ == "TV movie";
                var yr = Str(it, "yr");
                var y = Str(it, "y");
                var imageUrl = "";
                if (it.TryGetProperty("i", out var img) && img.ValueKind == JsonValueKind.Object)
                    imageUrl = Str(img, "imageUrl");
                result.Add(new CatalogEntry
                {
                    ImdbId = id,
                    TmdbId = "",
                    Kind = isMovie ? MediaKind.Movie : MediaKind.Series,
                    Name = Str(it, "l"),
                    Poster = string.IsNullOrEmpty(imageUrl)
                        ? $"https://images.metahub.space/poster/medium/{id}/img"
                        : imageUrl,
                    Background = "",
                    ReleaseInfo = !string.IsNullOrEmpty(yr) ? yr : y,
                    ImdbRating = 0,
                    Genres = new List<string>(),
                    Description = "",
                });
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            throw; // cancelled searches are not errors
        }
        catch (Exception ex)
        {
            AppLog.E("ImdbSuggest", $"search '{q}' failed: {ex.Message}");
            return new List<CatalogEntry>();
        }
    }

    private static async Task<string> GetAsync(string url)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        return await Net.ApiClient.GetStringAsync(url, cts.Token).ConfigureAwait(false);
    }

    private static string Str(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };
    }
}
