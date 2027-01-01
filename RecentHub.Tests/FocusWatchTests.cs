using RecentHub.Services;
using Xunit;

namespace RecentHub.Tests;

public class FocusWatchTests
{
    private static readonly IntPtr Panel = new(1), Editor = new(2), Browser = new(3);

    private static FocusWatch Opened()
    {
        var watch = new FocusWatch();
        watch.Opened(1000);
        return watch;
    }

    [Fact]
    public void Stays_open_while_it_has_the_focus()
    {
        var watch = Opened();
        Assert.Equal(FocusAction.None, watch.Next(1050, Panel, ours: true, pressedOutside: false));
        // A press on our own taskbar button: Windows minimizes the active window itself.
        Assert.Equal(FocusAction.None, watch.Next(9000, Panel, ours: true, pressedOutside: true));
    }

    [Fact]
    public void Closes_when_the_focus_has_left_even_without_an_event()
    {
        var watch = Opened();
        watch.Next(1050, Panel, ours: true, pressedOutside: false);
        Assert.Equal(FocusAction.None, watch.Next(1100, IntPtr.Zero, ours: false, pressedOutside: false));
        Assert.Equal(FocusAction.Hide, watch.Next(1150, Editor, ours: false, pressedOutside: false));
    }

    [Fact]
    public void Asks_for_the_focus_right_after_opening()
    {
        Assert.Equal(FocusAction.TakeFocus, Opened().Next(1050, Editor, ours: false, pressedOutside: false));
    }

    [Fact]
    public void Without_focus_closes_on_a_click_outside()
    {
        Assert.Equal(FocusAction.Hide, Opened().Next(1050, Editor, ours: false, pressedOutside: true));

        var later = Opened();
        Assert.Equal(FocusAction.None, later.Next(2000, Editor, ours: false, pressedOutside: false));
        Assert.Equal(FocusAction.Hide, later.Next(5000, Editor, ours: false, pressedOutside: true));
    }

    [Fact]
    public void Without_focus_one_click_on_the_taskbar_button_closes_it()
    {
        var watch = Opened();
        watch.Next(2000, Editor, ours: false, pressedOutside: false);
        // The click was shorter than the check interval: the taskbar has already activated the panel.
        Assert.Equal(FocusAction.Hide, watch.Next(2050, Panel, ours: true, pressedOutside: true));
    }

    [Fact]
    public void Without_focus_closes_when_the_user_switches_windows()
    {
        var watch = Opened();
        Assert.Equal(FocusAction.None, watch.Next(2000, Editor, ours: false, pressedOutside: false));
        Assert.Equal(FocusAction.None, watch.Next(2050, Editor, ours: false, pressedOutside: false));
        Assert.Equal(FocusAction.Hide, watch.Next(2100, Browser, ours: false, pressedOutside: false));
    }

    [Fact]
    public void Each_opening_starts_afresh()
    {
        var watch = Opened();
        watch.Next(1050, Panel, ours: true, pressedOutside: false);
        watch.Opened(5000);
        Assert.Equal(FocusAction.TakeFocus, watch.Next(5050, Editor, ours: false, pressedOutside: false));
    }
}
