using System.Text;
using System.Text.RegularExpressions;
using Titan.Data;

namespace Titan.Player;

/// <summary>
/// Site-style subtitle engine — exact port of Android `player/Subtitles.kt`.
/// SRT / VTT / ASS/SSA → plain cues, with the sites' own scrubbing (HTML strip,
/// entity decode, ad/credits cue dropping). The video stream is never touched.
/// </summary>
public static class SubtitleParser
{
    // ── public surface ─────────────────────────────────────────────────────

    /// <summary>Parses SRT, VTT or ASS/SSA text into cues (sorted by start).</summary>
    public static List<SubtitleCue> Parse(string body)
    {
        var cues = new List<SubtitleCue>();
        // BOM, CRLF, WEBVTT header, NOTE/STYLE/REGION blocks, `,`/`.` ms,
        // short `01:02.5` VTT form, missing index numbers, HTML-ish markup.
        var text = body.TrimStart('﻿', '\uFEFF', ' ', '\n', '\r');
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        // ASS/SSA scripts carry no `-->` lines at all — the ASS parser must run
        // BEFORE the SRT/VTT block scanner (which would find zero cues and
        // report "not a subtitle").
        if (text.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
            lines.Any(l => l.Trim().StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)))
        {
            var ass = ParseAss(text);
            if (ass.Count > 0) return ass;
        }

