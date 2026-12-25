using System.ComponentModel;
using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace RecentHub.Models;

public sealed class AppEntry : INotifyPropertyChanged
{
    private string _name = "";
    private ImageSource? _icon;

    public event PropertyChangedEventHandler? PropertyChanged;

    // "lnk:<path>" | "aumid:<id>" | "exe:<path>" (lower-cased)
    public string Id { get; set; } = "";

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            Notify(nameof(Name));
            Notify(nameof(Initial));
        }
    }

    public string? LaunchPath { get; set; }   // .lnk or .exe
    public string? TargetExe { get; set; }    // used to match running processes
    public string? Aumid { get; set; }        // packaged (Store/MSIX) apps
    public bool IsPinned { get; set; }
    public int PinOrder { get; set; }
    public DateTime LastLaunchUtc { get; set; }
    public bool Hidden { get; set; }

    /// <summary>
    /// Set by "Удалить из списка". The entry stays in the store so that a rescan does not bring the tile
    /// back; only a launch made after this moment does.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? RemovedUtc { get; set; }

    [JsonIgnore]
    public bool IsRemoved => RemovedUtc != null;

    /// <summary>Records a launch. Returns true when the lists have to be redrawn.</summary>
    public bool RegisterLaunch(DateTime launchUtc)
    {
        if (RemovedUtc is { } removed)
        {
            if (launchUtc <= removed) return false;
            RemovedUtc = null;
            LastLaunchUtc = launchUtc;
            return true;
        }

        if (launchUtc <= LastLaunchUtc) return false;
        LastLaunchUtc = launchUtc;
        return true;
    }

    public void Remove(DateTime nowUtc)
    {
        RemovedUtc = nowUtc;
        IsPinned = false;
        PinOrder = 0;
        Hidden = false;
    }

    internal bool IconSourceDiffers(AppEntry other) =>
        !string.Equals(TargetExe ?? Aumid, other.TargetExe ?? other.Aumid, StringComparison.OrdinalIgnoreCase);

    /// <summary>Touches the disk: call from the icon loader thread only.</summary>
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

    /// <summary>Null until <see cref="Services.IconLoader"/> delivers it; the tile shows the initial meanwhile.</summary>
    [JsonIgnore]
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value)) return;
            _icon = value;
            Notify(nameof(Icon));
        }
    }

    [JsonIgnore]
    internal bool IconRequested { get; set; }

    private void Notify(string property) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
