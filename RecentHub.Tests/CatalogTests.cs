using RecentHub.Models;
using RecentHub.Services;
using Xunit;

namespace RecentHub.Tests;

public class CatalogTests
{
    private static readonly DateTime Launched = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private static AppEntry Lnk(string name) => new()
    {
        Id = $@"lnk:c:\menu\{name}.lnk".ToLowerInvariant(),
        Name = name,
        LaunchPath = $@"C:\Menu\{name}.lnk",
        TargetExe = $@"F:\Apps\{name}.exe"
    };

    private static AppEntry Packaged(string name) => new()
    {
        Id = $"aumid:{name}!app".ToLowerInvariant(),
        Name = name,
        Aumid = $"{name}!App"
    };

    private static void Merge(AppStore store, AppEntry[] shortcuts, AppEntry[] packaged, params string[] missing) =>
        Catalog.Merge(store, [.. shortcuts], [.. packaged],
            new HashSet<string>(missing, StringComparer.OrdinalIgnoreCase));

    private static string[] Names(AppStore store) => [.. store.Apps.Select(a => a.Name).Order()];

    [Fact]
    public void Shortcuts_survive_a_scan_that_also_finds_packaged_apps()
    {
        var store = new AppStore();
        Merge(store, [Lnk("Telegram"), Lnk("Brave")], [Packaged("Paint")]);
        Merge(store, [Lnk("Telegram"), Lnk("Brave")], [Packaged("Paint")]);
        Assert.Equal(["Brave", "Paint", "Telegram"], Names(store));
    }

    [Fact]
    public void Failed_scan_drops_nothing()
    {
        var store = new AppStore();
        Merge(store, [Lnk("Telegram")], [Packaged("Paint")]);
        Merge(store, [], []);
        Assert.Equal(["Paint", "Telegram"], Names(store));
    }

    [Fact]
    public void Uninstalled_apps_are_dropped()
    {
        var store = new AppStore();
        Merge(store, [Lnk("Telegram"), Lnk("Old")], [Packaged("Paint"), Packaged("Gone")]);
        Merge(store, [Lnk("Telegram")], [Packaged("Paint")], @"F:\Apps\Old.exe");
        Assert.Equal(["Paint", "Telegram"], Names(store));
    }

    [Fact]
    public void Launched_app_outlives_its_shortcut()
    {
        var store = new AppStore();
        var app = Lnk("Telegram");
        app.LastLaunchUtc = Launched;
        store.Apps.Add(app);

        Merge(store, [Lnk("Other")], [], @"C:\Menu\Telegram.lnk");

        Assert.Contains(app, store.Apps);
        Assert.Equal(@"F:\Apps\Telegram.exe", app.LaunchPath);
    }

    [Fact]
    public void Removed_app_stays_removed_after_a_rescan_and_returns_on_launch()
    {
        var store = new AppStore();
        Merge(store, [Lnk("Telegram")], []);
        store.Apps[0].Remove(Launched);

        Merge(store, [Lnk("Telegram")], []);
        var app = Assert.Single(store.Apps);
        Assert.True(app.IsRemoved);

        Assert.False(app.RegisterLaunch(Launched.AddMinutes(-5))); // history from before the removal
        Assert.True(app.IsRemoved);

        Assert.True(app.RegisterLaunch(Launched.AddMinutes(5)));
        Assert.False(app.IsRemoved);
    }

    [Fact]
    public void Removal_carries_over_from_an_exe_to_its_shortcut()
    {
        var store = new AppStore();
        var exe = Catalog.CreateFromExe(@"F:\Apps\Telegram.exe", "Telegram Desktop");
        exe.Remove(Launched);
        store.Apps.Add(exe);

        Merge(store, [Lnk("Telegram")], []);

        Assert.True(Assert.Single(store.Apps).IsRemoved);
    }

    [Fact]
    public void Shortcut_and_exe_of_the_same_program_become_one_tile()
    {
        var store = new AppStore();
        store.Apps.Add(Lnk("Telegram"));
        var exe = Catalog.CreateFromExe(@"F:\Apps\Telegram.exe", "Telegram Desktop");
        exe.LastLaunchUtc = Launched;
        store.Apps.Add(exe);

        Merge(store, [Lnk("Telegram")], []);

        Assert.Equal(Launched, Assert.Single(store.Apps).LastLaunchUtc);
    }

    [Theory]
    [InlineData("VoiceInput.exe — ярлык", "VoiceInput")]
    [InlineData("Telegram", "Telegram")]
    public void Shortcut_names_are_cleaned(string name, string expected) =>
        Assert.Equal(expected, Catalog.CleanName(name));
}
