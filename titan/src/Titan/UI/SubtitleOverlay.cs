using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Titan.Data;
using Titan.Util;

namespace Titan.UI;

/// <summary>
/// Site-style subtitle overlay: renders the active cue (multi-line, wrapped)
/// with a background plate, styled live from settings (size = base 4.2% of
/// height × size multiplier, color map, plate opacity = SubtitleBgPct × 0.78).
/// The owning PlayerView feeds cues + position + sync offset (100 ms cadence).
/// </summary>
public class SubtitleOverlay : ContentControl
{
    private List<SubtitleCue> _cues = new();
    private double _positionMs;
    private int _syncOffsetMs;
    private SubtitleCue? _active;
    private double _fontSize = 22;

    private readonly Grid _root;
    private readonly Border _plate;
    private readonly TextBlock _text;

    public SubtitleOverlay()
    {
        Focusable = false;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Bottom;
        HorizontalAlignment = HorizontalAlignment.Stretch;

        _text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            FontFamily = new FontFamily("Segoe UI, Segoe UI Variable Text"),
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 2000,
        };
        _plate = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0)),
            Padding = new Thickness(10, 4, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = _text,
        };
        _root = new Grid
        {
            Margin = new Thickness(0, 0, 0, 60),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _root.Children.Add(_plate);
        Content = _root;
        SizeChanged += (_, _) => { RecomputeStyle(); RenderActive(); };
        RecomputeStyle();
    }

    /// <summary>Replace the cue list (sorted or unsorted — sorted here).</summary>
    public void SetCues(List<SubtitleCue>? cues)
    {
        _cues = cues is null ? new List<SubtitleCue>() : cues.OrderBy(c => c.StartMs).ToList();
        _active = null;
        RenderActive();
    }

    public void SetSyncOffsetMs(int offsetMs)
    {
        if (_syncOffsetMs == offsetMs) return;
        _syncOffsetMs = offsetMs;
        RenderActive();
    }

    /// <summary>Called by the owning PlayerView on the TimePos cadence (~100 ms).</summary>
    public void SetPositionMs(double positionMs)
    {
        if (Math.Abs(_positionMs - positionMs) < 20) return;
        _positionMs = positionMs;
        RenderActive();
    }

    /// <summary>Binary-search the active cue for the effective position
    /// (endMs &gt; pos &gt; startMs after applying the sync offset).</summary>
    private SubtitleCue? FindActive()
    {
        if (_cues.Count == 0) return null;
        // effective subtitle clock: positive delay → subs appear later
        var eff = _positionMs - _syncOffsetMs;
        var lo = 0;
        var hi = _cues.Count - 1;
        // last cue with StartMs <= eff
        var idx = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (_cues[mid].StartMs <= eff) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        // walk back over possible overlapping cues
        for (var i = idx; i >= 0 && i > idx - 4; i--)
        {
            if (_cues[i].EndMs > eff) return _cues[i];
        }
        return null;
    }

    private void RenderActive()
    {
        var cue = FindActive();
        if (ReferenceEquals(cue, _active) && _active is not null) return;
        _active = cue;

        var settings = SettingsStore.Current.S;
        if (cue is null || !settings.SubtitlesEnabled)
        {
            _plate.Visibility = Visibility.Collapsed;
            return;
        }
        _plate.Visibility = Visibility.Visible;
        _text.Text = cue.Text.Replace("\r\n", "\n");
        ApplyStyle(settings);
    }

    private void RecomputeStyle()
    {
        _fontSize = Math.Max(12, ActualHeight * 0.042);
        ApplyStyle(SettingsStore.Current.S);
    }

    private void ApplyStyle(AppSettings s)
    {
        var mult = s.SubtitleSize switch
        {
            SubSize.Small => 0.8,
            SubSize.Normal => 1.0,
            SubSize.Large => 1.25,
            SubSize.Xl => 1.5,
            _ => 1.0,
        };
        var size = _fontSize * mult;
        _text.FontSize = size;
        _text.MaxWidth = Math.Max(200, ActualWidth * 0.85);
        _text.MaxHeight = Math.Ceiling(size * 1.35 * 3); // max 3 lines
        _text.TextTrimming = TextTrimming.CharacterEllipsis;
        _text.Foreground = s.SubtitleColor switch
        {
            SubColor.White => new SolidColorBrush(Color.FromRgb(0xFF, 0xFF, 0xFF)),
            SubColor.Yellow => new SolidColorBrush(Color.FromRgb(0xFF, 0xE0, 0x62)),
            SubColor.Cyan => new SolidColorBrush(Color.FromRgb(0x6F, 0xE9, 0xF5)),
            SubColor.Silver => new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xCC)),
            _ => Brushes.White,
        };
        var plateAlpha = (byte)Math.Round(Math.Clamp(s.SubtitleBgPct * 0.78, 0, 100) * 2.55);
        _plate.Background = new SolidColorBrush(Color.FromArgb(plateAlpha, 0x00, 0x00, 0x00));
        _root.Margin = new Thickness(0, 0, 0, Math.Max(24, ActualHeight * 0.06));
    }
}
