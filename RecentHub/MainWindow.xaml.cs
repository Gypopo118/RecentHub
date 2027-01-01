using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RecentHub.Models;
using RecentHub.Services;

namespace RecentHub;

public partial class MainWindow : Window
{
    private readonly AppStore _store;

    // The lists are updated in place, so tiles that did not change are never rebuilt.
    private readonly ObservableCollection<AppEntry> _pinned = new();
    private readonly ObservableCollection<AppEntry> _recent = new();
    private readonly ObservableCollection<AppEntry> _all = new();
    private readonly ObservableCollection<AppEntry> _hidden = new();
    private readonly ObservableCollection<AppEntry> _found = new();

    // Runs only while the panel is open, see FocusWatch.
    private readonly FocusWatch _focusWatch = new();
    private readonly DispatcherTimer _focusTimer = new(DispatcherPriority.Input)
    {
        Interval = TimeSpan.FromMilliseconds(50)
    };
    private IntPtr _handle;
    private bool _watchingMouse;

    private DateTime _hiddenUtc = DateTime.MinValue;
    private bool _ready;
    private bool _pendingShow;
    private bool _exiting;
    private bool _opening;
    private bool _warmingUp;
    private bool _scanning;
    private bool _searchOpen;
    private bool _dialogOpen;
    private bool _menuActionPending;
    private int _openMenus;
    private DateTime _lastMenuActionUtc = DateTime.MinValue;

    // Drag state.
    private Point _dragStart;
    private AppEntry? _pressed;
    private bool _dragged;
    private Border? _dropBorder;

    public MainWindow(AppStore store)
    {
        _store = store;
        InitializeComponent();

        PinnedList.ItemsSource = _pinned;
        RecentList.ItemsSource = _recent;
        AllList.ItemsSource = _all;
        HiddenList.ItemsSource = _hidden;
        SearchResultsList.ItemsSource = _found;

        Closing += Window_Closing;
        _focusTimer.Tick += FocusTimer_Tick;
        PinnedZone.DragLeave += Zone_DragLeave;
        RecentZone.DragLeave += Zone_DragLeave;
        AllZone.DragLeave += Zone_DragLeave;
        HiddenZone.DragLeave += Zone_DragLeave;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // WindowStyle=None clears WS_MINIMIZEBOX. The taskbar uses it to decide whether
        // clicking the button of the active window should minimize it.
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int style = Native.GetWindowLong(handle, Native.GwlStyle);
        Native.SetWindowLong(handle, Native.GwlStyle, style | Native.WsMinimizeBox);
        Native.DisableTransitions(handle);

        _handle = handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(WndProc);
    }

    // ---------- public API used by App ----------

    public void MarkReady()
    {
        _ready = true;
        if (_pendingShow)
        {
            _pendingShow = false;
            ShowPopup();
        }
    }

    /// <summary>
    /// First show after the start. A window that starts minimized is not drawn until the first click, which
    /// then waits for all tiles, fonts and the renderer. So draw it once beyond the screen edge, without
    /// taking the focus, and only then minimize it.
    /// </summary>
    public void ShowWarmedUp()
    {
        _warmingUp = true;
        Left = SystemParameters.VirtualScreenLeft - Width - 200;
        Top = SystemParameters.VirtualScreenTop;
        ShowActivated = false;
        ContentRendered += WarmUp_ContentRendered;
        Show();
    }

    private void WarmUp_ContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= WarmUp_ContentRendered;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (!_warmingUp || _exiting) return; // the user has already opened the panel

