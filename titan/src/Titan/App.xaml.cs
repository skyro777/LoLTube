using System.IO;
using System.Windows;
using System.Windows.Threading;
using Titan.Util;

namespace Titan;

/// <summary>
/// Titan application entry point. Merges Theme.xaml, creates MainWindow,
/// installs global exception handlers and runs the exit janitor
/// (cache wipe when AutoCleanOnExit, settings flush) — ported from
/// LoLTubeApp.kt / MainActivity.kt + StorageJanitor semantics.
/// </summary>
public partial class App : Application
{
    public static string StorageRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Titan");

    public static string CacheRoot { get; } = Path.Combine(StorageRoot, "cache");

    private void OnStartup(object? sender, StartupEventArgs e)
    {
        try
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            Directory.CreateDirectory(StorageRoot);
            Directory.CreateDirectory(CacheRoot);
            AppLog.I("App", "Titan starting (Titan v1.0.0)");
        }
        catch (Exception ex)
        {
            AppLog.E("App", "startup init failed", ex);
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private void OnExit(object? sender, ExitEventArgs e)
    {
        try
        {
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
        e.Handled = true; // keep the app alive for recoverable UI faults
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.E("App", "unobserved task exception", e.Exception);
        e.SetObserved();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        AppLog.E("App", "fatal domain exception (terminating=" + e.IsTerminating + ")", ex);
        if (e.IsTerminating)
        {
            try
            {
                MessageBox.Show(
                    "Titan hit a fatal error and must close.\n\n" + (ex?.Message ?? "unknown error") +
                    "\n\nDetails are in the in-app Logs screen.",
                    "Titan", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* message box itself failing — nothing left to do */ }
        }
    }
}
