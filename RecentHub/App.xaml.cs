using System.Threading;
using System.Windows;
using System.Windows.Threading;
using RecentHub.Services;

namespace RecentHub;

public partial class App : Application
{
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _window;
    private AppStore? _store;
    private ProcessWatcher? _watcher;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, @"Local\RecentHub.Single" + AppProfile.Suffix, out bool created);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\RecentHub.Show" + AppProfile.Suffix);

        if (!created)
        {
            // Already running: ask the first instance to show the flyout and pass on the right to take the focus.
            Native.AllowForegroundForAll();
            try { _showEvent.Set(); } catch { }
            base.OnStartup(e);
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) Log.Write(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Write(args.Exception);
            args.SetObserved();
        };

        Native.DisablePowerThrottling();

        var store = _store = AppStore.Load();

        try
        {
            if (!store.Data.FirstRunDone)
            {
                if (AppProfile.IsDefault) Autostart.Set(true);
                store.Data.FirstRunDone = true;
                store.Save();
            }
            else if (AppProfile.IsDefault && Autostart.IsEnabled())
            {
                // The exe may have been moved since the last run: keep the path current.
                Autostart.Set(true);
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }

        _window = new MainWindow(store);
        MainWindow = _window;
        _window.MarkReady();
        _window.SetScanning(true); // fills the lists, so the warm-up draws the real tiles
        _window.ShowWarmedUp(); // ends up as a taskbar button only, no popup
        _watcher = new ProcessWatcher(store);
        _watcher.Changed += RefreshUi;
        _watcher.Start();

        _ = RescanAsync();

        var listener = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    _showEvent.WaitOne();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_isExiting) _window?.ShowPopup();
                    }));
                }
                catch (Exception ex)
                {
                    Log.Write(ex);
                }
            }
        })
        { IsBackground = true, Name = "RecentHub show listener" };
        listener.Start();
    }

    /// <summary>Scans the Start menu and the launch history. Used at startup and by the menu command.</summary>
    public async Task RescanAsync()
    {
        if (_store == null || _watcher == null) return;
        _window?.SetScanning(true);
        try
        {
            await Catalog.RescanAsync(_store);
            await _watcher.ImportFullHistoryAsync();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        finally
        {
            _window?.SetScanning(false);
        }
    }

    private void RefreshUi()
    {
        if (!_isExiting) _window?.NotifyCatalogChanged();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _isExiting = true;
        _window?.AllowClose();
        _store?.Flush();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        _store?.Flush();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        _showEvent?.Dispose();
        base.OnExit(e);
    }
}