            Native.MinimizeWithoutActivation(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            _warmingUp = false;
            PositionAboveTaskbar(); // the next restore must not start beyond the screen edge
        }));
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);

        // A taskbar click during the warm-up activates the window instead of restoring it.
        if (_warmingUp) ShowPopup();
    }

    public void SetScanning(bool scanning)
    {
        _scanning = scanning;
        Refresh();
    }

    public void NotifyCatalogChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(NotifyCatalogChanged));
            return;
        }
        Refresh();
    }

    /// <summary>Opens the flyout above the taskbar. Called from the taskbar click or a second instance.</summary>
    public void ShowPopup()
    {
        if (!_ready)
        {
            _pendingShow = true;
            return;
        }
        if (_exiting) return;
        _warmingUp = false;

        if (WindowState == WindowState.Normal && IsVisible)
        {
            PositionAboveTaskbar();
            StartFocusWatch();
            if (!IsForegroundInOurProcess()) Activate();
            FocusSearchIfOpen();
            return;
        }

        _opening = true;
        try
        {
            if (!IsVisible) Show();
            PositionAboveTaskbar();
            WindowState = WindowState.Normal;
            PositionAboveTaskbar();
            Activate();
            FocusSearchIfOpen();
        }
        catch (Exception ex)
        {
            Log.Write(ex);
        }
        finally
        {
            _opening = false;
        }

    }

    public void AllowClose()
    {
        _exiting = true;
    }

    // ---------- window lifetime ----------

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            if (!_opening && !_warmingUp) _hiddenUtc = DateTime.UtcNow;
            ClearDropHighlight();
            ClearZoneHighlight();
            return;
        }

        if (WindowState != WindowState.Normal) return;

        // Clicking the taskbar button of the already-open flyout first deactivates it and then
        // restores it again. Swallow that restore so the click really toggles the flyout.
        if (!_opening && (DateTime.UtcNow - _hiddenUtc).TotalMilliseconds < 260)
        {
            _hiddenUtc = DateTime.UtcNow;
            WindowState = WindowState.Minimized;
            return;
        }

        PositionAboveTaskbar();
        StartFocusWatch();
        Activate();
        FocusSearchIfOpen();
    }

    private void StartFocusWatch()
    {
        _focusWatch.Opened(Environment.TickCount64);
        SetMouseWatch(true);
        _focusTimer.Start();
    }

    private void SetMouseWatch(bool on)
    {
        if (_watchingMouse == on) return;
        _watchingMouse = on;
        Native.WatchMouse(_handle, on);
    }

    private IntPtr WndProc(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == Native.WmInput && _watchingMouse && Native.IsMousePress(lParam) &&
            !Native.IsCursorOverOurWindow())
            CheckFocus(pressedOutside: true);
        return IntPtr.Zero;
    }

    private void FocusTimer_Tick(object? sender, EventArgs e)
    {
        if (_exiting || WindowState != WindowState.Normal)
        {
            SetMouseWatch(false);

            // The press that closed the panel may be on our taskbar button. Releasing it restores the
            // window, so the time in which that restore is ignored counts from the release.
            if (!_exiting && Native.IsMouseButtonDown()) _hiddenUtc = DateTime.UtcNow;
            else _focusTimer.Stop();
            return;
        }

        CheckFocus(pressedOutside: false);
    }

    private void CheckFocus(bool pressedOutside)
    {
        if (WindowState != WindowState.Normal || !CanCloseOnFocusLoss()) return;

        bool ours = IsForegroundInOurProcess();
        var action = _focusWatch.Next(Environment.TickCount64, Native.GetForegroundWindow(), ours, pressedOutside);

        // With the focus in place its loss is enough to go by.
        if (ours) SetMouseWatch(false);

        switch (action)
        {
            case FocusAction.TakeFocus:
                Activate();
                break;
            case FocusAction.Hide:
                HidePopup();
                break;
        }
    }

    /// <summary>False while a menu, its action or a dialog is being handled.</summary>
    private bool CanCloseOnFocusLoss() =>
        !_exiting && !_dialogOpen && !_menuActionPending && _openMenus == 0 &&
        (DateTime.UtcNow - _lastMenuActionUtc).TotalMilliseconds >= 400;

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (_exiting || _opening || !_ready) return;

        // A minimized window can lose the focus too. That is not a closing, so the next click must open it.
        if (WindowState != WindowState.Normal) return;

        _hiddenUtc = DateTime.UtcNow;

        // Let a menu click or a dialog settle before deciding that the flyout should close.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // IsActive is not checked: it can be stale. What is skipped here is caught by the focus watch.
            if (!CanCloseOnFocusLoss() || WindowState != WindowState.Normal) return;
            if (IsForegroundInOurProcess()) return;
            HidePopup();
        }));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_exiting) return;

        e.Cancel = true;
        HidePopup();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_searchOpen) CloseSearch();
            else HidePopup();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSearch("");
            e.Handled = true;
            return;
        }

        if (_searchOpen && e.Key == Key.Enter)
        {
            if (SearchResultsList.Items.Count > 0 &&
                SearchResultsList.Items[0] is AppEntry first)
            {
                LaunchEntry(first);
            }
            e.Handled = true;
        }
    }

    private void Window_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_searchOpen || string.IsNullOrEmpty(e.Text)) return;

        var modifiers = Keyboard.Modifiers;
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;

        char first = e.Text[0];
        if (char.IsControl(first)) return;

        OpenSearch(e.Text);
        e.Handled = true;
    }

    private void HidePopup()
    {
        _hiddenUtc = DateTime.UtcNow;
        ClearDropHighlight();
        ClearZoneHighlight();
        CloseSearch(clearText: true);
        MainScroll.ScrollToTop();
        if (WindowState != WindowState.Minimized) WindowState = WindowState.Minimized;
    }

    private static bool IsForegroundInOurProcess()
    {
        var foreground = Native.GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(foreground, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    private void PositionAboveTaskbar()
    {
        Native.GetCursorPos(out var point);
        var monitor = Native.MonitorFromPoint(point, Native.MonitorDefaultToNearest);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return;

        // GetMonitorInfo returns physical pixels for this per-monitor-v2 process.
        // GetDpiForMonitor can report the system DPI (96) depending on the calling thread's
        // context, so prefer GetDpiForWindow, which always reports the real window DPI.
        double scale = 0;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            uint windowDpi = Native.GetDpiForWindow(handle);
            if (windowDpi > 0) scale = windowDpi / 96.0;
        }

        if (scale <= 0 && Native.GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            scale = dpiX / 96.0;

        if (scale <= 0)
        {
            var source = PresentationSource.FromVisual(this);
            scale = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        }
        if (scale <= 0) scale = 1.0;

        double left = info.rcWork.Left / scale;
        double top = info.rcWork.Top / scale;
        double right = info.rcWork.Right / scale;
        double bottom = info.rcWork.Bottom / scale;

        Width = Math.Min(560, Math.Max(360, right - left - 16));
        Height = Math.Min(640, Math.Max(360, bottom - top - 16));

        double x = point.X / scale - Width / 2;
        double y = bottom - Height - 8;

        Left = Math.Clamp(x, left + 8, Math.Max(left + 8, right - Width - 8));
        Top = Math.Max(top + 8, y);
    }

    private void FocusSearchIfOpen()
    {
        if (!_searchOpen) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_searchOpen) SearchBox.Focus();
        }));
    }

    // ---------- lists ----------

    private void Refresh()
    {
        if (!_ready) return;

        var visible = _store.Apps.Where(a => !a.Hidden && !a.IsRemoved).ToList();

        var pinned = visible.Where(a => a.IsPinned)
                            .OrderBy(a => a.PinOrder)
                            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                            .ToList();

        var unpinned = visible.Where(a => !a.IsPinned).ToList();

        var recent = unpinned.Where(a => a.LastLaunchUtc != default)
                             .OrderByDescending(a => a.LastLaunchUtc)
                             .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                             .ToList();

        var all = unpinned.Where(a => a.LastLaunchUtc == default)
                          .OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                          .ToList();

        // "Скрытое" — приложения, которые пользователь убрал из автоматической выдачи.
        // Закреплённые сюда не попадают: закрепление всегда возвращает в основной список.
        var hidden = _store.Apps.Where(a => a.Hidden && !a.IsPinned && !a.IsRemoved)
                               .OrderByDescending(a => a.LastLaunchUtc)
                               .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                               .ToList();

        Sync(_pinned, pinned);
        Sync(_recent, recent);
        Sync(_all, all);
        Sync(_hidden, hidden);
        IconLoader.Request(pinned.Concat(recent).Concat(all).Concat(hidden));

        PinnedHintBox.Visibility = pinned.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentSection.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AllSection.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenSection.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        PinnedRecentDivider.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentAllDivider.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AllHiddenDivider.Visibility = hidden.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool anyApps = _store.Apps.Count > 0;
        ScanningText.Visibility = !anyApps && _scanning ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Visibility = !anyApps && !_scanning ? Visibility.Visible : Visibility.Collapsed;

        FooterHint.Text = "Ctrl+F — поиск · правый клик — меню";

        bool hasQuery = _searchOpen && SearchBox.Text.Trim().Length > 0;
        if (hasQuery) ApplySearch(visible);
        else
        {
            SearchResultsPanel.Visibility = Visibility.Collapsed;
            NormalContent.Visibility = Visibility.Visible;
        }

        if (_scanning) ScanningText.Visibility = anyApps ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Turns <paramref name="current"/> into <paramref name="target"/> with the fewest changes.</summary>
    internal static void Sync(ObservableCollection<AppEntry> current, List<AppEntry> target)
    {
        var wanted = new HashSet<AppEntry>(target);
        for (int i = current.Count - 1; i >= 0; i--)
            if (!wanted.Contains(current[i])) current.RemoveAt(i);

        for (int i = 0; i < target.Count; i++)
        {
            if (i < current.Count && ReferenceEquals(current[i], target[i])) continue;
            int from = current.IndexOf(target[i]);
            if (from >= 0) current.Move(from, i);
            else current.Insert(i, target[i]);
        }
    }

    private void ApplySearch(List<AppEntry> visible)
    {
        string query = SearchBox.Text.Trim();

        var matches = visible
            .Where(a => Matches(a, query))
            .OrderByDescending(a => a.IsPinned)
            .ThenByDescending(a => a.LastLaunchUtc)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        Sync(_found, matches);
        SearchResultsHeader.Text = matches.Count == 0
            ? "Результаты поиска"
            : $"Результаты поиска ({matches.Count})";
        NoResultsText.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        NormalContent.Visibility = Visibility.Collapsed;
        SearchResultsPanel.Visibility = Visibility.Visible;
    }

    private static bool Matches(AppEntry app, string query)
    {
        if (app.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return true;

        if (!string.IsNullOrEmpty(app.TargetExe))
        {
            var file = Path.GetFileNameWithoutExtension(app.TargetExe);
            if (file.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return true;
        }

        if (!string.IsNullOrEmpty(app.Aumid) &&
            app.Aumid.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    private void Commit()
    {
        NormalizePins();
        _store.Save();
        Refresh();
    }

    private void NormalizePins()
    {
        var pinned = _store.Apps.Where(a => a.IsPinned)
                                .OrderBy(a => a.PinOrder)
                                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                                .ToList();

        for (int i = 0; i < pinned.Count; i++) pinned[i].PinOrder = i;
        foreach (var app in _store.Apps)
            if (!app.IsPinned) app.PinOrder = 0;
    }

    private void PinAt(AppEntry dragged, AppEntry? before, bool after)
    {
        var order = _store.Apps
            .Where(a => a.IsPinned && !ReferenceEquals(a, dragged))
            .OrderBy(a => a.PinOrder)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        int index = before == null ? order.Count : order.IndexOf(before);
        if (index < 0) index = order.Count;
        else if (after) index++;

        order.Insert(Math.Clamp(index, 0, order.Count), dragged);
        dragged.IsPinned = true;
        dragged.Hidden = false;

        for (int i = 0; i < order.Count; i++) order[i].PinOrder = i;
    }

    // ---------- launch ----------

    private async void LaunchEntry(AppEntry entry)
    {
        // Starting a program can take seconds (antivirus check, a sleeping drive), so the panel closes at
        // once and the start runs in the background. The new window may still come to the front.
        Native.AllowForegroundForAll();
        var launch = Sta.Run("RecentHub launch", () => Launcher.Launch(entry));
        HidePopup();

        if (!await launch)
        {
            if (_exiting) return;
            ShowPopup();
            FooterHint.Text = "Не удалось запустить: " + entry.Name;
            return;
        }

        entry.LastLaunchUtc = DateTime.UtcNow;
        _store.Save();
        Refresh();
    }

    private void Item_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _dragStart = e.GetPosition(null);
        _pressed = (sender as FrameworkElement)?.DataContext as AppEntry;
        _dragged = false;
    }

    private void Item_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _pressed == null) return;

        var delta = e.GetPosition(null) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var entry = _pressed;
        _pressed = null;
        _dragged = true;

        try
        {
            var data = new DataObject(typeof(AppEntry), entry);
            DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
        }
        finally
        {
            _dragged = true;
            ClearDropHighlight();
            ClearZoneHighlight();
        }
    }

    private void Item_MouseUp(object sender, MouseButtonEventArgs e)
    {
        var pressed = _pressed;
        _pressed = null;

        if (e.ChangedButton != MouseButton.Left) return;
        if (pressed == null || _dragged) return;
        if ((sender as FrameworkElement)?.DataContext is not AppEntry entry) return;
        if (!ReferenceEquals(entry, pressed)) return;

        LaunchEntry(entry);
    }

    // ---------- drag and drop ----------

    private void Item_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(typeof(AppEntry)))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Move;
        if (sender is Border border) ShowDropTarget(border);
    }

    private void Item_DragLeave(object sender, DragEventArgs e)
    {
        if (ReferenceEquals(sender, _dropBorder)) ClearDropHighlight();
    }

    private void Item_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var border = sender as Border;
        bool after = border != null && e.GetPosition(border).X > border.ActualWidth / 2.0;
        ClearDropHighlight();
        ClearZoneHighlight();

        if (e.Data.GetData(typeof(AppEntry)) is not AppEntry dragged) return;
        if ((sender as FrameworkElement)?.DataContext is not AppEntry target) return;
        if (ReferenceEquals(target, dragged)) return;

        if (target.IsPinned) PinAt(dragged, target, after);
        else
        {
            dragged.IsPinned = false;
            dragged.Hidden = false;
        }

        Commit();
    }

    private void Zone_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(AppEntry)))
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        if (sender is Border zone)
        {
            ClearDropHighlight();
            ClearZoneHighlight();
            zone.Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
        }
    }

    private void Zone_DragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border zone) zone.Background = Brushes.Transparent;
    }

    private void PinnedZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearZoneHighlight();
        if (e.Data.GetData(typeof(AppEntry)) is not AppEntry dragged) return;

        PinAt(dragged, null, false);
        Commit();
    }

    private void UnpinZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearZoneHighlight();
        if (e.Data.GetData(typeof(AppEntry)) is not AppEntry dragged) return;

        dragged.IsPinned = false;
        dragged.Hidden = false;
        Commit();
    }

    private void HiddenZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearZoneHighlight();
        if (e.Data.GetData(typeof(AppEntry)) is not AppEntry dragged) return;

        dragged.IsPinned = false;
        dragged.Hidden = true;
        Commit();
    }

    private void ShowDropTarget(Border border)
    {
        if (ReferenceEquals(_dropBorder, border))
        {
            border.BorderBrush = (Brush)FindResource("AccentBrush");
            return;
        }

        ClearDropHighlight();
        _dropBorder = border;
        border.BorderBrush = (Brush)FindResource("AccentBrush");
        border.BorderThickness = new Thickness(1.5);
    }

    private void ClearDropHighlight()
    {
        if (_dropBorder == null) return;
        _dropBorder.BorderBrush = Brushes.Transparent;
        _dropBorder.BorderThickness = new Thickness(1.5);
        _dropBorder = null;
    }

    private void ClearZoneHighlight()
    {
        PinnedZone.Background = Brushes.Transparent;
        RecentZone.Background = Brushes.Transparent;
        AllZone.Background = Brushes.Transparent;
        HiddenZone.Background = Brushes.Transparent;
    }

    // ---------- search ----------

    private void SearchToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_searchOpen) CloseSearch();
        else OpenSearch("");
    }

    private void OpenSearch(string initialText)
    {
        _searchOpen = true;
        SearchPanel.Visibility = Visibility.Visible;
        SearchCloseButton.Visibility = Visibility.Visible;

        if (!string.IsNullOrEmpty(initialText))
        {
            SearchBox.Text = initialText;
            SearchBox.CaretIndex = SearchBox.Text.Length;
        }

        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        SearchBox.Focus();
        Refresh();
        MainScroll.ScrollToTop();
    }

    private void CloseSearch()
    {
        CloseSearch(clearText: true);
    }

    private void CloseSearch(bool clearText)
    {
        bool wasOpen = _searchOpen;
        _searchOpen = false;
        SearchPanel.Visibility = Visibility.Collapsed;
        SearchCloseButton.Visibility = Visibility.Collapsed;

        if (clearText && SearchBox.Text.Length > 0) SearchBox.Text = "";
        else SearchPlaceholder.Visibility = Visibility.Visible;

        SearchResultsPanel.Visibility = Visibility.Collapsed;
        NormalContent.Visibility = Visibility.Visible;

        if (wasOpen && !clearText && SearchBox.IsFocused) Focus();
    }

    private void SearchClose_Click(object sender, RoutedEventArgs e)
    {
        CloseSearch();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchBox.Text.Length == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        SearchCloseButton.Visibility = _searchOpen ? Visibility.Visible : Visibility.Collapsed;

        if (_searchOpen)
        {
            Refresh();
            MainScroll.ScrollToTop();
        }
    }

    // ---------- context menus ----------

    private static AppEntry? EntryFromMenu(object sender)
    {
        if (sender is not MenuItem item) return null;
        if (item.DataContext is AppEntry direct) return direct;

        if (item.Parent is ContextMenu menu &&
            menu.PlacementTarget is FrameworkElement target)
            return target.DataContext as AppEntry;

        return null;
    }

    private void ItemMenu_Opened(object sender, RoutedEventArgs e)
    {
        _openMenus++;
        if (sender is not ContextMenu menu) return;
        if (menu.PlacementTarget is not FrameworkElement target) return;
        if (target.DataContext is not AppEntry entry) return;

        // One menu serves all tiles, see TileMenu in the markup.
        menu.DataContext = entry;

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            switch (item.Tag as string)
            {
                case "Pin":
                    item.Header = entry.IsPinned ? "Открепить" : "Закрепить";
                    break;
                case "Folder":
                    item.IsEnabled = Launcher.CanShowInFolder(entry);
                    break;
                case "Hide":
                    item.Visibility = entry.Hidden ? Visibility.Collapsed : Visibility.Visible;
                    break;
                case "Restore":
                    item.Visibility = entry.Hidden ? Visibility.Visible : Visibility.Collapsed;
                    break;
            }
        }
    }

    private void Menu_Opened(object sender, RoutedEventArgs e)
    {
        _openMenus++;
        AutostartItem.IsChecked = Autostart.IsEnabled();
    }

    private void Menu_Closed(object sender, RoutedEventArgs e)
    {
        if (_openMenus > 0) _openMenus--;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!CanCloseOnFocusLoss() || WindowState != WindowState.Normal) return;
            if (!IsForegroundInOurProcess()) HidePopup();
        }));
    }

    private void DeferMenuAction(Action action)
    {
        DeferMenuAction(() =>
        {
            action();
            return Task.CompletedTask;
        });
    }

    private void DeferMenuAction(Func<Task> action)
    {
        _menuActionPending = true;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                Log.Write(ex);
            }
            finally
            {
                _menuActionPending = false;
                _lastMenuActionUtc = DateTime.UtcNow;
                if (!_exiting && WindowState == WindowState.Normal && !IsActive && IsForegroundInOurProcess())
                    Activate();
            }
        }));
    }

    private void Menu_Launch(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;
        DeferMenuAction(() => LaunchEntry(entry));
    }

    private void Menu_TogglePin(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;

        DeferMenuAction(() =>
        {
            if (entry.IsPinned) entry.IsPinned = false;
            else PinAt(entry, null, false);
            Commit();
        });
    }

    private void Menu_ShowInFolder(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;

        DeferMenuAction(() =>
        {
            Launcher.ShowInFolder(entry);
            HidePopup();
        });
    }

    private void Menu_Hide(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;

        DeferMenuAction(() =>
        {
            entry.Hidden = true;
            entry.IsPinned = false;
            Commit();
        });
    }

    private void Menu_Restore(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;

        DeferMenuAction(() =>
        {
            entry.Hidden = false;
            Commit();
        });
    }

    private void Menu_Remove(object sender, RoutedEventArgs e)
    {
        if (EntryFromMenu(sender) is not AppEntry entry) return;

        DeferMenuAction(() =>
        {
            entry.Remove(DateTime.UtcNow);
            Commit();
        });
    }

    // ---------- footer menu ----------

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        if (MenuButton.ContextMenu is not ContextMenu menu) return;
        menu.PlacementTarget = MenuButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.VerticalOffset = -2;
        menu.IsOpen = true;
    }

    private void Menu_Rescan(object sender, RoutedEventArgs e)
    {
        if (_scanning) return;
        DeferMenuAction(() => { _ = ((App)Application.Current).RescanAsync(); });
    }

    private void Menu_AddApp(object sender, RoutedEventArgs e)
    {
        DeferMenuAction(async () =>
        {
            var dialog = new OpenFileDialog
            {
                Title = "Добавить приложение",
                Filter = "Приложения (*.exe;*.lnk)|*.exe;*.lnk|Все файлы (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };

            bool oldTopmost = Topmost;
            _dialogOpen = true;
            Topmost = false;
            bool? result;
            try
            {
                result = dialog.ShowDialog(this);
            }
            finally
            {
                _dialogOpen = false;
                Topmost = oldTopmost;
                Activate();
            }

            if (result != true) return;

            var entry = Catalog.AddFromFile(_store, dialog.FileName);
            if (entry == null)
            {
                FooterHint.Text = "Не удалось добавить: " + Path.GetFileName(dialog.FileName);
                return;
            }

            entry.Hidden = false;
            _store.Save();
            Refresh();
            await Task.CompletedTask;
        });
    }

    private void Menu_Autostart(object sender, RoutedEventArgs e)
    {
        DeferMenuAction(() =>
        {
            Autostart.Set(AutostartItem.IsChecked);
            AutostartItem.IsChecked = Autostart.IsEnabled();
        });
    }

    private void Menu_UnhideAll(object sender, RoutedEventArgs e)
    {
        DeferMenuAction(() =>
        {
            foreach (var app in _store.Apps) app.Hidden = false;
            Commit();
        });
    }

    private void Menu_Exit(object sender, RoutedEventArgs e)
    {
        _exiting = true;
        _store.Save();
        Application.Current.Shutdown();
    }
}
