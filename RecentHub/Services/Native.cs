using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RecentHub.Services;

internal static class Native
{
    public const uint MonitorDefaultToNearest = 2;
    public const int GwlStyle = -16;
    public const int GwlExStyle = -20;
    public const int WsMinimizeBox = 0x00020000;
    public const long WsExToolWindow = 0x00000080;
    public const long WsExAppWindow = 0x00040000;
    public const uint GwOwner = 4;
    public const int DwmwaTransitionsForceDisabled = 3;
    public const int DwmwaCloaked = 14;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    /// <summary>Lets the program that is about to start take the focus after our panel gives it up.</summary>
    public static void AllowForegroundForAll() => AllowSetForegroundWindow(-1);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    public static bool IsMouseButtonDown() =>
        ((GetAsyncKeyState(1 /* VK_LBUTTON */) | GetAsyncKeyState(2 /* VK_RBUTTON */)) & 0x8000) != 0;

    public const int WmInput = 0x00FF;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort UsagePage, Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr input, uint command, byte[] data, ref uint size, uint headerSize);

    private static readonly byte[] RawInputBuffer = new byte[128];

    /// <summary>
    /// Sends WM_INPUT to the window for every mouse event, also when another program has the focus. Unlike a
    /// mouse hook it cannot slow the mouse down, unlike polling it does not miss short clicks.
    /// </summary>
    public static void WatchMouse(IntPtr hWnd, bool on)
    {
        var device = new RAWINPUTDEVICE
        {
            UsagePage = 1, Usage = 2, // generic desktop, mouse
            Flags = on ? 0x100u /* RIDEV_INPUTSINK */ : 0x1u /* RIDEV_REMOVE */,
            Target = on ? hWnd : IntPtr.Zero
        };
        if (!RegisterRawInputDevices(new[] { device }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()) && on)
            Log.Write("RegisterRawInputDevices failed: " + Marshal.GetLastWin32Error());
    }

    /// <summary>True if this WM_INPUT reports that a mouse button went down. Call on the UI thread only.</summary>
    public static bool IsMousePress(IntPtr rawInput)
    {
        int headerSize = 8 + 2 * IntPtr.Size;
        uint size = (uint)RawInputBuffer.Length;
        uint read = GetRawInputData(rawInput, 0x10000003 /* RID_INPUT */, RawInputBuffer, ref size, (uint)headerSize);
        if (read == uint.MaxValue || read < headerSize + 8) return false;
        if (BitConverter.ToUInt32(RawInputBuffer, 0) != 0 /* RIM_TYPEMOUSE */) return false;

        const int anyButtonDown = 0x0001 | 0x0004 | 0x0010; // left, right, middle
        return (BitConverter.ToUInt16(RawInputBuffer, headerSize + 4) & anyButtonDown) != 0;
    }

    public static bool IsCursorOverOurWindow()
    {
        if (!GetCursorPos(out var point)) return false;
        GetWindowThreadProcessId(WindowFromPoint(point), out uint processId);
        return processId == (uint)Environment.ProcessId;
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    public static extern int SetWindowLong(IntPtr hWnd, int index, int newLong);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(
        IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(IntPtr hProcess, ref uint length, StringBuilder? appUserModelId);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public int pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pointer;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] uint GetCount();
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreForWindow(
        IntPtr hWnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pv);

    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid PkeyAppUserModelIdFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    public static (string? exe, string? aumid) QueryProcess(int processId)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, processId);
        if (h == IntPtr.Zero) return (null, null);
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            string? exe = QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;

            var sb2 = new StringBuilder(256);
            uint len = 256;
            string? aumid = GetApplicationUserModelId(h, ref len, sb2) == 0 ? sb2.ToString() : null;
            if (string.IsNullOrWhiteSpace(aumid)) aumid = null;
            return (exe, aumid);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static string? GetWindowAumid(IntPtr hWnd)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = IidPropertyStore;
            if (SHGetPropertyStoreForWindow(hWnd, ref iid, out store) != 0 || store == null)
                return null;

            var key = new PROPERTYKEY { fmtid = PkeyAppUserModelIdFormat, pid = 5 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try
            {
                const ushort vtLpwstr = 31;
                if (pv.vt == vtLpwstr && pv.pointer != IntPtr.Zero)
                {
                    var value = Marshal.PtrToStringUni(pv.pointer);
                    return string.IsNullOrWhiteSpace(value) ? null : value;
                }
                return null;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (store != null)
            {
                try { Marshal.ReleaseComObject(store); } catch { }
            }
        }
    }

    public static bool IsCloaked(IntPtr hWnd)
    {
        try
        {
            return DwmGetWindowAttribute(hWnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsToolWindow(IntPtr hWnd)
    {
        try { return (GetWindowLong(hWnd, GwlExStyle) & WsExToolWindow) != 0; }
        catch { return false; }
    }

    public static bool IsAppWindow(IntPtr hWnd)
    {
        try { return (GetWindowLong(hWnd, GwlExStyle) & WsExAppWindow) != 0; }
        catch { return false; }
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    /// <summary>Minimizes the window and leaves the focus where it is.</summary>
    public static void MinimizeWithoutActivation(IntPtr hWnd) => ShowWindow(hWnd, 7 /* SW_SHOWMINNOACTIVE */);

    /// <summary>Shows and hides the window at once instead of playing the minimize/restore animation.</summary>
    public static void DisableTransitions(IntPtr hWnd)
    {
        int on = 1;
        try { _ = DwmSetWindowAttribute(hWnd, DwmwaTransitionsForceDisabled, ref on, sizeof(int)); }
        catch { }
    }

    /// <summary>Windows 11 slows down processes whose windows are minimized; this one must wake up at once.</summary>
    public static void DisablePowerThrottling()
    {
        const int processPowerThrottling = 4;
        var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 1, StateMask = 0 };
        try { SetProcessInformation(GetCurrentProcess(), processPowerThrottling, ref state, Marshal.SizeOf(state)); }
        catch { }
    }

    public static bool HasOwner(IntPtr hWnd)
    {
        try { return GetWindow(hWnd, GwOwner) != IntPtr.Zero; }
        catch { return false; }
    }

    public static string GetWindowTitle(IntPtr hWnd)
    {
        int length = GetWindowTextLength(hWnd);
        if (length <= 0) return "";
        var sb = new StringBuilder(length + 1);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>
    /// For a window hosted by ApplicationFrameHost the frame process started with the first UWP app,
    /// not with the app itself. Find the real app process by its AUMID and take its start time.
    /// </summary>
    public static DateTime? FindLatestStartByAumid(string aumid)
    {
        DateTime? best = null;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == Environment.ProcessId) continue;
                var (_, candidate) = QueryProcess(p.Id);
                if (!string.Equals(candidate, aumid, StringComparison.OrdinalIgnoreCase)) continue;
                var started = p.StartTime.ToUniversalTime();
                if (best == null || started > best.Value) best = started;
            }
            catch { }
            finally { p.Dispose(); }
        }
        return best;
    }
}
