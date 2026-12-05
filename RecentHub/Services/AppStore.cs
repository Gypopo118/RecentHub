using System.IO;
using System.Text.Json;
using RecentHub.Models;

namespace RecentHub.Services;

public sealed class State
{
    public bool FirstRunDone { get; set; }
    public List<AppEntry> Apps { get; set; } = new();
}

public sealed class AppStore
{
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RecentHub");

    private static readonly string FilePath = Path.Combine(Dir, "state.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public State Data { get; private set; } = new();
    public List<AppEntry> Apps => Data.Apps;

    public static AppStore Load()
    {
        var store = new AppStore();
        try
        {
            if (!File.Exists(FilePath)) return store;

            var json = File.ReadAllText(FilePath);
            store.Data = JsonSerializer.Deserialize<State>(json, JsonOptions) ?? new State();
            store.Data.Apps ??= new List<AppEntry>();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            try { File.Copy(FilePath, FilePath + ".broken", true); } catch { }
            store.Data = new State();
        }
        return store;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Data, JsonOptions));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }
}
