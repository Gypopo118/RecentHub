using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using RecentHub.Models;

namespace RecentHub.Services;

/// <summary>
/// Notices launches and reports them through <see cref="Changed"/>. No admin rights needed.
/// Two sources complement each other: visible top-level windows (every 2 seconds) and Explorer's launch
/// history (every 6 seconds), which also covers tray-only and very short-lived programs.
/// Apps launched from any drive are auto-added if they are not in the catalog yet.
/// Store/UWP apps are identified by the AUMID of the window, not by ApplicationFrameHost.
/// </summary>
public sealed class ProcessWatcher
{
    private sealed record Hit(string Exe, string? Aumid, string Title, DateTime LaunchUtc, string? NewAppName);

    private sealed record ScanResult(Dictionary<IntPtr, uint> Windows, List<Hit> Hits);

    private static readonly string[] JunkTitles =
    {
        "Program Manager", "Default IME", "MSCTFIME UI", "GDI+ Hook Window Class", "Windows Default IME"
    };

    private static readonly string[] SystemAumidFragments =
    {
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp",
        "TextInputHost", "LockApp", "ShellHost", "WidgetService", "Widgets",
        "ApplicationFrameHost", "Microsoft.Windows.Shell."
    };

    private const int HistoryEveryTicks = 3;

    private readonly AppStore _store;
    private readonly DispatcherTimer _timer;
    private readonly string? _selfExe;

    private Dictionary<IntPtr, uint>? _windows; // app windows on screen at the previous tick
    private DateTime _historySinceUtc = DateTime.MinValue;
    private int _tick;
    private bool _busy;

    public event Action? Changed;

    public ProcessWatcher(AppStore store)
    {
        _store = store;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await TickAsync();
        _selfExe = Environment.ProcessPath;
    }

    public void Start()
    {
        _timer.Start();
        _ = TickAsync();
    }

    /// <summary>Reads the whole launch history again, e.g. after a rescan has added new apps.</summary>
    public async Task ImportFullHistoryAsync()
    {
        _historySinceUtc = DateTime.MinValue;
        bool changed = await ImportHistoryAsync();
        if (_historySinceUtc == DateTime.MinValue) _historySinceUtc = DateTime.UtcNow;
        if (changed) OnChanged();
    }

    private async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var previous = _windows;
            var result = await Task.Run(() => Scan(previous));
            _windows = result.Windows;

            bool changed = false;
            foreach (var hit in result.Hits) changed |= Apply(hit);

            // The first import is made by the initial scan, once the catalog is complete.
            if (++_tick % HistoryEveryTicks == 0 && _historySinceUtc != DateTime.MinValue)
                changed |= await ImportHistoryAsync();

            if (changed) OnChanged();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<bool> ImportHistoryAsync()
    {
        var launches = await HistoryImporter.ReadAsync(_historySinceUtc);
        if (launches.Count == 0) return false;
        if (launches[^1].Utc > _historySinceUtc) _historySinceUtc = launches[^1].Utc;
        return HistoryImporter.Apply(_store, launches);
    }

    private void OnChanged()
    {
        _store.Save();
        Changed?.Invoke();
    }

