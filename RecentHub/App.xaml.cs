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
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, @"Local\RecentHub.Single", out bool created);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\RecentHub.Show");

        if (!created)
        {
            // Already running: ask the first instance to show the flyout.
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

        var store = AppStore.Load();

        try
        {
            if (!store.Data.FirstRunDone)
            {
                Autostart.Set(true);
                store.Data.FirstRunDone = true;
                store.Save();
            }
            else if (Autostart.IsEnabled())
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
        _window.WindowState = WindowState.Minimized; // taskbar button only, no popup
        _window.Show();
        _window.MarkReady();

        _window.SetScanning(true);
        new ProcessWatcher(store).Start();

        _ = InitialLoadAsync(store);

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

    private async Task InitialLoadAsync(AppStore store)
    {
        try
        {
            await Catalog.RescanAsync(store, RefreshUi);
            HistoryImporter.Import(store);
            store.Save();
            RefreshUi();
            IconWarmer.WarmAsync(Dispatcher, store.Apps);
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
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _isExiting = true;
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        _showEvent?.Dispose();
        base.OnExit(e);
    }
}
