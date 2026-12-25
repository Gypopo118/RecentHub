using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using RecentHub.Models;

namespace RecentHub.Services;

public static class Catalog
{
    private static readonly string[] NoiseNameTokens =
    {
        "uninstall", "unins", "удалить", "удаление", "деинстал",
        "readme", "release notes", "what's new", "whats new"
    };

    // ---------- public ----------

    public static AppEntry CreateFromExe(string exe, string name) => new()
    {
        Id = "exe:" + exe.ToLowerInvariant(),
        Name = name,
        LaunchPath = exe,
        TargetExe = exe
    };

    public static async Task RescanAsync(AppStore store)
    {
        // Both scans run at once. An empty list means that the scan failed, see Merge.
        var shortcuts = Guard(Sta.Run("RecentHub shortcut scan", ScanShortcuts));
        var packaged = Guard(Task.Run(ScanPackaged));

        var foundShortcuts = await shortcuts;
        var foundPackaged = await packaged;

        // Checking files may wake up a sleeping drive, so it is done away from the UI thread.
        var paths = store.Apps.SelectMany(a => new[] { a.TargetExe, a.LaunchPath }).OfType<string>().ToList();
        var missing = await Task.Run(() => FindMissing(paths));

        Merge(store, foundShortcuts, foundPackaged, missing);
        store.Save();
    }

    private static async Task<List<AppEntry>> Guard(Task<List<AppEntry>> scan)
    {
        try
        {
            return await scan;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return new List<AppEntry>();
        }
    }

