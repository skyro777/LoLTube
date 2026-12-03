using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Titan.Util;
using System.Windows.Media.Imaging;
using Imazen.WebP;                        // v1.3.1: bundled libwebp decoder (webp posters)

namespace Titan.Services;

/// <summary>
/// Poster/backdrop image cache (Coil port): aggressive disk cache that IGNORES
/// remote cache-control (metahub ships none), LRU 300 MB at
/// %LOCALAPPDATA%\Titan\cache\posters + index.json, memory cache ~200 MB with
/// eviction, 6-way download concurrency, crossfade 140 ms on arrival.
/// </summary>
public static class ImageCache
{
    private const long DiskBudget = 300L * 1024 * 1024;
    private const long DiskEvictTo = 270L * 1024 * 1024;
    private const long MemBudget = 200L * 1024 * 1024;
    private const int Concurrency = 6;

    private static readonly SemaphoreSlim Gate = new(Concurrency, Concurrency);
    private static readonly HttpClient Http = BuildClient();

    private static HttpClient BuildClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8),
            MaxConnectionsPerServer = 8,
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    static ImageCache()
    {
        try
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }
        catch (Exception ex) { AppLog.W("Images", "UA header setup: " + ex.Message); }
    }

    private sealed class MemEntry
    {
        public ImageSource Src = null!;
        public long Bytes;
        public DateTime Last = DateTime.UtcNow;
    }

    private sealed class DiskEntry
    {
        public string File { get; set; } = "";
        public long Bytes { get; set; }
        public DateTime Last { get; set; } = DateTime.UtcNow;
    }

    private static readonly ConcurrentDictionary<string, MemEntry> Mem = new();
    private static readonly object DiskGate = new();
    private static Dictionary<string, DiskEntry> _diskIndex = new();

    private static string CacheDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan", "cache", "posters");

    private static string IndexFile => Path.Combine(CacheDir, "index.json");

    private static void EnsureDir()
    {
        Directory.CreateDirectory(CacheDir);
        if (_diskIndex.Count == 0 && File.Exists(IndexFile))
        {
            try
            {
                var idx = JsonSerializer.Deserialize<Dictionary<string, DiskEntry>>(File.ReadAllText(IndexFile));
                if (idx is not null) _diskIndex = idx;
            }
            catch (Exception ex) { AppLog.W("Images", "index.json unreadable — rebuilding: " + ex.Message); }
        }
    }

    /// <summary>Loads a poster/backdrop (null on failure). decodeHeight 0 = native size.</summary>
    public static async Task<ImageSource?> GetAsync(string url, int decodeHeight = 0)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var memKey = url + "|" + decodeHeight;
        if (Mem.TryGetValue(memKey, out var hit))
        {
            hit.Last = DateTime.UtcNow;
            return hit.Src;
        }
        try
        {
            EnsureDir();

            // ── 1. disk cache (aggressive — cache headers ignored on purpose)
            string? diskFile = null;
            long diskBytes = 0;
            lock (DiskGate)
            {
                if (_diskIndex.TryGetValue(url, out var e) && File.Exists(e.File))
                {
                    e.Last = DateTime.UtcNow;
                    diskFile = e.File;
                    diskBytes = e.Bytes;
                }
            }
            if (diskFile is not null)
            {
                var fromDisk = await DecodeFileAsync(diskFile, decodeHeight).ConfigureAwait(false);
                if (fromDisk is not null)
                {
                    Remember(memKey, fromDisk, diskBytes);
                    lock (DiskGate) SaveIndex();
                    return fromDisk;
                }
                // cache read error → bypass + refetch (ignore-on-error doctrine)
                lock (DiskGate) _diskIndex.Remove(url);
            }

            // ── 2. network (6-way concurrency limiter)
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Mem.TryGetValue(memKey, out var second))
                {
                    second.Last = DateTime.UtcNow;
                    return second.Src;
                }

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    AppLog.W("Images", $"download {(int)resp.StatusCode} for {url}");
                    return null;
                }
                var bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                if (bytes.Length == 0) return null;

                var src = await DecodeBytesAsync(bytes, decodeHeight).ConfigureAwait(false);

                // v1.3.1: metahub's CDN serves the SAME poster as JPEG when asked
                // (?format=jpg — verified live). If the primary bytes failed to
                // decode (webp on a machine with neither the Store WebP codec nor
                // the bundled decoder available), refetch once as jpeg.
                if (src is null && !url.Contains("format=jpg", StringComparison.Ordinal))
                {
                    try
                    {
                        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        using var resp2 = await Http.GetAsync(url + "?format=jpg", cts2.Token).ConfigureAwait(false);
                        if (resp2.IsSuccessStatusCode)
                        {
                            var jpgBytes = await resp2.Content.ReadAsByteArrayAsync(cts2.Token).ConfigureAwait(false);
                            if (jpgBytes.Length > 0)
                            {
                                src = await DecodeBytesAsync(jpgBytes, decodeHeight).ConfigureAwait(false);
                                if (src is not null)
                                {
                                    AppLog.I("Images", "decoded via ?format=jpg fallback (webp decoder unavailable)");
                                    bytes = jpgBytes;   // cache the decodable copy
                                }
                            }
                        }
                    }
                    catch { /* fallback only — the primary failure already logged */ }
                }

                if (src is null) return null;

                // v1.3.1: the disk cache is written ONLY after a successful
                // decode. The old write-before-decode poisoned the cache with
                // indecodable webp bytes: every later hit ran disk → decode
                // fail → drop index entry → full re-download → poison again,
                // forever (the "decode failed" storm in the v1.3.0 session log).
                var file = Path.Combine(CacheDir, HashName(url) + ".img");
                try { await File.WriteAllBytesAsync(file, bytes).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.W("Images", "cache write failed: " + ex.Message); }

                lock (DiskGate)
                {
                    _diskIndex[url] = new DiskEntry { File = file, Bytes = bytes.Length, Last = DateTime.UtcNow };
                    EvictDisk();
                    SaveIndex();
                }

                Remember(memKey, src, bytes.Length);
                return src;
            }
            finally { Gate.Release(); }
        }
        catch (Exception ex)
        {
            AppLog.E("Images", "GetAsync failed: " + url, ex);
            return null;
        }
    }

    private static void Remember(string memKey, ImageSource? src, long rawBytes)
    {
        if (src is null) return;
        var estimate = Math.Max(rawBytes, EstimateBytes(src));
        Mem[memKey] = new MemEntry { Src = src, Bytes = estimate };
        TrimMemory();
    }

    private static long EstimateBytes(ImageSource src)
        => src is BitmapImage bmp && bmp.PixelWidth > 0
            ? (long)bmp.PixelWidth * bmp.PixelHeight * 4 + 2048
            : 512 * 512 * 4L;

    private static void TrimMemory()
    {
        var total = Mem.Values.Sum(v => v.Bytes);
        if (total <= MemBudget) return;
        var victims = Mem.OrderBy(kv => kv.Value.Last).ToList();
        foreach (var kv in victims)
        {
            total -= kv.Value.Bytes;
            Mem.TryRemove(kv.Key, out _);
            if (total <= MemBudget) break;
        }
        AppLog.I("Images", "memory cache trimmed to " + total / (1024 * 1024) + " MB");
    }

    private static string HashName(string url)
    {
        var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexString(bytes);
    }

    // ── disk eviction (caller holds DiskGate) ──────────────────────────────────
    private static void EvictDisk()
    {
        var total = _diskIndex.Values.Sum(v => v.Bytes);
        if (total <= DiskBudget) return;
        var victims = _diskIndex.OrderBy(kv => kv.Value.Last).ToList();
        foreach (var kv in victims)
        {
            try { if (File.Exists(kv.Value.File)) File.Delete(kv.Value.File); }
            catch (Exception ex) { AppLog.W("Images", "evict delete failed: " + kv.Value.File + " " + ex.Message); }
            _diskIndex.Remove(kv.Key);
            total -= kv.Value.Bytes;
            if (total <= DiskEvictTo) break;
        }
        AppLog.I("Images", "disk cache evicted → " + total / (1024 * 1024) + " MB");
    }

    private static void SaveIndex()
    {
        try
        {
            var tmp = IndexFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_diskIndex));
            if (File.Exists(IndexFile)) File.Delete(IndexFile);
            File.Move(tmp, IndexFile);
        }
        catch (Exception ex)
        {
            AppLog.W("Images", "index save failed: " + ex.Message);
        }
    }

    // ── decoding happens on the thread pool; results are frozen ────────────────
    private static Task<ImageSource?> DecodeBytesAsync(byte[] bytes, int decodeHeight)
        => Task.Run(() => TryDecode(bytes, decodeHeight));

    private static async Task<ImageSource?> DecodeFileAsync(string path, int decodeHeight)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            return await Task.Run(() => TryDecode(bytes, decodeHeight)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.W("Images", "disk read failed: " + path + " " + ex.Message);
            return null;
        }
    }

    private static ImageSource? TryDecode(byte[] bytes, int decodeHeight)
    {
        // v1.3.1: webp first — metahub serves ~46% of posters as webp and
        // WPF/WIC has no in-box webp decoder (Store "WebP Image Extensions"
        // only). The bundled libwebp path decodes straight to BGRA pixels.
        if (IsWebP(bytes))
        {
            var webp = TryDecodeWebP(bytes, decodeHeight);
            if (webp is not null) return webp;
            AppLog.W("Images", "bundled webp decoder failed — falling through to WIC");
        }
        try
        {
            var img = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.StreamSource = ms;
            if (decodeHeight > 0) img.DecodePixelHeight = decodeHeight;
            img.EndInit();
            if (img.CanFreeze) img.Freeze();
            return img;
        }
        catch (Exception ex)
        {
            AppLog.W("Images", "decode failed (" + bytes.Length + " bytes): " + ex.Message);
            return null;
        }
    }

    /// <summary>RIFF….WEBP magic sniff (RFC 9649). Kept local so the WIC path
    /// (JPEG/PNG) never touches the native decoder.</summary>
    private static bool IsWebP(byte[] b)
    {
        try { return b.Length >= 12 && WebPDecoder.IsWebP(b); }
        catch { return false; }   // decoder lib missing → not webp-decodable anyway
    }

    /// <summary>libwebp → BGRA byte[] → BitmapSource.Create (stride = w*4),
    /// scaled to decodeHeight via TransformedBitmap to mirror the WPF
    /// DecodePixelHeight contract. Frozen for cross-thread use.</summary>
    private static ImageSource? TryDecodeWebP(byte[] bytes, int decodeHeight)
    {
        try
        {
            var pixels = WebPDecoder.Decode(bytes, out int w, out int h);   // BGRA
            if (w <= 0 || h <= 0 || pixels is null || pixels.Length < w * h * 4) return null;
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            if (decodeHeight > 0 && h > decodeHeight)
            {
                var scale = (double)decodeHeight / h;
                var tb = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
                if (tb.CanFreeze) tb.Freeze();
                return tb;
            }
            if (bmp.CanFreeze) bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            AppLog.W("Images", "webp decode failed (" + bytes.Length + " bytes): " + ex.Message);
            return null;
        }
    }

    /// <summary>Crossfade parity: swaps the image source with a 140 ms fade.
    /// Must be called on the UI thread.</summary>
    public static void ApplyWithFade(Image image, ImageSource? src)
    {
        if (image is null || src is null) return;
        image.Source = src;
        image.Opacity = 0;
        image.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
    }

    /// <summary>Current disk cache size in bytes (settings storage panel).</summary>
    public static long DiskBytesUsed()
    {
        try
        {
            if (!Directory.Exists(CacheDir)) return 0;
            return Directory.EnumerateFiles(CacheDir, "*", SearchOption.AllDirectories)
                .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0; } });
        }
        catch (Exception ex)
        {
            AppLog.W("Images", "size probe failed: " + ex.Message);
            return 0;
        }
    }
}
