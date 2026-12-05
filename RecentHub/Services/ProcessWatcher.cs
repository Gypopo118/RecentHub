using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using RecentHub.Models;

namespace RecentHub.Services;

/// <summary>
/// Polls visible top-level windows and records their launch time. No admin rights needed.
/// Apps launched from any drive are auto-added if they are not in the catalog yet.
/// Store/UWP apps are identified by the AUMID of the window, not by ApplicationFrameHost.
/// </summary>
public sealed class ProcessWatcher
{
    private sealed record Hit(IntPtr Hwnd, string Exe, string? Aumid, string Title, DateTime StartUtc);

    private static readonly HashSet<string> IgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "SearchApp.exe", "TextInputHost.exe", "LockApp.exe",
        "WidgetService.exe", "Widgets.exe", "RuntimeBroker.exe", "backgroundTaskHost.exe",
        "explorer.exe", "dllhost.exe", "sihost.exe", "taskhostw.exe", "ctfmon.exe",
        "MicrosoftEdgeUpdate.exe", "GoogleUpdate.exe", "GoogleCrashHandler.exe",
        "GoogleCrashHandler64.exe", "msedgewebview2.exe"
    };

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

    private readonly AppStore _store;
    private readonly DispatcherTimer _timer;
    private readonly HashSet<IntPtr> _seenWindows = new();
    private readonly string _windowsDir;
    private readonly string _windowsAppsDir;
    private readonly string? _selfExe;
    private bool _busy;

    public ProcessWatcher(AppStore store)
    {
        _store = store;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await TickAsync();

        _windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        _windowsAppsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps")
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        _selfExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
    }

    public void Start()
    {
        _timer.Start();
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            foreach (var hwnd in _seenWindows.Where(h => !Native.IsWindow(h)).ToList())
                _seenWindows.Remove(hwnd);

            var known = new HashSet<IntPtr>(_seenWindows);
            var hits = await Task.Run(() => Scan(known));

            bool changed = false;
            foreach (var hit in hits)
            {
                _seenWindows.Add(hit.Hwnd);
                changed |= Apply(hit);
            }

            if (changed) _store.Save();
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

    private List<Hit> Scan(HashSet<IntPtr> known)
    {
        var hits = new List<Hit>();
        var frameStartByAumid = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);

        Native.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (known.Contains(hwnd)) return true;
                if (!Native.IsWindowVisible(hwnd)) return true;
                if (Native.IsCloaked(hwnd)) return true;
                if (Native.IsToolWindow(hwnd)) return true;
                if (Native.HasOwner(hwnd)) return true;
                if (Native.GetWindowTextLength(hwnd) == 0) return true;

                var title = Native.GetWindowTitle(hwnd).Trim();
                if (title.Length == 0) return true;
                if (JunkTitles.Any(t => title.Equals(t, StringComparison.OrdinalIgnoreCase))) return true;

                Native.GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId) return true;

                using var process = Process.GetProcessById((int)pid);
                var startUtc = process.StartTime.ToUniversalTime();
                var (exe, processAumid) = Native.QueryProcess((int)pid);
                if (string.IsNullOrEmpty(exe)) return true;
                if (string.Equals(exe, _selfExe, StringComparison.OrdinalIgnoreCase)) return true;

                var aumid = Native.GetWindowAumid(hwnd) ?? processAumid;

                // A UWP window belongs to ApplicationFrameHost, whose process started long ago.
                // The real app process has the same AUMID; use its start time for the recent list.
                if (aumid != null && IsFrameHost(exe))
                {
                    if (!frameStartByAumid.TryGetValue(aumid, out var realStart))
                    {
                        realStart = Native.FindLatestStartByAumid(aumid);
                        frameStartByAumid[aumid] = realStart;
                    }
                    if (realStart.HasValue) startUtc = realStart.Value;
                }

                hits.Add(new Hit(hwnd, exe, aumid, title, startUtc));
            }
            catch
            {
                // Window disappeared or is not accessible: ignore.
            }
            return true;
        }, IntPtr.Zero);

        return hits;
    }

    private bool Apply(Hit hit)
    {
        bool packaged = !string.IsNullOrEmpty(hit.Aumid) && hit.Aumid.Contains('!');

        AppEntry? entry = null;
        if (hit.Aumid != null)
        {
            entry = _store.Apps.FirstOrDefault(a =>
                a.Aumid != null && a.Aumid.Equals(hit.Aumid, StringComparison.OrdinalIgnoreCase));
        }
        entry ??= _store.Apps.FirstOrDefault(a =>
            a.TargetExe != null && a.TargetExe.Equals(hit.Exe, StringComparison.OrdinalIgnoreCase));

        if (entry == null)
        {
            if (packaged && !IsSystemAumid(hit.Aumid!))
            {
                var name = hit.Title;
                if (string.IsNullOrWhiteSpace(name)) name = PackageName(hit.Aumid!);
                entry = new AppEntry
                {
                    Id = "aumid:" + hit.Aumid!.ToLowerInvariant(),
                    Name = name,
                    Aumid = hit.Aumid,
                    TargetExe = IsFrameHost(hit.Exe) ? null : hit.Exe
                };
                _store.Apps.Add(entry);
                entry.LastLaunchUtc = hit.StartUtc;
                return true;
            }

            if (IsUnder(hit.Exe, _windowsDir) || IsUnder(hit.Exe, _windowsAppsDir)) return false;
            if (IgnoredExeNames.Contains(Path.GetFileName(hit.Exe))) return false;

            entry = Catalog.CreateFromExe(hit.Exe, null);
            _store.Apps.Add(entry);
            entry.LastLaunchUtc = hit.StartUtc;
            return true;
        }

        if (hit.StartUtc > entry.LastLaunchUtc)
        {
            entry.LastLaunchUtc = hit.StartUtc;
            return true;
        }
        return false;
    }

    private static bool IsFrameHost(string exe) =>
        Path.GetFileName(exe).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory, StringComparison.OrdinalIgnoreCase);

    private static bool IsSystemAumid(string aumid) =>
        SystemAumidFragments.Any(f => aumid.Contains(f, StringComparison.OrdinalIgnoreCase));

    private static string PackageName(string aumid)
    {
        var family = aumid.Split('!')[0];
        var cut = family.IndexOf('_');
        return cut > 0 ? family[..cut] : family;
    }
}
