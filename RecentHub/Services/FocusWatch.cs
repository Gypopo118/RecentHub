namespace RecentHub.Services;

internal enum FocusAction { None, TakeFocus, Hide }

/// <summary>
/// Decides when the open panel must close. Window.Deactivated alone is not enough: it comes only to a window
/// that had the focus, and WPF can keep IsActive = true while another program is already in front. Either way
/// the panel would stay on top forever, so the real foreground window is checked while the panel is open.
/// </summary>
internal sealed class FocusWatch
{
    /// <summary>How long after opening the panel keeps asking Windows for the focus.</summary>
    internal const long TakeFocusMs = 500;

    private long _openedMs;
    private bool _hadFocus;
    private IntPtr _other;

    public void Opened(long nowMs)
    {
        _openedMs = nowMs;
        _hadFocus = false;
        _other = IntPtr.Zero;
    }

    /// <param name="foreground">The foreground window, zero while Windows is switching.</param>
    /// <param name="ours">The foreground window belongs to this process.</param>
    /// <param name="pressedOutside">A mouse button was pressed outside our windows since the last check.</param>
    public FocusAction Next(long nowMs, IntPtr foreground, bool ours, bool pressedOutside)
    {
        // A click on our taskbar button gives a panel without focus the focus instead of closing it,
        // and a short click may be over before this check. The user meant to close the panel.
        if (pressedOutside && !_hadFocus) return FocusAction.Hide;

        if (ours)
        {
            _hadFocus = true;
            return FocusAction.None;
        }

        if (pressedOutside) return FocusAction.Hide;
        if (foreground == IntPtr.Zero) return FocusAction.None;
        if (_hadFocus) return FocusAction.Hide;
        if (nowMs - _openedMs < TakeFocusMs) return FocusAction.TakeFocus;

        // Windows refused the focus. Stay open until the user turns to another window.
        if (_other == IntPtr.Zero) _other = foreground;
        return foreground == _other ? FocusAction.None : FocusAction.Hide;
    }
}
