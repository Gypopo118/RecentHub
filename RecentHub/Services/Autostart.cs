using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace RecentHub.Services;

public static class Autostart
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "RecentHub";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            if (key == null) return;

            if (!enabled)
            {
                key.DeleteValue(ValueName, false);
                return;
            }

            var exe = GetLaunchExe();
            if (exe == null)
            {
                Log.Write("Autostart: not enabling, executable path is unavailable.");
                return;
            }
            key.SetValue(ValueName, $"\"{exe}\"");
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    private static string? GetLaunchExe()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            !Path.GetFileName(processPath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return processPath;

        // Debugging with "dotnet run": prefer the generated apphost next to the dll.
        try
        {
            var name = Assembly.GetEntryAssembly()?.GetName().Name;
            if (!string.IsNullOrEmpty(name))
            {
                var apphost = Path.Combine(AppContext.BaseDirectory, name + ".exe");
                if (File.Exists(apphost)) return apphost;
            }
        }
        catch
        {
            // Fall back to the .NET host path; autostart is best-effort.
        }

        return processPath;
    }
}
