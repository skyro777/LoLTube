using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Titan.Data;
using Titan.Services;
using Titan.UI;
using Titan.Util;

namespace Titan.Views;

/// <summary>
/// Settings screen (SettingsScreen.kt port — spec §1.3): Playback / Episodes /
/// Subtitles / Subtitle sync / Sources / Storage / Diagnostics cards, all bound
/// to Titan.Data.SettingsStore.Current.S with Save on change.
/// </summary>
public partial class SettingsView : UserControl
{
    private static readonly (string Code, string Label)[] SubLanguages =
    {
        ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"),
        ("it", "Italian"), ("pt", "Portuguese"), ("ru", "Russian"), ("hi", "Hindi"),
        ("ar", "Arabic"), ("tr", "Turkish"), ("ja", "Japanese"), ("ko", "Korean"),
        ("zh", "Chinese"), ("nl", "Dutch"), ("off", "Off (no auto subtitle)"),
    };

    private TextBlock? _storageUsedText;

    public SettingsView()
    {
        InitializeComponent();
        // resolution/DPI adaptive zoom — applies to this whole view
        UiScale.Apply((Grid)Content);
        Ui.Run(BuildAll, "settings build");
        Loaded += (_, _) => Ui.Async(RefreshStorageUsed, "storage size");
        Loaded += (_, _) => Ui.Run(() => Focus(), "settings focus");
    }

    private static AppSettings S => SettingsStore.Current.S;

    private static void Save() => Ui.Run(() =>
    {
        try { SettingsStore.Current.Save(); }
        catch (Exception ex) { AppLog.E("Settings", "save failed", ex); }
    }, "settings save");

