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
        "uninstall", "unins", "удал", "деинстал",
        "readme", "release notes", "what's new", "whats new"
    };

    // ---------- public ----------

    public static AppEntry CreateFromExe(string exe, string? aumid)
    {
        string name = FriendlyName(exe);

        return new AppEntry
        {
            Id = aumid != null ? "aumid:" + aumid.ToLowerInvariant() : "exe:" + exe.ToLowerInvariant(),
            Name = name,
            LaunchPath = aumid != null ? null : exe,
            TargetExe = exe,
            Aumid = aumid
        };
    }

    public static async Task RescanAsync(AppStore store, Action? onChanged = null)
    {
        List<AppEntry> shortcuts;
        try
        {
            shortcuts = await ScanShortcutsAsync();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            shortcuts = new List<AppEntry>();
        }
        Merge(store, shortcuts);
        store.Save();
        onChanged?.Invoke();

        List<AppEntry> packaged;
        try
        {
            packaged = await Task.Run(ScanPackaged);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            packaged = new List<AppEntry>();
        }
        Merge(store, packaged);
        store.Save();
        onChanged?.Invoke();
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
                name = Path.GetFileNameWithoutExtension(full);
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

    private static Task<List<AppEntry>> ScanShortcutsAsync()
    {
        // WScript.Shell is an apartment-threaded COM object; keep its scan on one STA thread.
        var tcs = new TaskCompletionSource<List<AppEntry>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(ScanShortcuts()); }
            catch (Exception ex) { tcs.SetException(ex); }
        })
        {
            IsBackground = true,
            Name = "RecentHub shortcut scan"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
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

            foreach (var root in roots)
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(root, "*.lnk", options)
                        .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                        .ToList();
                }
                catch (Exception ex)
                {
                    Log.Write(ex);
                    continue;
                }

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
                            Name = name,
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

    private static string? ResolveShortcut(string lnk)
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

    private static void Merge(AppStore store, List<AppEntry> scanned)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var incoming in scanned)
        {
            if (incoming.TargetExe != null && !targets.Add(incoming.TargetExe)) continue;

            var existing = store.Apps.FirstOrDefault(a =>
                a.Id.Equals(incoming.Id, StringComparison.OrdinalIgnoreCase));

            if (existing == null && incoming.TargetExe != null)
            {
                // The same app may be known under an old shortcut path or as an auto-added exe.
                var previous = store.Apps.FirstOrDefault(a =>
                    !a.Id.Equals(incoming.Id, StringComparison.OrdinalIgnoreCase) &&
                    a.TargetExe != null &&
                    a.TargetExe.Equals(incoming.TargetExe, StringComparison.OrdinalIgnoreCase));

                if (previous != null)
                {
                    incoming.IsPinned = previous.IsPinned;
                    incoming.PinOrder = previous.PinOrder;
                    incoming.LastLaunchUtc = previous.LastLaunchUtc;
                    incoming.Hidden = previous.Hidden;
                    store.Apps.Remove(previous);
                }
            }

            if (existing == null)
            {
                store.Apps.Add(incoming);
            }
            else
            {
                existing.Name = incoming.Name;
                existing.LaunchPath = incoming.LaunchPath;
                existing.TargetExe = incoming.TargetExe;
                existing.Aumid = incoming.Aumid;
            }

            keep.Add(incoming.Id);
        }

        // Drop unpinned shortcuts that no longer exist in the Start menu.
        // Hidden and pinned entries are kept, and packaged apps that were launched are kept.
        store.Apps.RemoveAll(a =>
            !a.IsPinned && !a.Hidden &&
            (a.Id.StartsWith("lnk:") || a.Id.StartsWith("aumid:")) &&
            !keep.Contains(a.Id) &&
            !(a.Id.StartsWith("aumid:") && a.LastLaunchUtc != default));

        // Auto-added exe entries whose file disappeared.
        store.Apps.RemoveAll(a =>
            a.Id.StartsWith("exe:") && !a.IsPinned && !a.Hidden &&
            a.TargetExe != null && !File.Exists(a.TargetExe));
    }

    // ---------- helpers ----------

    private static bool IsNoiseName(string name)
    {
        foreach (var token in NoiseNameTokens)
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static string FriendlyName(string exe)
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
