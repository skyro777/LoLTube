namespace Titan.Data;

// ─────────────────────────────────────────────────────────────────────────────
// Titan shared domain models. THE contract types — do not add duplicates of
// these anywhere else. Ported from LoLTube data/Models.kt (+ stream types).
// ─────────────────────────────────────────────────────────────────────────────

public enum MediaKind { Movie, Series }
public enum ProviderId { Vidfast, Vidcore, Mapple }
public enum QualityMode { Auto, Max, Cap1080, Cap720 }
public enum AspectMode { Auto, Fit, Fill, Zoom }
public enum BufferProfile { Deep, Smooth, Balanced, Low }
public enum SubSize { Small, Normal, Large, Xl }
public enum SubColor { White, Yellow, Cyan, Silver }
public enum StreamKind { M3U8Master, M3U8Variant, Mpd, Mp4, Unknown }

public class CatalogEntry
{
    public string ImdbId { get; set; } = "";
    public string TmdbId { get; set; } = "";
    public MediaKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Poster { get; set; } = "";
    public string Background { get; set; } = "";
    public string ReleaseInfo { get; set; } = "";
    public double ImdbRating { get; set; }
    public List<string> Genres { get; set; } = new();
    public string Description { get; set; } = "";
}

public class EpisodeInfo
{
    public int Id { get; set; }
    public int Season { get; set; }
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public string Overview { get; set; } = "";
    public string Thumbnail { get; set; } = "";
    public string FirstAired { get; set; } = "";
    public double Rating { get; set; }
    public int RuntimeMin { get; set; }
}

public class MediaDetails
{
    public string ImdbId { get; set; } = "";
    public string TmdbId { get; set; } = "";
    public MediaKind Kind { get; set; }
    public string Name { get; set; } = "";
    public string Poster { get; set; } = "";
    public string Background { get; set; } = "";
    public string Logo { get; set; } = "";
    public string ReleaseInfo { get; set; } = "";
    public double ImdbRating { get; set; }
    public string Runtime { get; set; } = "";
    public List<string> Genres { get; set; } = new();
    public string Description { get; set; } = "";
    public string Cast { get; set; } = "";
    public string Director { get; set; } = "";
    public string Country { get; set; } = "";
    public string Awards { get; set; } = "";
    public List<EpisodeInfo> Episodes { get; set; } = new();
    public List<int> Seasons { get; set; } = new();
}

public class WatchProgress
{
    public string ImdbId { get; set; } = "";
    public MediaKind Type { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public double PositionMs { get; set; }
    public double DurationMs { get; set; }
    public string Title { get; set; } = "";
    public string EpisodeName { get; set; } = "";
    public string Poster { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class AppSettings
{
    /// <summary>User-reorderable provider order. Default matches LoLTube v0.12 (movies-first order).</summary>
    public List<ProviderId> ProviderOrder { get; set; } = new() { ProviderId.Vidcore, ProviderId.Vidfast, ProviderId.Mapple };
    public QualityMode Quality { get; set; } = QualityMode.Auto;
    public AspectMode Aspect { get; set; } = AspectMode.Auto;
    public BufferProfile Buffer { get; set; } = BufferProfile.Deep;
    public bool AutoNextEpisode { get; set; } = true;
    public string PreferredSubtitleLang { get; set; } = "en";
    public bool SubtitlesEnabled { get; set; } = true;
    public double LastBandwidthBps { get; set; }
    public SubSize SubtitleSize { get; set; } = SubSize.Normal;
    public SubColor SubtitleColor { get; set; } = SubColor.White;
    public int SubtitleBgPct { get; set; } = 55;
    /// <summary>Per-provider subtitle sync offset in ms (key = provider enum name), range ±60 000.</summary>
    public Dictionary<string, int> SubDelayByProvider { get; set; } = new();
    public int StretchYPct { get; set; } = 100;
    public int StretchXPct { get; set; } = 100;
    public bool AutoCleanOnExit { get; set; } = true;
    /// <summary>Interface zoom: 0 = Auto (resolution-adaptive tiers), else a
    /// manual 90–160 percent override in 5% steps (Ctrl+=/Ctrl+-/Ctrl+0 live).</summary>
    public int UiScalePct { get; set; } = 0;
}

// ── Streaming pipeline types (harvester → resolver → player) ─────────────────

public class StreamCandidate
{
    public string Url { get; set; } = "";
    public StreamKind Kind { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new();
    /// <summary>mapple sub-source id (s25, mapple, s2 …) when captured from the probe.</summary>
    public string MappleSource { get; set; } = "";
    public int MappleSourceHeight { get; set; }
    public long CapturedAtMs { get; set; }
    public bool FromProbe { get; set; }
}

public class SiteSubtitle
{
    public string Url { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>true = captured coupled with the currently playing stream (sync forced 0).</summary>
    public bool Coupled { get; set; }
    public string Lang { get; set; } = "";
    public string Label { get; set; } = "";
}

public class WyzieTrack
{
    public string Lang { get; set; } = "";
    public string Label { get; set; } = "";
    public string Url { get; set; } = "";
    public bool IsHearingImpaired { get; set; }
    public string Ext { get; set; } = "";
}

public class MappleProbeEntry
{
    public string Source { get; set; } = "";
    /// <summary>Max master RESOLUTION height; −1 = offline/failed.</summary>
    public int Height { get; set; }
    public string MasterUrl { get; set; } = "";
}

public class HarvestResult
{
    public List<StreamCandidate> Candidates { get; set; } = new();
    public List<SiteSubtitle> SiteSubs { get; set; } = new();
    public List<WyzieTrack> ListingTracks { get; set; } = new();
    public List<MappleProbeEntry> MappleProbe { get; set; } = new();
    public string ProviderTitle { get; set; } = "";
    public bool Probe4k { get; set; }
    public bool ProbeDoneLive { get; set; }
}

public class ResolvedStream
{
    public string Url { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new();
    public ProviderId Provider { get; set; }
    public string MappleSource { get; set; } = "";
    public int MappleSourceHeight { get; set; }
    /// <summary>Known ladder top (max variant height) at resolve time — drives honest labels.</summary>
    public int LadderTop { get; set; }
    public List<SiteSubtitle> SiteSubs { get; set; } = new();
    public List<WyzieTrack> ListingTracks { get; set; } = new();
}

public class SubtitleCue
{
    public double StartMs { get; set; }
    public double EndMs { get; set; }
    public string Text { get; set; } = "";
}

public class PlayRequest
{
    public string ImdbId { get; set; } = "";
    public string TmdbId { get; set; } = "";
    public MediaKind Kind { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public string Title { get; set; } = "";
    public string EpisodeName { get; set; } = "";
    public string Poster { get; set; } = "";
}
