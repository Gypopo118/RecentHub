using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using RecentHub.Models;

namespace RecentHub.Services;

public static class Launcher
{
    private static readonly object PackageFolderLock = new();
    private static readonly Dictionary<string, string?> PackageFolders = new(StringComparer.OrdinalIgnoreCase);

    public static bool Launch(AppEntry entry)
    {
        try
        {
            if (!string.IsNullOrEmpty(entry.Aumid))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = @"shell:AppsFolder\" + entry.Aumid,
                    UseShellExecute = true
                });
                return true;
            }

            var path = entry.LaunchPath ?? entry.TargetExe;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

            var psi = new ProcessStartInfo(path) { UseShellExecute = true };
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                psi.WorkingDirectory = Path.GetDirectoryName(path) ?? "";
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return false;
        }
    }

    public static bool CanShowInFolder(AppEntry entry)
    {
        // No disk access here: this runs while the context menu opens, and the drive may be asleep.
        if (!string.IsNullOrEmpty(entry.TargetExe) || !string.IsNullOrEmpty(entry.LaunchPath)) return true;
        return ResolvePackageFolder(entry.Aumid) != null;
    }

    public static void ShowInFolder(AppEntry entry)
    {
        try
        {
            var path = entry.TargetExe;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) path = entry.LaunchPath;

            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            // Упакованные (MSIX/Store) приложения не хранят путь к exe в ярлыке,
            // поэтому открываем папку установки пакета.
            var folder = ResolvePackageFolder(entry.Aumid);
            if (folder == null) return;

            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    /// <summary>Install folder of a packaged app, resolved from the per-user package registry.</summary>
    public static string? ResolvePackageFolder(string? aumid)
    {
        if (string.IsNullOrEmpty(aumid)) return null;

        int bang = aumid.IndexOf('!');
        var family = bang > 0 ? aumid[..bang] : aumid;
        if (family.Length == 0) return null;

        lock (PackageFolderLock)
        {
            if (PackageFolders.TryGetValue(family, out var cached)) return cached;
        }

        string? found = null;
        try
        {
            using var packages = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (packages != null)
            {
                foreach (var name in packages.GetSubKeyNames())
                {
                    // PackageFullName = Name_Version_Architecture__PublisherId,
                    // PackageFamilyName = Name_PublisherId.
                    var parts = name.Split('_');
                    if (parts.Length < 5) continue;
                    if (!string.Equals(parts[0] + "_" + parts[^1], family, StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var key = packages.OpenSubKey(name);
                    if (key?.GetValue("PackageRootFolder") is not string root) continue;
                    if (!Directory.Exists(root)) continue;

                    found = root;
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }

        if (found != null)
        {
            lock (PackageFolderLock)
            {
                PackageFolders[family] = found;
            }
        }
        return found;
    }
}
