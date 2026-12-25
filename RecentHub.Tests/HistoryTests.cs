using System.IO;
using System.Collections.ObjectModel;
using RecentHub.Models;
using RecentHub.Services;
using Xunit;

namespace RecentHub.Tests;

public class HistoryTests
{
    private static readonly DateTime Launched = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Known_folder_ids_are_expanded()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.Equal(programFiles + @"\Brave\brave.exe",
            HistoryImporter.ExpandKnownFolder(@"{6D809377-6AF0-444B-8957-A3773F02200E}\Brave\brave.exe"));
        Assert.Equal(@"F:\Apps\a.exe", HistoryImporter.ExpandKnownFolder(@"F:\Apps\a.exe"));
    }

    [Fact]
    public void Unknown_program_from_another_drive_is_added()
    {
        var store = new AppStore();
        Assert.True(HistoryImporter.Apply(store,
            [new HistoryImporter.Launch(Launched, null, null, @"F:\Games\game.exe", "Game")]));

        var app = Assert.Single(store.Apps);
        Assert.Equal("Game", app.Name);
        Assert.Equal(Launched, app.LastLaunchUtc);
    }

    [Fact]
    public void Desktop_shortcut_is_matched_by_its_target()
    {
        var store = new AppStore();
        store.Apps.Add(Catalog.CreateFromExe(@"C:\Brave\brave.exe", "Brave"));

        HistoryImporter.Apply(store,
            [new HistoryImporter.Launch(Launched, null, @"C:\Desktop\Brave.lnk", @"C:\Brave\brave.exe", "Brave Browser")]);

        Assert.Equal(Launched, Assert.Single(store.Apps).LastLaunchUtc);
    }

    [Fact]
    public void Sync_reorders_in_place()
    {
        var apps = Enumerable.Range(0, 5).Select(i => new AppEntry { Name = i.ToString() }).ToList();
        var current = new ObservableCollection<AppEntry>([apps[0], apps[1], apps[2], apps[3]]);

        MainWindow.Sync(current, [apps[3], apps[0], apps[4], apps[2]]);

        Assert.Equal(["3", "0", "4", "2"], current.Select(a => a.Name));
    }

    [Fact]
    public void Saved_state_is_read_back()
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "state.json");
        try
        {
            var store = new AppStore(path);
            store.Apps.Add(new AppEntry { Id = "exe:a", Name = "A" });
            store.Save();
            store.Apps[0].Remove(Launched);
            store.Save();
            store.Flush();

            Assert.Equal(Launched, Assert.Single(AppStore.Load(path).Apps).RemovedUtc);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }
}
