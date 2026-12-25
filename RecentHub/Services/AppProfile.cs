using System.IO;

namespace RecentHub.Services;

/// <summary>
/// Where this instance keeps its data. Setting RECENTHUB_PROFILE starts an isolated copy (own data,
/// own single-instance lock, no autostart changes) that can run next to the installed one.
/// </summary>
public static class AppProfile
{
    private static readonly string? Name = Sanitize(Environment.GetEnvironmentVariable("RECENTHUB_PROFILE"));

    public static bool IsDefault => Name == null;

    public static string Suffix => Name == null ? "" : "." + Name;

    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecentHub" + Suffix);

    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var clean = new string(value.Where(char.IsLetterOrDigit).ToArray());
        return clean.Length == 0 ? null : clean;
    }
}