    /// <summary>Adds an .exe or .lnk chosen by the user. Returns the existing entry if it is already known.</summary>
    public static AppEntry? AddFromFile(AppStore store, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            string id;
            string name;
            string? launch;
            string? target;

            if (full.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                var resolved = ResolveShortcut(full);
                if (resolved == null) return null;
                target = resolved;
                if (target.Length == 0 || !File.Exists(target) ||
                    !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return null;
                id = "lnk:" + full.ToLowerInvariant();
                name = CleanName(Path.GetFileNameWithoutExtension(full));
                launch = full;
            }
            else if (full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(full)) return null;
                id = "exe:" + full.ToLowerInvariant();
                name = FriendlyName(full);
                launch = full;
                target = full;
            }
            else
            {
                return null;
            }

            var existing = store.Apps.FirstOrDefault(a =>
                a.Id.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                (target != null && a.TargetExe != null &&
                 a.TargetExe.Equals(target, StringComparison.OrdinalIgnoreCase)));
            if (existing != null)
            {
                existing.Hidden = false;
                existing.RemovedUtc = null;
                return existing;
            }

            var entry = new AppEntry
            {
                Id = id,
                Name = name,
                LaunchPath = launch,
                TargetExe = target
            };
            store.Apps.Add(entry);
            return entry;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return null;
        }
    }

    // ---------- scan ----------

    private static IEnumerable<string> EnumerateShortcuts(string root, EnumerationOptions options)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*.lnk", options)
                .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return Array.Empty<string>();
        }
    }

    private static List<AppEntry> ScanShortcuts()
    {
        var result = new List<AppEntry>();
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs)
        }
        .Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return result;

        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell == null) return result;

            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MaxRecursionDepth = 8
            };

            // Autostart shortcuts go last: they often carry worse names ("Telegram.exe — ярлык"),
            // and only the first shortcut to each program is kept.
            var startup = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                Environment.GetFolderPath(Environment.SpecialFolder.Startup)
            };
            var files = roots
                .SelectMany(root => EnumerateShortcuts(root, options))
                .OrderBy(f => startup.Any(s => s.Length > 0 && f.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var lnk in files)
            {
                try
                {
                    var name = Path.GetFileNameWithoutExtension(lnk).Trim();
                    if (name.Length == 0 || IsNoiseName(name)) continue;

                    var id = "lnk:" + lnk.ToLowerInvariant();
                    if (!seenIds.Add(id)) continue;

                    var target = ResolveShortcut(shell, lnk);
                    if (target == null || target.Length == 0) continue;
                    if (!target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!File.Exists(target)) continue;

                    var targetFile = Path.GetFileName(target);
                    if (targetFile.Contains("unins", StringComparison.OrdinalIgnoreCase) ||
                        targetFile.Equals("uninstall.exe", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!seenTargets.Add(target)) continue;

                    result.Add(new AppEntry
                    {
                        Id = id,
                        Name = CleanName(name),
                        LaunchPath = lnk,
                        TargetExe = target
                    });
                }
                catch (Exception ex)
                {
                    Log.Write(ex);
                }
            }
        }
        finally
        {
            if (shell != null)
            {
                try { Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }

        return result;
    }

    private static string? ResolveShortcut(object shell, string lnk)
    {
        object? shortcut = null;
        try
        {
            dynamic dynamicShell = shell;
            shortcut = dynamicShell.CreateShortcut(lnk);
            if (shortcut == null) return null;
            dynamic sc = shortcut;
            string target = ((string?)sc.TargetPath ?? "").Trim();
            return target;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shortcut != null)
            {
                try { Marshal.FinalReleaseComObject(shortcut); } catch { }
            }
        }
    }

    internal static string? ResolveShortcut(string lnk)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return null;
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            return shell == null ? null : ResolveShortcut(shell, lnk);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return null;
        }
        finally
        {
            if (shell != null)
            {
                try { Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }
    }

    // Packaged (Store/MSIX) apps: Get-StartApps returns "Name|AppID"; packaged ones have '!' in AppID.
    private static List<AppEntry> ScanPackaged()
    {
        var result = new List<AppEntry>();
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command " +
                            "\"[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; " +
                            "Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = Process.Start(psi);
            if (process == null) return result;

            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch { }
                Log.Write("Get-StartApps timed out.");
            }

            string text;
            try
            {
                text = output.Wait(3000) ? output.Result : "";
            }
            catch
            {
                text = "";
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r').Trim();
                if (line.Length == 0) continue;

                int separator = line.LastIndexOf('|');
                if (separator <= 0) continue;

                var name = line[..separator].Trim();
                var appId = line[(separator + 1)..].Trim();
                if (name.Length == 0 || appId.Length == 0) continue;
                if (!appId.Contains('!')) continue; // packaged only; desktop apps come from shortcuts
                if (IsNoiseName(name)) continue;
                if (!seen.Add(appId)) continue;

                result.Add(new AppEntry
                {
                    Id = "aumid:" + appId.ToLowerInvariant(),
                    Name = name,
                    Aumid = appId
                });
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        return result;
    }

    // ---------- merge ----------

    /// <summary>
    /// Brings the catalog in line with a complete scan. Both lists are needed at once: an entry is dropped
    /// for being absent from its own list, and an empty list (a failed scan) drops nothing.
    /// </summary>
    internal static void Merge(
        AppStore store, List<AppEntry> shortcuts, List<AppEntry> packaged, IReadOnlySet<string> missingFiles)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var incoming in shortcuts.Concat(packaged))
        {
            if (incoming.TargetExe != null && !targets.Add(incoming.TargetExe)) continue;
            keep.Add(incoming.Id);

            var existing = store.Apps.FirstOrDefault(a =>
                a.Id.Equals(incoming.Id, StringComparison.OrdinalIgnoreCase));

            // The same app may also be known under an old shortcut path or as an auto-added exe.
            var twin = incoming.TargetExe == null ? null : store.Apps.FirstOrDefault(a =>
                !ReferenceEquals(a, existing) && !a.Id.StartsWith("aumid:") &&
                incoming.TargetExe.Equals(a.TargetExe, StringComparison.OrdinalIgnoreCase));
            if (twin != null) store.Apps.Remove(twin);

            if (existing == null)
            {
                if (twin != null)
                {
                    incoming.IsPinned = twin.IsPinned;
                    incoming.PinOrder = twin.PinOrder;
                    incoming.LastLaunchUtc = twin.LastLaunchUtc;
                    incoming.Hidden = twin.Hidden;
                    incoming.RemovedUtc = twin.RemovedUtc;
                }
                store.Apps.Add(incoming);
                continue;
            }

            if (existing.IconSourceDiffers(incoming)) existing.IconRequested = false;
            existing.Name = incoming.Name;
            existing.LaunchPath = incoming.LaunchPath;
            existing.TargetExe = incoming.TargetExe;
            existing.Aumid = incoming.Aumid;
            if (twin is { IsRemoved: false })
            {
                existing.RegisterLaunch(twin.LastLaunchUtc);
                if (twin.IsPinned && !existing.IsPinned && !existing.IsRemoved)
                {
                    existing.IsPinned = true;
                    existing.PinOrder = twin.PinOrder;
                }
            }
        }

        bool Missing(string? path) => string.IsNullOrEmpty(path) || missingFiles.Contains(path);

        foreach (var app in store.Apps.ToList())
        {
            // The user's decisions (pinned, hidden, removed) outlive the shortcut.
            if (keep.Contains(app.Id) || app.IsPinned || app.Hidden || app.IsRemoved) continue;

            bool launched = app.LastLaunchUtc != default;
            bool gone;
            if (app.Id.StartsWith("lnk:"))
            {
                gone = shortcuts.Count > 0 && (!launched || Missing(app.TargetExe));
                // The shortcut was deleted, but the program was used and is still there.
                if (!gone && Missing(app.LaunchPath)) app.LaunchPath = app.TargetExe;
            }
            else if (app.Id.StartsWith("aumid:"))
            {
                gone = packaged.Count > 0 && !launched;
            }
            else
            {
                gone = Missing(app.TargetExe);
            }

            if (gone) store.Apps.Remove(app);
        }
    }

    /// <summary>Files that do not exist. A path on a disconnected drive does not count as missing.</summary>
    private static HashSet<string> FindMissing(IEnumerable<string> paths)
    {
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (File.Exists(path)) continue;
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root) && Directory.Exists(root)) missing.Add(path);
        }
        return missing;
    }

    // ---------- helpers ----------

    /// <summary>"Telegram.exe — ярлык" and "Telegram.exe - Shortcut" become "Telegram".</summary>
    internal static string CleanName(string name)
    {
        var clean = name;
        foreach (var suffix in new[] { " — ярлык", " - ярлык", " - Shortcut", ".exe" })
            if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) clean = clean[..^suffix.Length].Trim();
        return clean.Length == 0 ? name : clean;
    }

    private static bool IsNoiseName(string name)
    {
        foreach (var token in NoiseNameTokens)
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal static string FriendlyName(string exe)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            if (!string.IsNullOrWhiteSpace(info.FileDescription)) return info.FileDescription.Trim();
            if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName.Trim();
        }
        catch { }

        return Path.GetFileNameWithoutExtension(exe);
    }
}
