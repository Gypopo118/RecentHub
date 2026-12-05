using System.Diagnostics;
using System.Windows.Threading;
using RecentHub.Models;

namespace RecentHub.Services;

/// <summary>
/// Loads icons in small idle slices on the UI thread. Shell icon extraction is not free,
/// and a 150-app list should not block the first opening of the panel.
/// </summary>
public static class IconWarmer
{
    public static void WarmAsync(Dispatcher dispatcher, IEnumerable<AppEntry> apps)
    {
        var queue = new Queue<AppEntry>(apps.Where(a => !a.Hidden).ToList());
        if (queue.Count == 0) return;

        void Step()
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            var slice = Stopwatch.StartNew();
            while (queue.Count > 0 && slice.ElapsedMilliseconds < 12)
            {
                var app = queue.Dequeue();
                try { _ = app.Icon; } catch { }
            }

            if (queue.Count > 0)
            {
                try
                {
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Step));
                }
                catch
                {
                    // The app is closing.
                }
            }
        }

        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Step));
        }
        catch
        {
            // Dispatcher already gone.
        }
    }
}
