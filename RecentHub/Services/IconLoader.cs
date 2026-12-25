using System.Collections.Concurrent;
using RecentHub.Models;

namespace RecentHub.Services;

/// <summary>
/// Extracts icons on a background thread. Shell extraction can take hundreds of milliseconds
/// (a sleeping hard drive, a cold icon cache), so the UI thread never waits for it.
/// </summary>
internal static class IconLoader
{
    private static readonly BlockingCollection<AppEntry> Queue = new();
    private static bool _started;

    /// <summary>Queues icons that were not requested yet, in the given order. UI thread only.</summary>
    public static void Request(IEnumerable<AppEntry> apps)
    {
        foreach (var app in apps)
        {
            if (app.IconRequested) continue;
            app.IconRequested = true;
            Queue.Add(app);
        }

        if (_started) return;
        _started = true;

        var thread = new Thread(Work) { IsBackground = true, Name = "RecentHub icons" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void Work()
    {
        foreach (var app in Queue.GetConsumingEnumerable())
        {
            try
            {
                // The image is frozen, and WPF marshals the property change to the UI thread.
                app.Icon = ShellIcon.Load(app.IconSource);
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
        }
    }
}
