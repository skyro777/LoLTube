using System.Text.Json;
using System.Text.Json.Serialization;
using Titan.Util;

namespace Titan.Data;

/// <summary>
/// User settings, persisted as JSON at %LOCALAPPDATA%\Titan\settings.json
/// (enum values serialized as strings, contract §4). Port of Kotlin Stores.kt
/// SettingsStore (DataStore → single JSON file on Windows).
///
/// <see cref="S"/> is the LIVE mutable instance — callers mutate it and call
/// <see cref="Save"/> (debounced ~1 s) or <see cref="SaveNow"/> (app exit).
/// Thread-safe: the debounced write serializes the pending snapshot, never a
/// concurrently-mutating object.
/// </summary>
public sealed class SettingsStore
{
    private static readonly Lazy<SettingsStore> CurrentLazy =
        new(() => new SettingsStore(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The singleton (Kotlin SettingsStore object semantics).</summary>
    public static SettingsStore Current => CurrentLazy.Value;

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true,
    };

    /// <summary>The old shipped Android default — silently migrated to the new Vidcore-first order.</summary>
    private static readonly List<ProviderId> LegacyDefaultOrder =
        new() { ProviderId.Vidfast, ProviderId.Vidcore, ProviderId.Mapple };

    private readonly object _gate = new();
    private readonly System.Threading.Timer? _debounce;
    private volatile string? _pendingJson;

    /// <summary>The live settings instance.</summary>
    public AppSettings S { get; }

    private SettingsStore()
    {
        S = Load() ?? new AppSettings();
        NormalizeOrder();
        try { Directory.CreateDirectory(Dir); }
        catch (Exception ex) { AppLog.W("Settings", "settings dir create failed: " + ex.Message); }
        _debounce = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Persist the current settings, debounced ~1 s — rapid UI mutations (sliders,
    /// sub sync nudges) coalesce into one write. Serialization happens on the
    /// CALLER's thread (usually the UI thread — the mutations happen there too),
    /// so no concurrently-mutating object is ever serialized.
    /// </summary>
    public void Save()
    {
        var json = Serialize();
        if (json is null) return; // a failed serialize must never overwrite the file
        lock (_gate) { _pendingJson = json; }
        try { _debounce?.Change(1000, Timeout.Infinite); }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    /// <summary>Persist immediately (app exit / critical points). Cancels any pending debounce.</summary>
    public void SaveNow()
    {
        var json = Serialize();
        if (json is null) return;
        lock (_gate)
        {
            _pendingJson = null;
            try { _debounce?.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
        WriteFile(json);
    }

    private void Flush()
    {
        string? json;
        lock (_gate)
        {
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json is not null) WriteFile(json);
    }

    /// <summary>Serialize the live instance — on failure (concurrent mutation)
    /// returns null so the pending snapshot is left untouched, never replaced
    /// with an empty document.</summary>
    private string? Serialize()
    {
        try { return JsonSerializer.Serialize(S, JsonOpts); }
        catch (Exception ex)
        {
            AppLog.E("Settings", "settings serialize failed", ex);
            return null;
        }
    }

    private static AppSettings? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
            return settings;
        }
        catch (Exception ex)
        {
            AppLog.E("Settings", $"settings corrupt, resetting: {ex.Message}");
            return null;
        }
    }

    /// <summary>Provider order normalization (Kotlin parseProviders): append any
    /// missing providers, migrate the legacy Vidfast-first default to Vidcore-first.</summary>
    private void NormalizeOrder()
    {
        var order = S.ProviderOrder;
        if (order is null || order.Count == 0)
        {
            S.ProviderOrder = new List<ProviderId> { ProviderId.Vidcore, ProviderId.Vidfast, ProviderId.Mapple };
            return;
        }
        var parsed = order.Where(p => Enum.IsDefined(p)).Distinct().ToList();
        if (parsed.Count == 0)
        {
            S.ProviderOrder = new List<ProviderId> { ProviderId.Vidcore, ProviderId.Vidfast, ProviderId.Mapple };
            return;
        }
        var missing = Enum.GetValues<ProviderId>().Where(p => !parsed.Contains(p));
        var full = parsed.Concat(missing).ToList();
        if (full.SequenceEqual(LegacyDefaultOrder))
            full = new List<ProviderId> { ProviderId.Vidcore, ProviderId.Vidfast, ProviderId.Mapple };
        S.ProviderOrder = full;
    }

    private static readonly object FileGate = new();

    private static void WriteFile(string json)
    {
        lock (FileGate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch (Exception ex)
            {
                AppLog.E("Settings", "settings write failed", ex);
            }
        }
    }
}

/// <summary>
/// Watch progress persistence (continue watching + resume), JSON at
/// %LOCALAPPDATA%\Titan\progress.json. Port of Kotlin ProgressStore.
/// Entries are keyed {imdbId}:{season}:{episode}, capped at the newest 200.
/// </summary>
public sealed class ProgressStore
{
    private static readonly Lazy<ProgressStore> CurrentLazy =
        new(() => new ProgressStore(), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The singleton.</summary>
    public static ProgressStore Current => CurrentLazy.Value;

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan");
    private static readonly string FilePath = Path.Combine(Dir, "progress.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private const int MaxEntries = 200;
    private const int ContinueMinPositionMs = 30_000;
    private const int ContinueMaxCompletionPct = 95;
    private const int WatchedCompletionPct = 90;

    private readonly object _gate = new();
    private List<WatchProgress> _items;

    /// <summary>
    /// The show the caller is working with — EpisodeInfo carries no imdb id
    /// (contract model), so <see cref="IsWatched"/> resolves the current show
    /// from the most recent imdb-scoped call (Get/Save/Remove). Call sites
    /// (details screen, player episodes menu) always establish it around their
    /// episode queries.
    /// </summary>
    private string? _contextImdb;

    private ProgressStore()
    {
        _items = Load();
        try { Directory.CreateDirectory(Dir); }
        catch (Exception ex) { AppLog.W("Progress", "progress dir create failed: " + ex.Message); }
    }

    private static string KeyOf(WatchProgress w) => $"{w.ImdbId}:{w.Season}:{w.Episode}";

    /// <summary>
    /// Save (upsert) one entry: replaces the entry with the same
    /// {imdb}:{season}:{episode} key, then trims to the newest 200.
    /// </summary>
    public void Save(WatchProgress wp)
    {
        lock (_gate)
        {
            _contextImdb = wp.ImdbId;
            _items.RemoveAll(w => KeyOf(w) == KeyOf(wp));
            _items.Add(wp);
            _items = _items
                .OrderByDescending(w => w.UpdatedAt)
                .Take(MaxEntries)
                .ToList();
            Persist();
        }
    }

    /// <summary>Continue-watching list: only entries with meaningful progress
    /// (&gt; 30 s and &lt; 95% complete), top 20 by UpdatedAt.</summary>
    public List<WatchProgress> ContinueWatching()
    {
        lock (_gate)
        {
            return _items
                .Where(w => w.PositionMs > ContinueMinPositionMs
                            && (w.DurationMs <= 0
                                || w.PositionMs < w.DurationMs * ContinueMaxCompletionPct / 100))
                .OrderByDescending(w => w.UpdatedAt)
                .Take(20)
                .ToList();
        }
    }

    /// <summary>The stored progress of one episode (exact imdb/season/episode match).</summary>
    public WatchProgress? Get(string imdbId, int season, int episode)
    {
        lock (_gate)
        {
            _contextImdb = imdbId;
            return _items.FirstOrDefault(w =>
                w.ImdbId == imdbId && w.Season == season && w.Episode == episode);
        }
    }

    /// <summary>
    /// All progress entries of one show, keyed "season:episode" (episodes with
    /// both values set) — the details screen's episode progress map.
    /// </summary>
    public Dictionary<string, WatchProgress> AllForShow(string imdbId)
    {
        lock (_gate)
        {
            _contextImdb = imdbId;
            return _items
                .Where(w => w.ImdbId == imdbId)
                .GroupBy(w => $"{w.Season}:{w.Episode}")
                .ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.UpdatedAt).First());
        }
    }

    /// <summary>
    /// Was this episode watched to the end (position &gt; 90% of a known
    /// duration, Kotlin watchedEpisodes)? Series entries only — movies keep
    /// their progress entry as-is.
    /// </summary>
    public bool IsWatched(EpisodeInfo ep)
    {
        lock (_gate)
        {
            var imdb = _contextImdb;
            if (string.IsNullOrEmpty(imdb)) return false;
            return _items.Any(w =>
                w.ImdbId == imdb
                && w.Type == MediaKind.Series
                && w.Season == ep.Season
                && w.Episode == ep.Number
                && w.DurationMs > 0
                && w.PositionMs > w.DurationMs * WatchedCompletionPct / 100);
        }
    }

    /// <summary>Remove every stored entry of one show of the given type
    /// (e.g. clearing a finished movie out of continue watching).</summary>
    public void Remove(string imdbId, MediaKind type)
    {
        lock (_gate)
        {
            _contextImdb = imdbId;
            var before = _items.Count;
            _items = _items.Where(w => !(w.ImdbId == imdbId && w.Type == type)).ToList();
            if (_items.Count != before) Persist();
        }
    }

    private static List<WatchProgress> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<WatchProgress>();
            var json = File.ReadAllText(FilePath);
            var items = JsonSerializer.Deserialize<List<WatchProgress>>(json, JsonOpts);
            return items ?? new List<WatchProgress>();
        }
        catch (Exception ex)
        {
            AppLog.E("Progress", $"corrupt store, resetting: {ex.Message}");
            return new List<WatchProgress>();
        }
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(_items, JsonOpts);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(FilePath)) File.Delete(FilePath);
            File.Move(tmp, FilePath);
        }
        catch (Exception ex)
        {
            AppLog.E("Progress", "progress write failed", ex);
        }
    }
}
