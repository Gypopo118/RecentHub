using System.IO;

namespace RecentHub.Services;

/// <summary>Decides which unknown executables may be added to the list automatically.</summary>
internal static class LaunchFilter
{
    private static readonly string WindowsDir = WithSlash(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows));

    private static readonly string WindowsAppsDir = WithSlash(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"));

    private static readonly HashSet<string> IgnoredExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "SearchApp.exe", "TextInputHost.exe", "LockApp.exe",
        "WidgetService.exe", "Widgets.exe", "RuntimeBroker.exe", "backgroundTaskHost.exe",
        "explorer.exe", "dllhost.exe", "sihost.exe", "taskhostw.exe", "ctfmon.exe",
        "MicrosoftEdgeUpdate.exe", "GoogleUpdate.exe", "GoogleCrashHandler.exe",
        "GoogleCrashHandler64.exe", "msedgewebview2.exe", "pwahelper.exe", "RecentHub.exe"
    };

    private static readonly string[] InstallerTokens = { "setup", "install", "unins" };

    /// <summary>System components and helpers never get a tile of their own.</summary>
    public static bool IsApp(string exe) =>
        !exe.StartsWith(WindowsDir, StringComparison.OrdinalIgnoreCase) &&
        !exe.StartsWith(WindowsAppsDir, StringComparison.OrdinalIgnoreCase) &&
        !IgnoredExeNames.Contains(Path.GetFileName(exe));

    public static bool IsInstaller(string exe)
    {
        var name = Path.GetFileName(exe);
        return InstallerTokens.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static string WithSlash(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
}
