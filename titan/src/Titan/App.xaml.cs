using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Titan.Util;

namespace Titan;

/// <summary>
/// Titan application entry point. Merges Theme.xaml, creates MainWindow,
/// installs global exception handlers and runs the exit janitor
/// (cache wipe when AutoCleanOnExit, settings flush) — ported from
/// LoLTubeApp.kt / MainActivity.kt + StorageJanitor semantics.
///
/// v1.0.1: emits the OBS-style session header (context travels with every
/// attached log), recomputes the interface scale when the window moves
/// across monitors / DPI changes, and flushes the log file on exit + before
/// the fatal MessageBox.
/// </summary>
public partial class App : Application
{
    public static string StorageRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan");

    public static string CacheRoot { get; } = Path.Combine(StorageRoot, "cache");

    // v1.3.0: single instance — two Titan.exe processes would fight over the
    // same settings/progress/log files and muddy every post-mortem.
    private Mutex? _singleInstance;

    private void OnStartup(object? sender, StartupEventArgs e)
    {
        try
        {
            _singleInstance = new Mutex(true, @"Local\Titan.SingleInstance", out var newInstance);
            if (!newInstance)
            {
                AppLog.E("App", "second Titan instance blocked (another one is already running)");
                Shutdown(0);
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.W("App", "single-instance guard unavailable: " + ex.Message);
        }

        try
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            Directory.CreateDirectory(StorageRoot);
            Directory.CreateDirectory(CacheRoot);
            AppLog.I("App", "Titan starting (Titan v1.4.1 — mpv ≥0.38 loadfile IPC fix (index+options object) + physical-px video surface re-assert on maximize/fullscreen/DPI + StateChanged overlay re-sync + runtime hwdec verification (GPU-less 4K→1080p) + rebuffer valve with real reload + parallel-lane fetch (1 MB × 3) + cross-segment prefetch + warm-start ABR seed)");
        }
        catch (Exception ex)
        {
            AppLog.E("App", "startup init failed", ex);
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        try
        {
            // resolution/DPI-adaptive interface scale (recomputed on monitor move).
            // Subscribe BEFORE the first recompute so the initial Changed fires
            // ReapplyAll too (order-proof for any root registered early).
            UiScale.Changed += () => window.Dispatcher.InvokeAsync(UiScale.ReapplyAll);
            UiScale.Recompute(window);
            AppLog.SessionHeader();
        }
        catch (Exception ex)
        {
            AppLog.W("App", "ui scale init: " + ex.Message);
        }

        // v1.3.0: the hang watchdog — heartbeat on the Dispatcher, watcher on
        // its own thread. Detects a UI freeze, writes a FATAL log line, a
        // minidump of every thread, a FREEZE-REPORT.txt and (beyond 60 s)
        // self-terminates so the user is never stuck with a dead window.
        try { UiHangWatchdog.Install(); }
        catch (Exception ex) { AppLog.W("App", "hang watchdog install failed: " + ex.Message); }
    }

    private void OnExit(object? sender, ExitEventArgs e)
    {
        try
        {
            // Synchronous player teardown BEFORE anything else: App.Exit can fire
            // with the dispatcher winding down, and the async teardown path can
            // lose the race — which would orphan mpv.exe (playing audio) and
            // skip the final progress save. PlayerView.TeardownNow() is the
            // sync best-effort twin of its async teardown.
            Views.PlayerView.TeardownNow();

            // Never run the janitor while a player exists (contract: AV safety).
            if (Views.PlayerView.Current is null)
            {
                var settings = Titan.Data.SettingsStore.Current.S;
                if (settings.AutoCleanOnExit)
                {
                    AppLog.I("App", "exit janitor: wiping caches");
                    WipeCaches();
                }
                FlushSettings();
            }
            else
            {
                AppLog.W("App", "exit while player active — skipping janitor");
                FlushSettings();
            }
            AppLog.I("App", "Titan exit");
        }
        catch (Exception ex)
        {
            AppLog.E("App", "exit hooks failed", ex);
        }
        finally
        {
            AppLog.FlushNow(); // App.Exit fires for close AND logoff/shutdown
        }
    }

    /// <summary>Flushes the settings store. Uses SaveNow() when the data layer
    /// exposes it (contract lists a debounced Save(); some builds add an
    /// explicit flush) and falls back to Save().</summary>
    internal static void FlushSettings()
    {
        try
        {
            var store = Titan.Data.SettingsStore.Current;
            var flush = typeof(Titan.Data.SettingsStore).GetMethod("SaveNow", Type.EmptyTypes);
            if (flush is not null) flush.Invoke(store, null);
            else store.Save();
        }
        catch (Exception ex)
        {
            AppLog.E("App", "settings flush failed", ex);
        }
    }

    /// <summary>Deletes every cache subfolder under %LOCALAPPDATA%\Titan\cache
    /// (posters + media_cache + index files). StorageJanitor.sweepOnExit parity.</summary>
    internal static void WipeCaches()
    {
        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            foreach (var dir in Directory.GetDirectories(CacheRoot))
            {
                try { Directory.Delete(dir, true); } catch (Exception ex) { AppLog.W("App", "wipe dir failed: " + dir, ex); }
            }
            foreach (var file in Directory.GetFiles(CacheRoot))
            {
                try { File.Delete(file); } catch (Exception ex) { AppLog.W("App", "wipe file failed: " + file, ex); }
            }
            AppLog.I("App", "caches wiped");
        }
        catch (Exception ex)
        {
            AppLog.E("App", "cache wipe failed", ex);
        }
    }

    // ── global exception handlers (contract: log + MessageBox only for fatal) ──
    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.E("App", "unhandled UI exception", e.Exception);
        AppLog.FlushNow(); // v1.3.0 — persist immediately; a follow-up crash must not lose this
        // keep the app alive for recoverable UI faults — EXCEPT the HwndHost
        // build path: retrying BuildWindowCore forever is the v1.0.0 black-screen
        // storm, so the player surfaces its own failed-screen instead of letting
        // WPF loop. (Root cause fixed in MpvPanel v1.0.1 — this is the backstop.)
        e.Handled = true;
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.E("App", "unobserved task exception", e.Exception);
        e.SetObserved();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            var ex = e.ExceptionObject as Exception;
            AppLog.E("App", "fatal domain exception (terminating=" + e.IsTerminating + ")", ex);
            AppLog.FlushNow(); // the ONLY reliable moment to persist before a crash
            // mpv.exe is tied to our lifetime via the kill-on-close job object —
            // nothing to clean here.
            if (e.IsTerminating)
            {
                try
                {
                    MessageBox.Show(
                        "Titan hit a fatal error and must close.\n\n" + (ex?.Message ?? "unknown error") +
                        "\n\nFull details: " + Titan.Util.AppLog.FilePath +
                        " (Settings → Diagnostics → Open logs folder)",
                        "Titan", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch { /* message box itself failing — nothing left to do */ }
            }
        }
        catch { /* never throw out of the fatal handler */ }
    }
}