    // ── card scaffolding ─────────────────────────────────────────────────────
    private static Border Card(string title)
    {
        var header = new SectionHeader(title);
        var content = new StackPanel { Margin = new Thickness(4, 2, 4, 0) };
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x10, 0x12, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x23, 0x26, 0x36)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 12, 18, 16),
            Margin = new Thickness(0, 0, 0, 14),
            Child = new StackPanel(),
        };
        var inner = (StackPanel)card.Child;
        inner.Children.Add(header);
        inner.Children.Add(content);
        card.Tag = content;
        return card;
    }

    private static StackPanel CardBody(Border card) => (StackPanel)card.Tag;

    private static TextBlock Description(string text) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 8),
    };

    private static TextBlock SubHeader(string text) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
        Margin = new Thickness(0, 10, 0, 4),
    };

    private void BuildAll()
    {
        BuildInterfaceCard();
        BuildPlaybackCard();
        BuildEpisodesCard();
        BuildSubtitlesCard();
        BuildSyncCard();
        BuildSourcesCard();
        BuildStorageCard();
        BuildDiagnosticsCard();
    }

    // ── Interface card (resolution/DPI adaptive zoom) ─────────────────────
    private void BuildInterfaceCard()
    {
        var card = Card("Interface");
        var body = CardBody(card);

        body.Children.Add(Description(
            "Titan adapts its interface size to this PC's screen (Auto), with a manual zoom " +
            "for personal comfort. Shortcuts: Ctrl+= bigger · Ctrl+− smaller · Ctrl+0 auto."));

        var isAuto = S.UiScalePct == 0;
        var autoInfo = new TextBlock
        {
            Text = $"Auto currently resolves to ≈{Math.Round(UiScale.Current * 100)}% " +
                   $"(work area {Math.Round(UiScale.WorkAreaDipHeight(System.Windows.Application.Current?.MainWindow))} px dips)",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            Margin = new Thickness(0, 0, 0, 8),
        };

        body.Children.Add(OptionRow("Auto — adjust to this PC (recommended)", isAuto, () =>
        {
            S.UiScalePct = 0;
            Save();
            UiScale.SetAuto(MainWindowOfApp());
            Rebuild();
        }));

        var manualPct = isAuto ? (int)Math.Round(UiScale.Current * 100) : S.UiScalePct;
        body.Children.Add(SubHeader("Manual zoom"));
        var row = MakeUiScaleSlider(manualPct, isAuto, pct =>
        {
            S.UiScalePct = pct;
            Save();
            UiScale.SetManual(pct);
        });
        body.Children.Add(row);
        if (isAuto) body.Children.Add(autoInfo);
        CardsHost.Children.Add(card);
    }

    private static Window? MainWindowOfApp() =>
        System.Windows.Application.Current?.MainWindow;

    private StackPanel MakeUiScaleSlider(int initial, bool isAuto, Action<int> onCommit)
    {
        var valueText = new TextBlock
        {
            Text = (isAuto ? "auto" : initial + "%"),
            FontSize = 12.5,
            Width = 48,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var name = new TextBlock
        {
            Text = "Interface zoom",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            VerticalAlignment = VerticalAlignment.Center,
            Width = 150,
        };
        var slider = new Slider
        {
            Minimum = 90,
            Maximum = 160,
            Value = Math.Clamp(initial, 90, 160),
            Width = 240,
            VerticalAlignment = VerticalAlignment.Center,
            IsSnapToTickEnabled = true,
            TickFrequency = 5,
        };
        slider.ValueChanged += (_, _) =>
        {
            var v = (int)Math.Round(slider.Value / 5.0) * 5;
            valueText.Text = v + "%";
        };
        slider.MouseLeftButtonUp += (_, _) => Ui.Run(() =>
        {
            var v = (int)Math.Round(slider.Value / 5.0) * 5;
            onCommit(Math.Clamp(v, 90, 160));
        }, "ui zoom commit");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(name);
        row.Children.Add(slider);
        row.Children.Add(valueText);
        return row;
    }

    // ── option row (radio-style) ──────────────────────────────────────────────
    private Button OptionRow(string label, bool selected, Action onClick)
    {
        var btn = new Button { Content = label };
        try { btn.Style = (Style)FindResource("OptionRowStyle"); } catch { /* plain fallback */ }
        if (selected)
        {
            btn.Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6));
            btn.Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x26, 0x2A, 0x3F));
            btn.FontWeight = FontWeights.SemiBold;
        }
        btn.Click += (_, _) => Ui.Run(onClick, "option click");
        return btn;
    }

    // ── Playback card ─────────────────────────────────────────────────────────
    private void BuildPlaybackCard()
    {
        var card = Card("Playback");
        var body = CardBody(card);

        body.Children.Add(SubHeader("Default quality"));
        foreach (QualityMode mode in Enum.GetValues<QualityMode>())
        {
            var m = mode;
            body.Children.Add(OptionRow(QualityLabel(m), S.Quality == m, () =>
            {
                S.Quality = m;
                Save();
                Rebuild();
            }));
        }

        body.Children.Add(SubHeader("Aspect ratio"));
        foreach (AspectMode mode in Enum.GetValues<AspectMode>())
        {
            var m = mode;
            body.Children.Add(OptionRow(AspectLabel(m), S.Aspect == m, () =>
            {
                S.Aspect = m;
                Save();
                Rebuild();
            }));
        }

        body.Children.Add(SubHeader("Manual stretch"));
        body.Children.Add(Description("Per-axis stretch on top of cover fit (100–160%). Applied live while playing."));
        body.Children.Add(MakeStretchSlider("Vertical stretch", S.StretchYPct, v => S.StretchYPct = v));
        body.Children.Add(MakeStretchSlider("Horizontal stretch", S.StretchXPct, v => S.StretchXPct = v));

        body.Children.Add(SubHeader("Buffer profile (4K smoothness)"));
        body.Children.Add(Description(
            "Deep 4K is recommended — it spends more RAM so 4K plays without buffering. " +
            "Balanced/Low memory trade read-ahead for low-RAM machines."));
        foreach (BufferProfile mode in Enum.GetValues<BufferProfile>())
        {
            var m = mode;
            body.Children.Add(OptionRow(BufferLabel(m), S.Buffer == m, () =>
            {
                S.Buffer = m;
                Save();
                Rebuild();
            }));
        }
        CardsHost.Children.Add(card);
    }

    private static string QualityLabel(QualityMode m) => m switch
    {
        QualityMode.Auto => "Auto — adaptive, up to 4K",
        QualityMode.Max => "4K lock — always top rendition (2160p)",
        QualityMode.Cap1080 => "Cap at 1080p (smoothest HD)",
        QualityMode.Cap720 => "Cap at 720p (slow lines)",
        _ => m.ToString(),
    };

    private static string AspectLabel(AspectMode m) => m switch
    {
        AspectMode.Auto => "Auto — no black bars (stretch to fit)",
        AspectMode.Fit => "Fit — letterbox with black bars",
        AspectMode.Fill => "Fill — stretch, ignore ratio",
        AspectMode.Zoom => "Zoom — fill screen, crop edges",
        _ => m.ToString(),
    };

    private static string BufferLabel(BufferProfile m) => m switch
    {
        BufferProfile.Deep => "Deep 4K (45–120 s buffer) — recommended, more RAM, zero stalls",
        BufferProfile.Smooth => "Smooth 4K (30–90 s buffer)",
        BufferProfile.Balanced => "Balanced (20–60 s buffer)",
        BufferProfile.Low => "Low memory (10–30 s buffer)",
        _ => m.ToString(),
    };

    private StackPanel MakeStretchSlider(string label, int initial, Action<int> onCommit)
    {
        var valueText = new TextBlock
        {
            Text = initial + "%",
            FontSize = 12.5,
            Width = 48,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var name = new TextBlock
        {
            Text = label,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            VerticalAlignment = VerticalAlignment.Center,
            Width = 150,
        };
        var slider = new Slider
        {
            Minimum = 100,
            Maximum = 160,
            Value = initial,
            Width = 240,
            VerticalAlignment = VerticalAlignment.Center,
        };
        slider.ValueChanged += (_, _) => valueText.Text = (int)slider.Value + "%";
        slider.MouseLeftButtonUp += (_, _) => Ui.Run(() => { onCommit((int)slider.Value); Save(); ApplyPlayerAspect(); }, "stretch commit");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        row.Children.Add(name);
        row.Children.Add(slider);
        row.Children.Add(valueText);
        return row;
    }

    private static void ApplyPlayerAspect()
    {
        try
        {
            var ctrl = PlayerView.Current?.Controller;
            if (ctrl is null) return;
            ctrl.SetAspect(S.Aspect);
            ctrl.SetStretch(S.StretchXPct, S.StretchYPct);
        }
        catch (Exception ex) { AppLog.W("Settings", "live aspect apply: " + ex.Message); }
    }

    // ── Episodes card ─────────────────────────────────────────────────────────
    private void BuildEpisodesCard()
    {
        var card = Card("Episodes");
        var body = CardBody(card);
        body.Children.Add(Description("When an episode ends, the next one starts after an 8 s countdown."));
        var row = MakeToggleRow("Auto-play next episode", S.AutoNextEpisode, v =>
        {
            S.AutoNextEpisode = v;
            Save();
        });
        body.Children.Add(row);
        CardsHost.Children.Add(card);
    }

    private static StackPanel MakeToggleRow(string label, bool initial, Action<bool> onChange)
    {
        var toggle = new ToggleSwitch { IsChecked = initial };
        toggle.Toggled += (_, _) => Ui.Run(() => onChange(toggle.IsChecked), "toggle");
        var text = new TextBlock
        {
            Text = label,
            FontSize = 13.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(toggle, 1);
        host.Children.Add(text);
        host.Children.Add(toggle);
        return new StackPanel { Children = { host }, Margin = new Thickness(0, 6, 0, 6) };
    }

    // ── Subtitles card ────────────────────────────────────────────────────────
    private void BuildSubtitlesCard()
    {
        var card = Card("Subtitles");
        var body = CardBody(card);

        body.Children.Add(MakeToggleRow("Subtitles enabled", S.SubtitlesEnabled, v =>
        {
            S.SubtitlesEnabled = v;
            Save();
        }));

        body.Children.Add(SubHeader("Language"));
        var langBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, Width = 300, MinWidth = 240 };
        var selectedIdx = 0;
        for (var i = 0; i < SubLanguages.Length; i++)
        {
            langBox.Items.Add(SubLanguages[i].Label);
            if (SubLanguages[i].Code == S.PreferredSubtitleLang) selectedIdx = i;
        }
        langBox.SelectedIndex = selectedIdx;
        langBox.SelectionChanged += (_, e) => Ui.Run(() =>
        {
            var idx = langBox.SelectedIndex;
            if (idx >= 0 && idx < SubLanguages.Length)
            {
                S.PreferredSubtitleLang = SubLanguages[idx].Code;
                Save();
            }
        }, "language select");
        body.Children.Add(langBox);

        body.Children.Add(SubHeader("Size"));
        foreach (SubSize size in Enum.GetValues<SubSize>())
        {
            var m = size;
            body.Children.Add(OptionRow(SubSizeLabel(m), S.SubtitleSize == m, () =>
            {
                S.SubtitleSize = m;
                Save();
                Rebuild();
            }));
        }

        body.Children.Add(SubHeader("Color"));
        var colorRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 8) };
        foreach (SubColor c in Enum.GetValues<SubColor>())
        {
            var color = c;
            var swatch = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(999),
                Margin = new Thickness(0, 0, 12, 0),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(SubColorBrush(color)),
                BorderThickness = new Thickness(2),
                BorderBrush = S.SubtitleColor == color
                    ? new SolidColorBrush(Color.FromRgb(0x4A, 0x5D, 0xFF))
                    : new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x42)),
                ToolTip = color.ToString(),
            };
            swatch.MouseLeftButtonUp += (_, _) => Ui.Run(() =>
            {
                S.SubtitleColor = color;
                Save();
                Rebuild();
            }, "sub color");
            colorRow.Children.Add(swatch);
        }
        body.Children.Add(colorRow);

        body.Children.Add(SubHeader("Background plate"));
        foreach (var pct in new[] { 0, 25, 55, 80 })
        {
            var p = pct;
            body.Children.Add(OptionRow($"Background {pct}%" + (pct == 55 ? " (default)" : ""), S.SubtitleBgPct == p, () =>
            {
                S.SubtitleBgPct = p;
                Save();
                Rebuild();
            }));
        }
        CardsHost.Children.Add(card);
    }

    private static string SubSizeLabel(SubSize s) => s switch
    {
        SubSize.Small => "Small (80%)",
        SubSize.Normal => "Normal (100%)",
        SubSize.Large => "Large (125%)",
        SubSize.Xl => "Extra large (150%)",
        _ => s.ToString(),
    };

    private static Color SubColorBrush(SubColor c) => c switch
    {
        SubColor.White => Color.FromRgb(0xFF, 0xFF, 0xFF),
        SubColor.Yellow => Color.FromRgb(0xFF, 0xE0, 0x62),
        SubColor.Cyan => Color.FromRgb(0x6F, 0xE9, 0xF5),
        SubColor.Silver => Color.FromRgb(0xC0, 0xC0, 0xCC),
        _ => Colors.White,
    };

    // ── Subtitle sync card (per provider ±60 s + fine buttons) ───────────────
    private void BuildSyncCard()
    {
        var card = Card("Subtitle sync");
        var body = CardBody(card);
        body.Children.Add(Description(
            "Each source's video copy is trimmed differently, so one subtitle file can run far ahead or behind " +
            "depending on the source. Drag the slider (±60 s) or use the fine buttons — the offset sticks per source. " +
            "(The fastest way: the Sync button while playing.)"));

        foreach (ProviderId p in Enum.GetValues<ProviderId>())
        {
            var provider = p;
            var delay = S.SubDelayByProvider.TryGetValue(provider.ToString(), out var d) ? d : 0;
            var valueText = new TextBlock
            {
                Text = FormatDelay(delay),
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Width = 72,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = delay != 0
                    ? new SolidColorBrush(Color.FromRgb(0x8A, 0xA3, 0xFF))
                    : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            };
            var header = new Grid { Margin = new Thickness(0, 10, 0, 2) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var nameText = new TextBlock
            {
                Text = provider.ToString(),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            };
            Grid.SetColumn(nameText, 0);
            Grid.SetColumn(valueText, 1);
            header.Children.Add(nameText);
            header.Children.Add(valueText);
            body.Children.Add(header);

            var slider = new Slider
            {
                Minimum = -60,
                Maximum = 60,
                Value = delay / 1000.0,
                Width = 520,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            var providerDelay = delay;
            slider.ValueChanged += (_, _) => valueText.Text = FormatDelay((int)(slider.Value * 1000));
            slider.MouseLeftButtonUp += (_, _) => Ui.Run(() =>
            {
                var ms = (int)Math.Round(slider.Value * 1000);
                ApplyDelay(provider, providerDelay, ms);
                providerDelay = ms;
            }, "sync slider commit");
            body.Children.Add(slider);

            var fineRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            foreach (var (label, ms) in new[]
                     { ("−5s", -5000), ("−1s", -1000), ("−0.1s", -100), ("0", 0), ("+0.1s", 100), ("+1s", 1000), ("+5s", 5000) })
            {
                var delta = ms;
                var b = new Button
                {
                    Content = label,
                    FontSize = 12,
                    MinWidth = 54,
                    Margin = new Thickness(0, 0, 6, 0),
                };
                b.Click += (_, _) => Ui.Run(() =>
                {
                    var current = S.SubDelayByProvider.TryGetValue(provider.ToString(), out var cur) ? cur : 0;
                    var target = delta == 0 ? 0 : current + delta;
                    ApplyDelay(provider, current, target);
                    slider.Value = Math.Clamp(target / 1000.0, -60, 60);
                }, "sync fine");
                fineRow.Children.Add(b);
            }
            body.Children.Add(fineRow);
        }
        body.Children.Add(Description("− = subtitles earlier · + = subtitles later · range ±60 s"));
        CardsHost.Children.Add(card);
    }

    private static void ApplyDelay(ProviderId provider, int oldMs, int newMs)
    {
        Ui.Run(() =>
        {
            try
            {
                var key = provider.ToString();
                if (newMs == 0) S.SubDelayByProvider.Remove(key);
                else S.SubDelayByProvider[key] = Math.Clamp(newMs, -60_000, 60_000);
                Save();

                // live-apply to an active player on the same provider
                var ctrl = PlayerView.Current?.Controller;
                if (ctrl is not null)
                {
                    var current = ctrl.CurrentProvider.ToString();
                    if (current == provider.ToString())
                    {
                        ctrl.NudgeSync(newMs - oldMs);
                    }
                }
            }
            catch (Exception ex) { AppLog.E("Settings", "apply delay failed", ex); }
        }, "apply delay");
    }

    private static string FormatDelay(int ms)
    {
        var s = ms / 1000.0;
        return (ms < 0 ? "" : "+") + s.ToString("0.0") + "s";
    }

    // ── Sources card (provider order up/down) ─────────────────────────────────
    private void BuildSourcesCard()
    {
        var card = Card("Sources");
        var body = CardBody(card);
        body.Children.Add(Description("When set to Auto, sources are tried in this order. Mapple needs a TMDB id (fetched automatically)."));
        var order = S.ProviderOrder.ToList();
        for (var i = 0; i < order.Count; i++)
        {
            var idx = i;
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = new TextBlock
            {
                Text = $"{i + 1}.  {order[i]}",
                FontSize = 13.5,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(name, 0);
            row.Children.Add(name);

            var up = new Button { Content = "▲", FontSize = 11, Width = 44, Height = 44, Margin = new Thickness(4, 0, 0, 0) };
            up.IsEnabled = i > 0;
            up.Click += (_, _) => Ui.Run(() => MoveProvider(idx, -1), "provider up");
            Grid.SetColumn(up, 1);
            row.Children.Add(up);

            var down = new Button { Content = "▼", FontSize = 11, Width = 44, Height = 44, Margin = new Thickness(4, 0, 0, 0) };
            down.IsEnabled = i < order.Count - 1;
            down.Click += (_, _) => Ui.Run(() => MoveProvider(idx, +1), "provider down");
            Grid.SetColumn(down, 2);
            row.Children.Add(down);
            body.Children.Add(row);
        }
        CardsHost.Children.Add(card);
    }

    private void MoveProvider(int idx, int dir)
    {
        try
        {
            var order = S.ProviderOrder;
            var target = idx + dir;
            if (target < 0 || target >= order.Count) return;
            (order[idx], order[target]) = (order[target], order[idx]);
            Save();
            Rebuild();
        }
        catch (Exception ex) { AppLog.E("Settings", "provider reorder failed", ex); }
    }

    // ── Storage card ──────────────────────────────────────────────────────────
    private TextBlock? _freedText;

    private void BuildStorageCard()
    {
        var card = Card("Storage");
        var body = CardBody(card);
        _storageUsedText = new TextBlock
        {
            Text = "Used: …",
            FontSize = 13.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE9, 0xEA, 0xF6)),
            Margin = new Thickness(0, 0, 0, 8),
        };
        body.Children.Add(_storageUsedText);

        _freedText = new TextBlock
        {
            Text = "",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5B, 0xD0, 0x8A)),
            Margin = new Thickness(0, 0, 0, 8),
            Opacity = 0,
        };

        var clearBtn = new GradientButton("Clear caches now")
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 170,
        };
        clearBtn.Click += (_, _) => Ui.Async(async () =>
        {
            var before = await Task.Run(MeasureCacheBytes).ConfigureAwait(true);
            AppLog.I("Settings", "manual cache wipe");
            await Task.Run(() => App.WipeCaches()).ConfigureAwait(true);
            await RefreshStorageUsed().ConfigureAwait(true);
            var after = await Task.Run(MeasureCacheBytes).ConfigureAwait(true);
            var freedMb = Math.Max(0, before - after) / (1024.0 * 1024.0);
            ShowFreed(freedMb);
        }, "clear caches");
        body.Children.Add(clearBtn);
        body.Children.Add(_freedText);

        body.Children.Add(MakeToggleRow("Auto-clean on exit (storage janitor)", S.AutoCleanOnExit, v =>
        {
            S.AutoCleanOnExit = v;
            Save();
        }));
        CardsHost.Children.Add(card);
    }

    /// <summary>"Freed X MB" confirmation (Android Settings parity).</summary>
    private void ShowFreed(double mb)
    {
        try
        {
            _freedText?.Dispatcher.Invoke(() =>
            {
                if (_freedText is null) return;
                _freedText.Text = mb >= 1
                    ? $"Freed {mb:0.0} MB"
                    : mb > 0 ? $"Freed {mb * 1024:0} KB" : "Nothing to clear";
                _freedText.BeginAnimation(System.Windows.UIElement.OpacityProperty,
                    new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(250)));
            });
        }
        catch { }
    }

    private static long MeasureCacheBytes()
    {
        try
        {
            if (!System.IO.Directory.Exists(App.CacheRoot)) return 0L;
            return System.IO.Directory.EnumerateFiles(App.CacheRoot, "*", System.IO.SearchOption.AllDirectories)
                .Sum(f => { try { return new System.IO.FileInfo(f).Length; } catch { return 0; } });
        }
        catch { return 0L; }
    }

    private async Task RefreshStorageUsed()
    {
        try
        {
            var bytes = await Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(App.CacheRoot)) return 0L;
                    return Directory.EnumerateFiles(App.CacheRoot, "*", SearchOption.AllDirectories)
                        .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0; } });
                }
                catch { return 0L; }
            }).ConfigureAwait(true);
            var mb = bytes / (1024.0 * 1024.0);
            _storageUsedText?.Dispatcher.Invoke(() => { if (_storageUsedText is not null) _storageUsedText.Text = $"Used: {mb:0.0} MB"; });
        }
        catch (Exception ex) { AppLog.W("Settings", "storage size failed: " + ex.Message); }
    }

    // ── Diagnostics card ──────────────────────────────────────────────────────
    private void BuildDiagnosticsCard()
    {
        var card = Card("Diagnostics");
        var body = CardBody(card);
        body.Children.Add(Description(
            "Titan resolves streams by running each site's player in a background WebView and capturing the " +
            "video manifest, then plays it in the native engine (mpv) with tuned 4K buffers and aspect control."));

        body.Children.Add(new TextBlock
        {
            Text = $"Log file: {AppLog.FilePath ?? AppLog.LogsDir + "\\titan.log"}",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var logRow = new StackPanel { Orientation = Orientation.Horizontal };
        var logsBtn = new Button { Content = "View logs", MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Left };
        logsBtn.Click += (_, _) => Ui.Run(() => Services.Navigation.Navigate(new LogsView(), null), "open logs");
        logRow.Children.Add(logsBtn);

        var folderBtn = new Button { Content = "Open logs folder", MinWidth = 150, Margin = new Thickness(10, 0, 0, 0) };
        folderBtn.Click += (_, _) => Ui.Run(() =>
        {
            try
            {
                AppLog.FlushNow();
                if (System.IO.Directory.Exists(AppLog.LogsDir))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{AppLog.LogsDir}\"",
                        UseShellExecute = true,
                    });
            }
            catch (Exception ex) { AppLog.W("Settings", "open logs folder: " + ex.Message); }
        }, "open logs folder");
        logRow.Children.Add(folderBtn);
        body.Children.Add(logRow);
        CardsHost.Children.Add(card);
    }

    // ── rebuild (re-renders cards after option changes; scroll position is
    // preserved — the old full reset jumped the view to the top) ──────────────
    private void Rebuild() => Ui.Run(() =>
    {
        var offset = MainScroll.VerticalOffset;
        CardsHost.Children.Clear();
        BuildAll();
        if (offset > 0)
        {
            MainScroll.UpdateLayout();
            MainScroll.ScrollToVerticalOffset(Math.Min(offset, Math.Max(0, MainScroll.ExtentHeight - MainScroll.ViewportHeight)));
        }
    }, "settings rebuild");

    // ── chrome ────────────────────────────────────────────────────────────────
    private void OnBackClick(object sender, RoutedEventArgs e) => Ui.Run(Services.Navigation.Back, "settings back");

    private void OnRootKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Services.Navigation.Back();
            e.Handled = true;
        }
    }
}
