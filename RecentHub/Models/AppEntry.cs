using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;
using RecentHub.Services;

namespace RecentHub.Models;

public sealed class AppEntry
{
    // "lnk:<path>" | "aumid:<id>" | "exe:<path>" (lower-cased)
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? LaunchPath { get; set; }   // .lnk or .exe
    public string? TargetExe { get; set; }    // used to match running processes
    public string? Aumid { get; set; }        // packaged (Store/MSIX) apps
    public bool IsPinned { get; set; }
    public int PinOrder { get; set; }
    public DateTime LastLaunchUtc { get; set; }
    public bool Hidden { get; set; }

    [JsonIgnore]
    public string IconSource
    {
        get
        {
            if (Aumid != null) return @"shell:AppsFolder\" + Aumid;
            if (TargetExe != null && File.Exists(TargetExe)) return TargetExe;
            return LaunchPath ?? "";
        }
    }

    [JsonIgnore]
    public string Initial
    {
        get
        {
            foreach (char c in Name)
                if (!char.IsWhiteSpace(c)) return c.ToString().ToUpperInvariant();
            return "?";
        }
    }

    private readonly object _iconLock = new();
    private ImageSource? _icon;
    private bool _iconLoaded;

    [JsonIgnore]
    public ImageSource? Icon
    {
        get
        {
            if (_iconLoaded) return _icon;
            lock (_iconLock)
            {
                if (_iconLoaded) return _icon;
                _iconLoaded = true; // set first: Load must never call back into this getter
                _icon = ShellIcon.Load(IconSource);
                return _icon;
            }
        }
    }
}
