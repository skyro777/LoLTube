using System.Text;
using Titan.Data;
using Titan.Util;

namespace Titan.Providers;

/// <summary>
/// Verifies harvested URLs natively (with the candidate's provider headers) and
/// classifies them by their magic bytes. Port of Kotlin StreamVerifier (spec §4.6).
/// A "master" m3u8 (multi-variant, quality selectable) beats a plain media playlist;
/// rank: master &gt; mpd &gt; media playlist &gt; mp4.
///
/// Within the same rank the NEWEST capture is tried first: CDNs mint a new signed
/// URL per fetch (the old token is stale the moment the page rotated sources), and
/// mapple's source rotation means the LAST captured manifest is the one from the
/// source that actually works — the first one is often a dead source the page
/// already rotated away from.
/// </summary>
public static class StreamVerifier
{
    /// <summary>Bytes fetched for classification (Range 0-8191, capped when the server ignores Range).</summary>
    private const int SniffBytes = 8192;

    /// <summary>Per-attempt request budget (harvest-grade patience; manifests can sit behind slow CDNs).</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);

    /// <summary>Rank: master playlist &gt; dash manifest &gt; media playlist &gt; mp4.</summary>
    private static int Rank(StreamKind kind) => kind switch
    {
        StreamKind.M3U8Master => 0,
        StreamKind.Mpd => 1,
        StreamKind.M3U8Variant => 2,
        StreamKind.Mp4 => 3,
        _ => 9,
    };

    private static string KindLabel(StreamKind kind) => kind switch
    {
        StreamKind.M3U8Master => "m3u8-master",
        StreamKind.M3U8Variant => "m3u8",
        StreamKind.Mpd => "mpd",
        StreamKind.Mp4 => "mp4",
        _ => "unknown",
    };

    /// <summary>
    /// Tries candidates (best-ranked first, newest-first within a rank) until one
    /// responds with a real media payload. Returns the winning candidate with its
    /// <see cref="StreamCandidate.Kind"/> corrected to the verified payload kind,
    /// or null if nothing works.
    /// </summary>
    public static async Task<StreamCandidate?> PickBestAsync(
        IReadOnlyList<StreamCandidate> cands, string tag = "Verify")
    {
        var ordered = cands
            .Where(c => c.Kind is StreamKind.M3U8Master or StreamKind.M3U8Variant
                or StreamKind.Mpd or StreamKind.Mp4)
            .OrderBy(c => Rank(AdjustedKind(c)))
            .ThenByDescending(c => c.CapturedAtMs)
            .ToList();

        foreach (var c in ordered)
        {
            var verified = await VerifyOneAsync(c, tag).ConfigureAwait(false);
            if (verified is not null) return verified;
        }
        return null;
    }

    /// <summary>
    /// Verify ONE candidate natively: fetch the first bytes (Range GET first —
    /// some servers reject Range on manifests, then a plain GET fallback) and
    /// classify by magic. Returns the candidate with the corrected Kind, or null.
    /// </summary>
    public static async Task<StreamCandidate?> VerifyOneAsync(StreamCandidate candidate, string tag = "Verify")
    {
        var url = candidate.Url;
        var bytes = await FetchFirstBytesAsync(url, candidate.Headers, useRange: true).ConfigureAwait(false)
                    ?? await FetchFirstBytesAsync(url, candidate.Headers, useRange: false).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            AppLog.I("Verify", $"[{tag}] rejected {Truncate(url, 140)}");
            return null;
        }

        var kind = Classify(bytes);
        if (kind == StreamKind.Unknown)
        {
            AppLog.I("Verify", $"[{tag}] rejected {Truncate(url, 140)}");
            return null;
        }
        candidate.Kind = kind;
        AppLog.I("Verify", $"[{tag}] OK {KindLabel(kind)}: {Truncate(url, 140)}");
        return candidate;
    }

    /// <summary>
    /// adjustedKind (Kotlin): a plain m3u8 whose URL says master/manifest is a
    /// master playlist — ranked above bare media playlists.
    /// </summary>
    private static StreamKind AdjustedKind(StreamCandidate c)
    {
        if (c.Kind == StreamKind.M3U8Variant
            && (c.Url.Contains("master", StringComparison.OrdinalIgnoreCase)
                || c.Url.Contains("manifest", StringComparison.OrdinalIgnoreCase)))
            return StreamKind.M3U8Master;
        return c.Kind;
    }

    /// <summary>
    /// Fetch the first bytes and classify the payload (Kotlin verify):
    /// MP4 — bytes 4..8 == "ftyp" (could still be a DASH init segment; accepted as mp4);
    /// head contains #EXTM3U → master when #EXT-X-STREAM-INF present, else media playlist;
    /// &lt;MPD (or a leading &lt;?xml document) → DASH manifest; else rejected.
    /// </summary>
    private static StreamKind Classify(byte[] bytes)
    {
        // MP4: bytes 4..8 == "ftyp"
        if (bytes.Length > 12
            && bytes[4] == (byte)'f' && bytes[5] == (byte)'t'
            && bytes[6] == (byte)'y' && bytes[7] == (byte)'p')
        {
            return StreamKind.Mp4;
        }

        var head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        if (head.Contains("#EXTM3U"))
            return head.Contains("#EXT-X-STREAM-INF") ? StreamKind.M3U8Master : StreamKind.M3U8Variant;
        if (head.Contains("<MPD")) return StreamKind.Mpd;
        if (head.TrimStart().StartsWith("<?xml", StringComparison.Ordinal)) return StreamKind.Mpd;
        return StreamKind.Unknown;
    }

    /// <summary>
    /// Range GET of the first <see cref="SniffBytes"/> (plain GET fallback is the
    /// caller's second attempt). The stream is capped at SniffBytes+1 — servers
    /// that ignore Range must never stream an entire movie into memory.
    /// </summary>
    private static async Task<byte[]?> FetchFirstBytesAsync(
        string url, Dictionary<string, string>? headers, bool useRange)
    {
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (useRange)
                request.Headers.TryAddWithoutValidation("Range", $"bytes=0-{SniffBytes - 1}");
            if (headers is not null)
            {
                foreach (var (k, v) in headers)
                    request.Headers.TryAddWithoutValidation(k, v);
            }
            if (!request.Headers.Contains("User-Agent"))
                request.Headers.TryAddWithoutValidation("User-Agent", Net.UA);
            using var response = await Net.PlaybackClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new byte[SniffBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cts.Token)
                    .ConfigureAwait(false);
                if (n <= 0) break;
                total += n;
            }
            if (total == 0) return null;
            return total <= SniffBytes ? buffer[..total] : buffer[..SniffBytes];
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
