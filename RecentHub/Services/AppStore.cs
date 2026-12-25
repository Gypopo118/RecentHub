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
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    private readonly string? _filePath;
    private readonly object _writeLock = new();
    private string? _pendingJson;
    private Task _writer = Task.CompletedTask;

    /// <summary>Without a path the store lives in memory only.</summary>
    public AppStore(string? filePath = null) => _filePath = filePath;

    public State Data { get; private set; } = new();
    public List<AppEntry> Apps => Data.Apps;

    public static AppStore Load() => Load(Path.Combine(AppProfile.DataDir, "state.json"));

    public static AppStore Load(string filePath)
    {
        var store = new AppStore(filePath);
        try
        {
            if (!File.Exists(filePath)) return store;

            var json = File.ReadAllText(filePath);
            store.Data = JsonSerializer.Deserialize<State>(json, JsonOptions) ?? new State();
            store.Data.Apps ??= new List<AppEntry>();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
            try { File.Copy(filePath, filePath + ".broken", true); } catch { }
            store.Data = new State();
        }
        return store;
    }

    /// <summary>
    /// Takes a snapshot now and writes it in the background, so a slow disk never freezes the panel.
    /// Snapshots that pile up during a write collapse into the newest one.
    /// </summary>
    public void Save()
    {
        if (_filePath == null) return;

        try
        {
            var json = JsonSerializer.Serialize(Data, JsonOptions);
            lock (_writeLock)
            {
                bool writerActive = _pendingJson != null;
                _pendingJson = json;
                if (!writerActive) _writer = _writer.ContinueWith(_ => WritePending(), TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }

    /// <summary>Waits for the background write. Call before the process exits.</summary>
    public void Flush()
    {
        Task writer;
        lock (_writeLock) writer = _writer;
        try { writer.Wait(TimeSpan.FromSeconds(3)); } catch { }
    }

    private void WritePending()
    {
        string? json;
        lock (_writeLock)
        {
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json == null) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath!)!);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath!, true);
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
    }
}
