using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RecentHub.Models;

namespace RecentHub.Services;

/// <summary>
/// Reads launches from Explorer's UserAssist history. This is read-only and needs no admin rights.
/// The values are ROT13-encoded; the last-run FILETIME is at offset 60 in the 72-byte structure (Windows 7+).
/// Unlike the window watcher it also sees tray-only programs and launches made while RecentHub was closed.
/// </summary>
public static class HistoryImporter
{
    /// <summary>One launch, with everything that needs the disk already resolved.</summary>
    public sealed record Launch(DateTime Utc, string? Aumid, string? Shortcut, string? Exe, string? NewAppName);

    private static readonly string[] Keys =
    {
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}\Count",
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}\Count"
    };

    // Older launches only date the apps that are already known; they do not add tiles.
    private static readonly TimeSpan AddWindow = TimeSpan.FromDays(30);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Launches made after <paramref name="sinceUtc"/>, oldest first. Runs in the background.</summary>
    public static Task<List<Launch>> ReadAsync(DateTime sinceUtc)
    {
        return Task.Run(async () =>
        {
            var raw = ReadRegistry(sinceUtc);
            if (raw.Count == 0) return new List<Launch>();
            return await Sta.Run("RecentHub history", () => raw.Select(r => Resolve(r.Name, r.Utc))
                                                              .OfType<Launch>()
                                                              .OrderBy(l => l.Utc)
                                                              .ToList());
        });
    }

    /// <summary>Applies launches to the catalog. Returns true when something changed. UI thread only.</summary>
    public static bool Apply(AppStore store, IEnumerable<Launch> launches)
    {
        bool changed = false;
        foreach (var launch in launches)
        {
            var entry = Find(store, launch);
            if (entry == null)
            {
                if (launch.Exe == null || launch.NewAppName == null) continue;
                entry = Catalog.CreateFromExe(launch.Exe, launch.NewAppName);
                store.Apps.Add(entry);
            }
            changed |= entry.RegisterLaunch(launch.Utc);
        }
        return changed;
    }

    private static AppEntry? Find(AppStore store, Launch launch)
    {
        if (launch.Aumid != null)
            return store.Apps.FirstOrDefault(a => Same(a.Aumid, launch.Aumid));

        AppEntry? entry = null;
        if (launch.Shortcut != null)
            entry = store.Apps.FirstOrDefault(a => Same(a.LaunchPath, launch.Shortcut));
        if (entry == null && launch.Exe != null)
            entry = store.Apps.FirstOrDefault(a => Same(a.TargetExe, launch.Exe));
        return entry;
    }

    private static bool Same(string? a, string? b) =>
        a != null && b != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private static List<(string Name, DateTime Utc)> ReadRegistry(DateTime sinceUtc)
    {
        var result = new List<(string, DateTime)>();
        foreach (var keyPath in Keys)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(keyPath);
                if (key == null) continue;

                foreach (var valueName in key.GetValueNames())
                {
                    if (key.GetValue(valueName) is not byte[] data) continue;
                    var lastRun = ReadLastRun(data);
                    if (lastRun == null || lastRun.Value <= sinceUtc) continue;
                    result.Add((Rot13(valueName).Trim(), lastRun.Value));
                }
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
        }
        return result;
    }

    private static Launch? Resolve(string name, DateTime utc)
    {
        try
        {
            if (name.Length == 0 || name.StartsWith("UEME_", StringComparison.OrdinalIgnoreCase)) return null;

            var path = ExpandKnownFolder(name);
            if (!Path.IsPathFullyQualified(path))
                return path.Contains('!') ? new Launch(utc, path, null, null, null) : null;

            string? shortcut = null;
            string? exe = path;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                shortcut = path;
                exe = File.Exists(path) ? Catalog.ResolveShortcut(path) : null;
            }

            if (string.IsNullOrEmpty(exe) || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                exe = null;
            if (exe == null && shortcut == null) return null;

            bool canAdd = exe != null &&
                          DateTime.UtcNow - utc < AddWindow &&
                          LaunchFilter.IsApp(exe) && !LaunchFilter.IsInstaller(exe) &&
                          File.Exists(exe);
            return new Launch(utc, null, shortcut, exe, canAdd ? Catalog.FriendlyName(exe!) : null);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            return null;
        }
    }

    /// <summary>Explorer writes "{known folder id}\app.exe" for Program Files, the Start menu and so on.</summary>
    internal static string ExpandKnownFolder(string name)
    {
        if (name.Length < 39 || name[0] != '{' || name[37] != '}' || name[38] != '\\') return name;
        if (!Guid.TryParse(name.AsSpan(0, 38), out var id)) return name;

        int hr = SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var pointer);
        try
        {
            var folder = hr == 0 ? Marshal.PtrToStringUni(pointer) : null;
            return string.IsNullOrEmpty(folder) ? name : Path.Combine(folder, name[39..]);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    private static DateTime? ReadLastRun(byte[] data)
    {
        if (data.Length < 68) return null;

        long fileTime = BitConverter.ToInt64(data, 60);
        if (fileTime <= 0) return null;

        try
        {
            var value = DateTime.FromFileTimeUtc(fileTime);
            if (value.Year < 2000 || value > DateTime.UtcNow.AddDays(1)) return null;
            return value;
        }
        catch
        {
            return null;
        }
    }

    private static string Rot13(string value)
    {
        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c >= 'a' && c <= 'z') chars[i] = (char)('a' + (c - 'a' + 13) % 26);
            else if (c >= 'A' && c <= 'Z') chars[i] = (char)('A' + (c - 'A' + 13) % 26);
        }
        return new string(chars);
    }
}
