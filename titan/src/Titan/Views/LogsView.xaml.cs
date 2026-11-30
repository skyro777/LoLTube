using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Titan.UI;
using Titan.Util;

namespace Titan.Views;

/// <summary>
/// Logs screen (LogsScreen.kt port): monospace dark view of the 800-line
/// AppLog ring buffer, manual + bottom-anchored auto refresh (1 s), Copy
/// (full dump) and Clear.
/// </summary>
public partial class LogsView : UserControl
{
    private readonly DispatcherTimer _autoRefresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _lastLineCount = -1;

    public LogsView()
    {
        InitializeComponent();
        Refresh();
        _autoRefresh.Tick += (_, _) => Ui.Run(AutoRefreshTick, "logs auto refresh");
        _autoRefresh.Start();
        Unloaded += (_, _) => Ui.Run(_autoRefresh.Stop, "logs timer stop");
        Loaded += (_, _) => Ui.Run(() => Focus(), "logs focus");
    }

    private void AutoRefreshTick()
    {
        // only auto-refresh while pinned to the bottom
        var atBottom = LogScroll.VerticalOffset + LogScroll.ViewportHeight >= LogScroll.ExtentHeight - 8;
        if (atBottom) Refresh();
    }

    private void Refresh()
    {
        var lines = AppLog.Snapshot();
        if (lines.Count == _lastLineCount) { LogCountText.Text = $"{lines.Count} lines"; return; }
        _lastLineCount = lines.Count;

        LogList.Children.Clear();
        foreach (var line in lines)
        {
            Brush color = line.Contains(" [E/") ? new SolidColorBrush(Color.FromRgb(0xFF, 0x54, 0x49))
                : line.Contains(" [W/") ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB3, 0x00))
                : new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xB5));
            var tb = new TextBlock
            {
                Text = line,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FontSize = 11.5,
                Foreground = color,
                TextWrapping = TextWrapping.NoWrap,
                Margin = new Thickness(0, 0, 0, 0),
            };
            LogList.Children.Add(tb);
        }
        LogCountText.Text = $"{lines.Count} lines";
        // keep the newest lines visible on manual refresh
        LogScroll.ScrollToEnd();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Ui.Run(Refresh, "logs refresh");

    private void OnCopyClick(object sender, RoutedEventArgs e) => Ui.Run(() =>
    {
        try
        {
            Clipboard.SetText(AppLog.Dump());
            AppLog.I("UI", $"copied {AppLog.Snapshot().Count} log lines to clipboard");
        }
        catch (Exception ex) { AppLog.E("UI", "clipboard copy failed", ex); }
    }, "logs copy");

    private void OnClearClick(object sender, RoutedEventArgs e) => Ui.Run(() =>
    {
        AppLog.Clear();
        _lastLineCount = -1;
        Refresh();
    }, "logs clear");

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // no-op — auto refresh is driven by the timer
    }

    private void OnRootKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Services.Navigation.Back();
            e.Handled = true;
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => Ui.Run(Services.Navigation.Back, "logs back");
}
