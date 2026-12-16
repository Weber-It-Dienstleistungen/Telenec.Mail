using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Telenec.Mail.App;

public partial class MainWindow
{
    private const uint PlacementMonitorDefaultToNearest = 2;
    private const uint PlacementNoZOrder = 0x0004;
    private const uint PlacementNoActivate = 0x0010;
    private const string PlacementNonFullscreenProperty = "NonRudeHWND";

    private HwndSource? _mainWindowPlacementSource;
    private IntPtr _mainWindowPlacementMonitor;
    private bool _mainWindowPlacementMoving;
    private bool _mainWindowPlacementUpdateQueued;
    private bool _mainWindowPlacementForceBounds;

    private void InitializeMainWindowPlacement()
    {
        // Establish useful normal/restore dimensions even before the HWND exists.
        // SystemParameters.WorkArea is the primary work area in WPF DIPs.
        // Once the HWND exists, use its actual monitor instead.
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && workArea.Height > 0)
        {
            Width = Math.Min(Width, Math.Max(1, Math.Floor(workArea.Width * 0.9)));
            Height = Math.Min(Height, Math.Max(1, Math.Floor(workArea.Height * 0.9)));
        }

        SourceInitialized += MainWindowPlacement_OnSourceInitialized;
        StateChanged += MainWindowPlacement_OnStateChanged;
        LocationChanged += MainWindowPlacement_OnLocationChanged;
        Closed += MainWindowPlacement_OnClosed;
    }

    private void MainWindowPlacement_OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;

        // Microsoft documents NonRudeHWND as the way to tell the shell
        // before showing a window that it must never be treated as fullscreen.
        // Our main window is a normal desktop window even when maximized.
        if (handle != IntPtr.Zero &&
            !PlacementSetProp(handle, PlacementNonFullscreenProperty, new IntPtr(1)))
        {
            System.Diagnostics.Trace.WriteLine(
                $"Telenec Mail: could not mark main window as non-fullscreen. Win32Error={Marshal.GetLastWin32Error()}");
        }

        _mainWindowPlacementSource = HwndSource.FromHwnd(handle);
        _mainWindowPlacementSource?.AddHook(MainWindowPlacement_WndProc);
        ScheduleMainWindowPlacementUpdate(forceBounds: true);
    }

    private void MainWindowPlacement_OnStateChanged(object? sender, EventArgs e)
    {
        // Windows handles maximize/minimize itself, including the taskbar.
        // Only repair the normal window bounds when it is restored.
        ScheduleMainWindowPlacementUpdate(forceBounds: true);
    }

    private void MainWindowPlacement_OnLocationChanged(object? sender, EventArgs e)
    {
        if (!_mainWindowPlacementMoving)
        {
            // Also covers monitor changes using the Windows keyboard shortcuts.
            ScheduleMainWindowPlacementUpdate(forceBounds: false);
        }
    }

    private IntPtr MainWindowPlacement_WndProc(
        IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0082: // WM_NCDESTROY
                _ = PlacementRemoveProp(hwnd, PlacementNonFullscreenProperty);
                break;
            case 0x0231: // WM_ENTERSIZEMOVE
                _mainWindowPlacementMoving = true;
                break;
            case 0x0232: // WM_EXITSIZEMOVE
                _mainWindowPlacementMoving = false;
                ScheduleMainWindowPlacementUpdate(forceBounds: false);
                break;
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x02E0: // WM_DPICHANGED
                ScheduleMainWindowPlacementUpdate(forceBounds: true);
                break;
            case 0x001A when wParam.ToInt64() == 0x002F: // SPI_SETWORKAREA
                ScheduleMainWindowPlacementUpdate(forceBounds: true);
                break;
        }

        // Do not consume messages: WPF/Windows retain their normal DPI and
        // window-management behavior.
        return IntPtr.Zero;
    }

    private void ScheduleMainWindowPlacementUpdate(bool forceBounds)
    {
        _mainWindowPlacementForceBounds |= forceBounds;
        if (_mainWindowPlacementSource is null ||
            _mainWindowPlacementUpdateQueued || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        _mainWindowPlacementUpdateQueued = true;
        _ = Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(UpdateMainWindowPlacement));
    }

    private void UpdateMainWindowPlacement()
    {
        _mainWindowPlacementUpdateQueued = false;

        // Never fight the user's mouse drag or try to position a minimized HWND.
        // The pending check is retried when the move or minimized state ends.
        if (_mainWindowPlacementMoving || WindowState == WindowState.Minimized ||
            _mainWindowPlacementSource?.CompositionTarget is not { } target)
        {
            return;
        }

        var hwnd = _mainWindowPlacementSource.Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var monitor = PlacementMonitorFromWindow(hwnd, PlacementMonitorDefaultToNearest);
        var info = new PlacementMonitorInfo
        {
            Size = Marshal.SizeOf<PlacementMonitorInfo>()
        };

        if (monitor == IntPtr.Zero || !PlacementGetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var work = info.WorkArea;
        var workWidth = work.Right - work.Left;
        var workHeight = work.Bottom - work.Top;
        if (workWidth <= 0 || workHeight <= 0)
        {
            return;
        }

        var forceBounds = _mainWindowPlacementForceBounds;
        _mainWindowPlacementForceBounds = false;
        var monitorChanged = monitor != _mainWindowPlacementMonitor;
        _mainWindowPlacementMonitor = monitor;

        // Keep the existing minimum on sufficiently large screens. On small
        // or high-DPI screens it must never exceed the available work area.
        var fromDevice = target.TransformFromDevice;
        MinWidth = Math.Min(1100, Math.Max(1, Math.Floor(workWidth * fromDevice.M11 * 0.9)));
        MinHeight = Math.Min(650, Math.Max(1, Math.Floor(workHeight * fromDevice.M22 * 0.9)));

        if (WindowState != WindowState.Normal || (!forceBounds && !monitorChanged) ||
            !PlacementGetWindowRect(hwnd, out var bounds))
        {
            return;
        }

        var currentWidth = bounds.Right - bounds.Left;
        var currentHeight = bounds.Bottom - bounds.Top;
        if (currentWidth <= 0 || currentHeight <= 0)
        {
            return;
        }

        // Keep coordinates in the same native screen coordinate space.
        // This also handles monitors to the left/above the primary monitor.
        var width = Math.Min(currentWidth, workWidth);
        var height = Math.Min(currentHeight, workHeight);
        var left = Math.Clamp(bounds.Left, work.Left, work.Right - width);
        var top = Math.Clamp(bounds.Top, work.Top, work.Bottom - height);

        if (width != currentWidth || height != currentHeight ||
            left != bounds.Left || top != bounds.Top)
        {
            _ = PlacementSetWindowPos(hwnd, IntPtr.Zero, left, top, width, height,
                PlacementNoZOrder | PlacementNoActivate);
        }
    }

    private void MainWindowPlacement_OnClosed(object? sender, EventArgs e)
    {
        // HwndSource owns the hook and is disposed with the window.
        _mainWindowPlacementSource = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlacementRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PlacementMonitorInfo
    {
        public int Size;
        public PlacementRect MonitorArea;
        public PlacementRect WorkArea;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlacementSetProp(IntPtr hwnd, string name, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "RemovePropW", CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern IntPtr PlacementRemoveProp(IntPtr hwnd, string name);

    [DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    private static extern IntPtr PlacementMonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlacementGetMonitorInfo(IntPtr monitor, ref PlacementMonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlacementGetWindowRect(IntPtr hwnd, out PlacementRect rect);

    [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlacementSetWindowPos(
        IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