        var i = 0;
        // skip a WEBVTT header block and any NOTE/STYLE/REGION preamble
        if (lines.Length > 0 && lines[0].StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)) i = 1;
        while (i < lines.Length)
        {
            var l = lines[i].Trim();
            if (l.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase) ||
                l.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
            {
                while (i < lines.Length && lines[i].Trim().Length > 0) i++;
                i++;
                continue;
            }
            if (l.Length == 0)
            {
                i++;
                continue;
            }

            // find the timestamp line in this block (index number may be missing)
            var tsIdx = i;
            if (tsIdx + 1 < lines.Length && lines[tsIdx + 1].Contains("-->")) tsIdx += 1;
            if (!lines[tsIdx].Contains("-->"))
            {
                // not a cue block — skip a line and retry
                i = tsIdx + 1;
                continue;
            }

            var stamps = ParseTimestamps(lines[tsIdx]);
            if (stamps == null)
            {
                // not a valid cue block — skip past and retry
                i = tsIdx + 1;
                continue;
            }
            var startMs = stamps.Value.Start;
            var endMs = stamps.Value.End;

            // cue text = lines until blank
            var sb = new StringBuilder();
            var j = tsIdx + 1;
            while (j < lines.Length && !string.IsNullOrWhiteSpace(lines[j]))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[j].Trim());
                j++;
            }
            var rawText = sb.ToString().Trim();
            if (rawText.Length > 0)
            {
                var cleaned = CleanText(rawText);
                if (cleaned.Length > 0 && !IsJunkCue(cleaned))
                {
                    cues.Add(new SubtitleCue { StartMs = startMs, EndMs = Math.Max(endMs, startMs), Text = cleaned });
                }
            }
            i = j;
        }
        return cues.OrderBy(c => c.StartMs).ToList();
    }

    /// <summary>
    /// The cue that should be ON SCREEN at position <paramref name="posMs"/> given a
    /// per-source sync <paramref name="delayMs"/> (&gt;0 = subtitles appear LATER).
    /// Port of Subtitles.activeCueAt (binary search + bounded 8-entry walk-back).
    /// </summary>
    public static SubtitleCue? ActiveCueAt(IReadOnlyList<SubtitleCue> cues, double posMs, double delayMs)
    {
        if (cues.Count == 0) return null;
        var p = posMs - delayMs;
        // cues are sorted by start; binary search for the last cue starting <= p
        var lo = 0;
        var hi = cues.Count - 1;
        var ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (cues[mid].StartMs <= p)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        var idx = ans;
        while (idx >= 0)
        {
            var c = cues[idx];
            if (c.EndMs > p) return c;
            // an earlier overlapping cue can still be live — walk back a bounded amount
            if (ans - idx > 8) break;
            idx--;
        }
        return null;
    }

    /// <summary>Payload validation — port of Wyzie.looksLikeSubtitle.</summary>
    public static bool LooksLikeSubtitle(string body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length < 12) return false;
        var t = body.TrimStart('﻿', '\uFEFF', ' ');
        return t.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase) ||
               t.Contains("-->") ||
               DigitLineRegex.IsMatch(t) ||
               // SubStation Alpha — series tracks are frequently full ASS
               // scripts (header + Dialogue: events, zero `-->` lines)
               LooksLikeAss(t);
    }

    /// <summary>SubStation Alpha detection (ASS/SSA) — port of Wyzie.looksLikeAss.</summary>
    public static bool LooksLikeAss(string body)
    {
        return body.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase) ||
               Regex.IsMatch(body, "^Dialogue:", RegexOptions.IgnoreCase);
    }

    // ── ASS / SSA ───────────────────────────────────────────────────────────

    /// <summary>
    /// ASS/SSA event parser. `Dialogue:` is comma-separated with a hard field
    /// count — the TEXT field is the 10th and allowed to contain commas, so the
    /// split MUST be limited (an unbounded split corrupts every comma cue).
    /// Timestamps are `H:MM:SS.cc` centiseconds (NOT the SRT ms form).
    /// </summary>
    private static List<SubtitleCue> ParseAss(string body)
    {
        var cues = new List<SubtitleCue>();
        foreach (var raw in body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = line.Split(',', 10);
            if (parts.Length < 10) continue;
            var startMs = AssTimestamp(parts[1]);
            if (startMs == null) continue;
            var endMs = AssTimestamp(parts[2]);
            if (endMs == null) continue;
            if (endMs <= startMs) continue;
            var text = parts[9]
                .Replace("\\N", "\n")
                .Replace("\\n", "\n")
                .Replace("\\h", " ");
            var cleaned = CleanText(text); // strips {\…} override tags
            if (cleaned.Length > 0 && !IsJunkCue(cleaned))
            {
                cues.Add(new SubtitleCue { StartMs = startMs.Value, EndMs = endMs.Value, Text = cleaned });
            }
        }
        return cues.OrderBy(c => c.StartMs).ToList();
    }

    /// <summary>`0:00:01.50` — ASS centiseconds (2 digits), also tolerates 1/3-digit ms.</summary>
    private static double? AssTimestamp(string s)
    {
        var m = AssTsRegex.Match(s.Trim());
        if (!m.Success) return null;
        var h = long.Parse(m.Groups[1].Value);
        var min = long.Parse(m.Groups[2].Value);
        var sec = long.Parse(m.Groups[3].Value);
        var frac = m.Groups[4].Value;
        double fracMs;
        if (frac.Length == 1) fracMs = double.Parse(frac + "00");        // .5   -> 500 ms
        else if (frac.Length == 2) fracMs = double.Parse(frac + "0");    // .50  (centiseconds) -> 500 ms
        else fracMs = double.Parse(frac.PadRight(3, '0'));               // .005 (ms) -> 5 ms
        return (h * 3600 + min * 60 + sec) * 1000 + fracMs;
    }

    // ── SRT / VTT ───────────────────────────────────────────────────────────

    /// <summary>`00:00:04,460 --> 00:00:07,080` (also `.` ms and mm:ss.t forms).</summary>
    private static readonly Regex TsLine = new(
        @"\s*(\d{1,2}:)?(\d{1,2}):(\d{1,2})(?:[.,](\d{1,3}))?\s*-->\s*(\d{1,2}:)?(\d{1,2}):(\d{1,2})(?:[.,](\d{1,3}))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AssTsRegex = new(
        @"^(\d+):(\d{1,2}):(\d{1,2})[.,](\d{1,3})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DigitLineRegex = new(
        @"^\s*\d+\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static (double Start, double End)? ParseTimestamps(string line)
    {
        var m = TsLine.Match(line);
        if (!m.Success) return null;
        var g = m.Groups;
        double Ms(int idxH, int idxM, int idxS, int idxF)
        {
            var h = g[idxH].Value.Length > 0 ? long.Parse(g[idxH].Value.TrimEnd(':')) : 0L;
            var min = long.Parse(g[idxM].Value);
            var sec = long.Parse(g[idxS].Value);
            double frac = 0;
            var f = g[idxF].Value;
            if (f.Length > 0) frac = double.Parse(f.PadRight(3, '0'));
            return (h * 3600 + min * 60 + sec) * 1000 + frac;
        }
        var start = Ms(1, 2, 3, 4);
        var end = Ms(5, 6, 7, 8);
        return end > start ? (start, end) : null;
    }

    // ── scrubbing ────────────────────────────────────────────────────────────

    /// <summary>Strip HTML tags and entities; keep line structure.</summary>
    private static string CleanText(string raw)
    {
        var t = HtmlTagRegex.Replace(raw, "");
        t = t.Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">")
             .Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&nbsp;", " ");
        // SSA-style leftover braces
        t = SsaBraceRegex.Replace(t, "");
        return t.Trim();
    }

    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SsaBraceRegex = new(@"\{[^}]*\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DomainRegex = new(@"\b[a-z0-9][-a-z0-9]*\.[a-z]{2,}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Advertising / credits cues the sources scrub themselves (mapple's list:
    /// "opensubtitles", "vip member", "advertise your product", "support us"
    /// …; vidfast drops anything containing a domain-looking token).
    /// </summary>
    private static bool IsJunkCue(string text)
    {
        var t = text.ToLowerInvariant();
        if (DomainRegex.IsMatch(t)) return true;
        if (t.Length < 4) return false;
        // mapple's actual credit/ads scrub list (deliberately specific — generic
        // words like "netflix" would drop real dialogue that mentions them)
        var junkPhrases = new[]
        {
                "subtitles by", "synchronized by", "transcribed by", "opensubtitles",
                "subscene", "vip member", "remove all ads", "contact www",
                "support us and become", "advertise your product",
                "support us at", "rate this subtitle", "subtitles brought to you",
            };
        return junkPhrases.Any(t.Contains);
    }
}