    /// <summary>
    /// Finds app windows that were not there at the previous tick. A process that had no window and got one
    /// counts as launched now, even if it has been running for hours: this is how Telegram comes back from
    /// the tray. On the first tick there is nothing to compare with, so the process start time is used.
    /// </summary>
    private ScanResult Scan(Dictionary<IntPtr, uint>? previous)
    {
        var windows = new Dictionary<IntPtr, uint>();
        var hits = new List<Hit>();
        var previousPids = previous == null ? new HashSet<uint>() : new HashSet<uint>(previous.Values);
        var now = DateTime.UtcNow;

        Native.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!Native.IsWindowVisible(hwnd)) return true;

                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId) return true;

                // Known windows stay known while they are visible, also on another virtual desktop.
                if (previous != null && previous.TryGetValue(hwnd, out uint knownPid) && knownPid == pid)
                {
                    windows[hwnd] = pid;
                    return true;
                }

                if (!IsAppWindow(hwnd, out var title)) return true;

                bool cloaked = Native.IsCloaked(hwnd);
                if (cloaked && previous != null) return true;

                var (exe, processAumid) = Native.QueryProcess((int)pid);
                if (string.IsNullOrEmpty(exe)) return true;
                if (string.Equals(exe, _selfExe, StringComparison.OrdinalIgnoreCase)) return true;

                var aumid = Native.GetWindowAumid(hwnd) ?? processAumid;
                bool frameHost = IsFrameHost(exe);

                // At startup a cloaked desktop window is one that lives on another virtual desktop.
                // Cloaked Store windows are merely preloaded and do not count.
                if (cloaked && (!LaunchFilter.IsApp(exe) || aumid?.Contains('!') == true)) return true;

                windows[hwnd] = pid;

                // One more window of an app that is already on screen is not a launch. All UWP windows
                // share the frame host process, so this check does not apply to them.
                if (!frameHost && previousPids.Contains(pid)) return true;

                var launchUtc = previous != null ? now : StartTime((int)pid, frameHost ? aumid : null);
                var newName = LaunchFilter.IsApp(exe) ? Catalog.FriendlyName(exe) : null;
                hits.Add(new Hit(exe, aumid, title, launchUtc, newName));
            }
            catch
            {
                // Window disappeared or is not accessible: ignore.
            }
            return true;
        }, IntPtr.Zero);

        return new ScanResult(windows, hits);
    }

    private static bool IsAppWindow(IntPtr hwnd, out string title)
    {
        title = "";
        // WS_EX_APPWINDOW forces a taskbar button, so owned or untitled windows with it are apps too.
        bool forced = Native.IsAppWindow(hwnd);
        if (!forced && (Native.IsToolWindow(hwnd) || Native.HasOwner(hwnd))) return false;

        var text = Native.GetWindowTitle(hwnd).Trim();
        title = text;
        if (text.Length == 0) return forced;
        return !JunkTitles.Any(t => text.Equals(t, StringComparison.OrdinalIgnoreCase));
    }

    private static DateTime StartTime(int pid, string? frameAumid)
    {
        // A UWP window belongs to ApplicationFrameHost, whose process started long ago.
        // The real app process has the same AUMID; use its start time for the recent list.
        if (frameAumid != null && Native.FindLatestStartByAumid(frameAumid) is { } real) return real;

        using var process = Process.GetProcessById(pid);
        return process.StartTime.ToUniversalTime();
    }

    private bool Apply(Hit hit)
    {
        var entry = Find(hit);
        if (entry == null)
        {
            entry = Create(hit);
            if (entry == null) return false;
            _store.Apps.Add(entry);
        }
        return entry.RegisterLaunch(hit.LaunchUtc);
    }

    private AppEntry? Find(Hit hit)
    {
        AppEntry? entry = null;
        if (hit.Aumid != null)
        {
            entry = _store.Apps.FirstOrDefault(a =>
                a.Aumid != null && a.Aumid.Equals(hit.Aumid, StringComparison.OrdinalIgnoreCase));
        }
        return entry ?? _store.Apps.FirstOrDefault(a =>
            a.TargetExe != null && a.TargetExe.Equals(hit.Exe, StringComparison.OrdinalIgnoreCase));
    }

    private static AppEntry? Create(Hit hit)
    {
        if (hit.Aumid != null && hit.Aumid.Contains('!') && !IsSystemAumid(hit.Aumid))
        {
            return new AppEntry
            {
                Id = "aumid:" + hit.Aumid.ToLowerInvariant(),
                Name = hit.Title.Length > 0 ? hit.Title : PackageName(hit.Aumid),
                Aumid = hit.Aumid,
                TargetExe = IsFrameHost(hit.Exe) ? null : hit.Exe
            };
        }

        return hit.NewAppName == null ? null : Catalog.CreateFromExe(hit.Exe, hit.NewAppName);
    }

    private static bool IsFrameHost(string exe) =>
        Path.GetFileName(exe).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemAumid(string aumid) =>
        SystemAumidFragments.Any(f => aumid.Contains(f, StringComparison.OrdinalIgnoreCase));

    private static string PackageName(string aumid)
    {
        var family = aumid.Split('!')[0];
        var cut = family.IndexOf('_');
        return cut > 0 ? family[..cut] : family;
    }
}
