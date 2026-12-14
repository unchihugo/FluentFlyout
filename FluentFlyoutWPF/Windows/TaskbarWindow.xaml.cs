// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Utils;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyout.Windows;

/// <summary>
/// Interaction logic for TaskbarWindow.xaml
/// </summary>
public partial class TaskbarWindow : Window
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const double SmallTaskbarDetectionThreshold = 40;

    private readonly DispatcherTimer _timer;
    private readonly int _nativeWidgetsPadding = 216;
    private readonly double _scale = 0.9;

    private IntPtr _trayHandle;
    private AutomationElement? _widgetElement;
    private AutomationElement? _trayElement;
    private AutomationElement? _taskbarFrameElement;
    // reference to main window for flyout functions
    private MainWindow? _mainWindow;
    private int _lastSelectedMonitor = -1;
    private IntPtr _lastTaskbarHandle;
    private bool _positionUpdateInProgress;
    private bool _isClosing;
    private static readonly TimeSpan NormalUpdateInterval = TimeSpan.FromMilliseconds(1500); // slow auto-update for display changes
    private static readonly TimeSpan RetryUpdateInterval = TimeSpan.FromMilliseconds(400);
    private readonly Dictionary<string, Task> _pendingAutomationTasks = [];

    private GlobalSystemMediaTransportControlsSessionPlaybackStatus? _lastPlaybackStatus;
    private DispatcherTimer? _autoHideTimer;

    // Floating mode: used when there is no visible Explorer taskbar to live in, for example
    // when a replacement shell (such as the rustyfiles Dock) runs instead of Explorer and the
    // only Shell_TrayWnd left is a hidden placeholder. The widget is then a top-level,
    // topmost window laid over the replacement bar, in the free space between its islands.
    private bool _floating;
    private const int FloatingIslandGap = 12;
    private const string RustyfilesDockBackdropClass = "rustyfiles.DockBackdropLayered";
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowShown(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint GetWindowProcessId(IntPtr hWnd, out uint processId);

    public TaskbarWindow()
    {
        // Initialize WPF text services before the widget is parented to Explorer's taskbar.
        // Otherwise opening its first context menu can enter TSF while the taskbar is handling input.
        try
        {
            _ = InputMethod.Current.HandwritingState;
        }
        catch (COMException ex)
        {
            Logger.Warn(ex, "Failed to initialize text services before creating the taskbar widget");
        }

        WindowHelper.SetNoActivate(this);
        InitializeComponent();
        WindowHelper.SetTopmost(this);

        // Set DataContext for bindings
        DataContext = SettingsManager.Current;

        _timer = new DispatcherTimer();
        _timer.Interval = NormalUpdateInterval;
        _timer.Tick += (s, e) => UpdatePosition();
        _timer.Start();

        Show();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        HwndSource source = (HwndSource)PresentationSource.FromDependencyObject(this);
        source.AddHook(WindowProc);

        // Don't wait for Loaded (it may be delayed after display changes): parent the widget to the taskbar right away.
        EnsureTaskbarChildStyle(source.Handle);
    }

    private static bool ParentToTaskbar(IntPtr windowHandle, IntPtr taskbarHandle)
    {
        IntPtr previous = SetParent(windowHandle, taskbarHandle);
        return previous != IntPtr.Zero || GetParent(windowHandle) == taskbarHandle;
    }

    private static void EnsureTaskbarChildStyle(IntPtr handle)
    {
        int style = GetWindowLong(handle, GWL_STYLE);
        if ((style & WS_CHILD) == 0)
            SetWindowLong(handle, GWL_STYLE, (style & ~WS_POPUP) | WS_CHILD);
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg is WM_DPICHANGED or WM_DPICHANGED_AFTERPARENT)
        {
            // WPF processes WM_DPICHANGED itself. Refresh placement after that layout
            // pass; PMv2 child windows receive the AFTERPARENT variant instead.
            Dispatcher.BeginInvoke(() =>
            {
                InvalidateMeasure();
                InvalidateArrange();
                InvalidateVisual();
                UpdateLayout();
                UpdatePosition();
            }, DispatcherPriority.Loaded);
        }

        // Some interface mods may collect information from all windows associated with the taskbar,
        // causing the widget and the entire taskbar to freeze.
        // For example, Nilesoft Shell and "Click on empty taskbar space" from Windhawk.
        // Therefore, we are preventing the propagation of this message.
        // Also prevents the widget from blocking taskbar's message processing, which is another source of freezes.
        switch (msg)
        {
            case 0x003D: // WM_GETOBJECT (Sent by Microsoft UI Automation to obtain information about an accessible object contained in a server application)
            case 0x0018: // WM_SHOWWINDOW
            case 0x0046: // WM_WINDOWPOSCHANGING - Triggers during alt-tabs, window changes
            case 0x0083: // WM_NCCALCSIZE - Can trigger layout storms
            case 0x0281: // WM_IME_SETCONTEXT - IME conflicts
            case 0x0282: // WM_IME_NOTIFY
                handled = true;
                return IntPtr.Zero;

                // Handle other known harmless messages that are sent when FluentFlyout starts, Windows locks, etc.
                // Needs testing
                //case 0x0047:
                //case 0x02B1:
                //case 0x001E:
                //case 0x0164:
                //case 0xC25F:
                //    handled = true;
                //    return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SetupWindow();
        _mainWindow = (MainWindow)Application.Current.MainWindow;
        Widget.SetMainWindow(_mainWindow);
    }

    private IntPtr GetSelectedTaskbarHandle(out bool isMainTaskbarSelected)
    {
        var monitors = MonitorUtil.GetMonitors();
        var selectedMonitor = monitors[Math.Clamp(SettingsManager.Current.TaskbarWidgetSelectedMonitor, 0, monitors.Count - 1)];
        isMainTaskbarSelected = true;

        // Get the main taskbar and check if it is on the selected monitor.
        var mainHwnd = FindWindow("Shell_TrayWnd", null);
        if (MonitorUtil.GetMonitor(mainHwnd).deviceId == selectedMonitor.deviceId)
            return mainHwnd;

        if (monitors.Count == 1)
            return mainHwnd;

        isMainTaskbarSelected = false;
        if (monitors.Count == 2)
        {
            var hwnd = FindWindow("Shell_SecondaryTrayWnd", null);
            if (MonitorUtil.GetMonitor(hwnd).deviceId == selectedMonitor.deviceId)
            {
                return hwnd;
            }
            else
            {
                isMainTaskbarSelected = true;
                return mainHwnd;
            }
        }

        // If there are more than two monitors, we will need to enumerate all existing windows
        // to find all Shell_SecondaryTrayWnd among them.

        IntPtr secondHwnd = IntPtr.Zero;
        StringBuilder className = new(256); // 256 is the maximum class name length
        IntPtr checkWindowClass(IntPtr wnd)
        {
            var len = GetClassName(wnd, className, className.Capacity);
            if (className.Equals("Shell_SecondaryTrayWnd"))
            {
                if (MonitorUtil.GetMonitor(wnd).deviceId == selectedMonitor.deviceId)
                {
                    return wnd;
                }
            }
            return IntPtr.Zero;
        }

        // Get the threadId of the main taskbar and check all windows created in the same thread.
        // This is very fast, but in some cases Shell_TrayWnd and other Shell_SecondaryTrayWnd's may be created in different threads.
        // Actually, I couldn't achieve that kind of behavior.
        if (mainHwnd != IntPtr.Zero)
        {
            uint threadId = GetWindowThreadProcessId(mainHwnd, IntPtr.Zero);
            EnumThreadWindows(threadId, (wnd, param) =>
            {
                secondHwnd = checkWindowClass(wnd);
                if (secondHwnd != IntPtr.Zero)
                    return false; // stop

                return true;
            }, IntPtr.Zero);

            if (secondHwnd != IntPtr.Zero)
                return secondHwnd;
        }

        // If for some reason the taskbars were created in different threads or simply could not be found,
        // we try to find them among all existing windows.
        EnumWindows((wnd, param) =>
        {
            secondHwnd = checkWindowClass(wnd);
            if (secondHwnd != IntPtr.Zero)
                return false; // stop

            return true;
        }, IntPtr.Zero);

        if (secondHwnd != IntPtr.Zero)
            return secondHwnd;

        // Logger.Debug($"No taskbar found on the selected monitor. Using the main taskbar.");
        isMainTaskbarSelected = true;
        return mainHwnd;
    }

    private void SetupWindow()
    {
        try
        {
            var interop = new WindowInteropHelper(this);
            IntPtr taskbarWindowHandle = interop.Handle;

            //Background = _hitTestTransparent; // ensures that non-content areas also trigger MouseEnter event

            IntPtr taskbarHandle = GetSelectedTaskbarHandle(out bool isMainTaskbarSelected);
            ResetTaskbarCachesIfHandleChanged(taskbarHandle);

            if (IsReplacedTaskbar(taskbarHandle))
            {
                // A replacement shell left only a hidden placeholder taskbar: float over its bar instead
                EnterFloatingMode(taskbarWindowHandle);
            }
            else
            {
                LeaveFloatingMode();

                // This prevents the window from trying to float above the taskbar as a separate entity
                int style = GetWindowLong(taskbarWindowHandle, GWL_STYLE);
                style = (style & ~WS_POPUP) | WS_CHILD;
                SetWindowLong(taskbarWindowHandle, GWL_STYLE, style);

                if (!ParentToTaskbar(taskbarWindowHandle, taskbarHandle)) // if this window is created faster than the Taskbar is loaded, then taskbarHandle will be NULL.
                {
                    ShowWindow(taskbarWindowHandle, 0 /*SW_HIDE*/);
                    return;
                }
            }

            CalculateAndSetPosition(taskbarHandle, taskbarWindowHandle, isMainTaskbarSelected);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Taskbar Widget error during setup");
        }
    }

    /// <summary>
    /// Hides the widget and detaches it from the Explorer taskbar so closing it never
    /// runs against a taskbar window that is being destroyed or rebuilt.
    /// </summary>
    internal void DetachFromTaskbar()
    {
        _isClosing = true;
        _timer.Stop();

        try
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero || !IsWindow(handle))
                return;

            ShowWindow(handle, 0 /*SW_HIDE*/);
            Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to hide Taskbar Widget before display change");
        }
    }

    private void UpdateWindowRegion(IntPtr windowHandle, params Rect[] rects)
    {
        if (!IsWindow(windowHandle))
            return;

        IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
        foreach (var r in rects)
        {
            // make sure rect is not empty - happens when setting elements to collapsed
            if (r == Rect.Empty)
                continue;

            IntPtr newRgn = CreateRectRgn((int)r.Left, (int)r.Top, (int)r.Right, (int)r.Bottom);
            if (newRgn == IntPtr.Zero)
            {
                Logger.Error($"Taskbar Widget error during CreateRectRgn({(int)r.Left}, {(int)r.Top}, {(int)r.Right}, {(int)r.Bottom}).");
                goto on_error;
            }

            if (CombineRgn(rgn, rgn, newRgn, 2 /*RGN_OR*/) == 0)
            {
                Logger.Error($"Taskbar Widget error during CombineRgn. Combined regions: {string.Join(", ", rects.Select(i => $"RECT({(int)i.Left}, {(int)i.Top}, {(int)i.Right}, {(int)i.Bottom})"))}");
                DeleteObject(newRgn);
                goto on_error;
            }

            DeleteObject(newRgn);
        }

        if (SetWindowRgn(windowHandle, rgn, true) == 0)
        {
            Logger.Error($"Taskbar Widget error during SetWindowRgn.");
            goto on_error;
        }

        // Simple debugging to display the window region:
#if false
        var whiteRect = WidgetCanvas.Children.Cast<FrameworkElement>().FirstOrDefault(e => e.Name == "test_border");
        if (whiteRect == null)
        {
            whiteRect = new System.Windows.Shapes.Rectangle() { Name = "test_border", Width = 20000, Height = 20000, Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Black) };
            WidgetCanvas.Children.Add(whiteRect);
            Canvas.SetLeft(whiteRect, -10000);
            Canvas.SetTop(whiteRect, -10000);
        }
#endif

        return;

on_error:

// All regions that were not sent without errors to SetWindowRgn must be destroyed manually
        DeleteObject(rgn);
        if (SetWindowRgn(windowHandle, IntPtr.Zero, true) == 0)
            Logger.Error("Taskbar Widget error during window region reset.");
    }

    private void UpdatePosition()
    {
        if (_isClosing || MainWindow.ExplorerRestarting || MainWindow.DisplayChanging)
            return;

        // Check premium status before allowing widget to be displayed
        if (!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked)
            return;

        try
        {
            var interop = new WindowInteropHelper(this);
            IntPtr taskbarHandle = GetSelectedTaskbarHandle(out bool isMainTaskbarSelected);

            // The taskbar is being rebuilt after a display change; touching it now can freeze Explorer.
            if (taskbarHandle == IntPtr.Zero || !IsWindow(taskbarHandle))
                return;

            ResetTaskbarCachesIfHandleChanged(taskbarHandle);

            if (interop.Handle == IntPtr.Zero)
            {
                if (MainWindow.ExplorerRestarting)
                {
                    Logger.Info("Skipping TaskbarWindow recovery during Explorer restart");
                    return;
                }

                _timer.Stop();

                Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        _mainWindow?.RecreateTaskbarWindow();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "Failed to signal MainWindow to recover Taskbar Widget window");
                    }
                }, DispatcherPriority.Background);

                return;
            }

            // If the Taskbar was not found during initialization or another taskbar was selected,
            // then we need to set the Taskbar as the Parent here.
            // A replacement shell may leave only a hidden placeholder taskbar: the widget then floats over its bar.
            if (IsReplacedTaskbar(taskbarHandle))
            {
                EnterFloatingMode(interop.Handle);
            }
            else if (GetParent(interop.Handle) != taskbarHandle || _floating)
            {
                LeaveFloatingMode();
                EnsureTaskbarChildStyle(interop.Handle);
                if (ParentToTaskbar(interop.Handle, taskbarHandle))
                {
                    _timer.Interval = NormalUpdateInterval;
                }
                else
                {
                    // Explorer rejects the re-parenting (error 87) for several seconds after a display change.
                    // Recreating the window doesn't help and only restarts the wait, so retry quickly with this one.
                    _timer.Interval = RetryUpdateInterval;
                    // don't leave an unparented widget visible at the screen's top-left
                    ShowWindow(interop.Handle, 0);
                    return;
                }
            }

            if (taskbarHandle != IntPtr.Zero && interop.Handle != IntPtr.Zero)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosing || !IsWindow(taskbarHandle) || !IsWindow(interop.Handle))
                        return;

                    CalculateAndSetPosition(taskbarHandle, interop.Handle, isMainTaskbarSelected);
                }, DispatcherPriority.Background);
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Taskbar Widget error during position update");
        }
    }

    private void ResetTaskbarCachesIfHandleChanged(IntPtr taskbarHandle)
    {
        if (_lastTaskbarHandle == taskbarHandle)
            return;

        _lastTaskbarHandle = taskbarHandle;
        _trayHandle = IntPtr.Zero;
        _widgetElement = null;
        _trayElement = null;
        _taskbarFrameElement = null;
        _pendingAutomationTasks.Clear();
    }

    /// <summary>
    /// True when Shell_TrayWnd exists but is not a taskbar the widget can live in (hidden, or a tiny
    /// placeholder): a replacement shell such as the rustyfiles Dock runs instead of Explorer's taskbar.
    /// The state must last a few seconds, so a taskbar Explorer is briefly rebuilding is not mistaken for one.
    /// </summary>
    private bool IsReplacedTaskbar(IntPtr taskbarHandle)
    {
        bool replaced = false;
        if (taskbarHandle != IntPtr.Zero && IsWindow(taskbarHandle))
        {
            if (!IsWindowShown(taskbarHandle) || !GetWindowRect(taskbarHandle, out RECT r))
            {
                replaced = true;
            }
            else
            {
                int width = r.Right - r.Left;
                int height = r.Bottom - r.Top;
                replaced = Math.Max(width, height) < 100 || Math.Min(width, height) < 8;
            }
        }

        if (!replaced)
        {
            _replacedTaskbarSince = null;
            return false;
        }

        if (_floating)
            return true;

        _replacedTaskbarSince ??= DateTime.UtcNow;
        return DateTime.UtcNow - _replacedTaskbarSince.Value >= ReplacedTaskbarDelay;
    }

    private DateTime? _replacedTaskbarSince;
    private static readonly TimeSpan ReplacedTaskbarDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Turns the widget into a topmost top-level window, to be laid over a replacement bar.
    /// </summary>
    private void EnterFloatingMode(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero || !IsWindow(windowHandle))
            return;

        int style = GetWindowLong(windowHandle, GWL_STYLE);
        if ((style & WS_CHILD) != 0)
        {
            // Clear WS_CHILD and set WS_POPUP after leaving the parent (as SetParent's documentation asks)
            SetParent(windowHandle, IntPtr.Zero);
            SetWindowLong(windowHandle, GWL_STYLE, (style & ~WS_CHILD) | WS_POPUP);
        }

        // Keep the floating widget out of task switchers and the replacement bar's list of apps
        int exStyle = GetWindowLong(windowHandle, GWL_EXSTYLE);
        int newExStyle = (exStyle | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW;
        if (newExStyle != exStyle)
            SetWindowLong(windowHandle, GWL_EXSTYLE, newExStyle);

        if (!_floating)
        {
            Logger.Info("Explorer's taskbar is hidden or replaced: the Taskbar Widget floats over the bar");
            _floating = true;
        }
    }

    /// <summary>
    /// Back to Explorer's taskbar: the caller parents the widget to it again.
    /// </summary>
    private void LeaveFloatingMode()
    {
        if (!_floating)
            return;

        Logger.Info("Explorer's taskbar is back: the Taskbar Widget is attached to it again");
        _floating = false;
    }

    /// <summary>
    /// Finds the bar to float over on the selected monitor: the rustyfiles Dock if it is there,
    /// otherwise the space the bar reserves at the edge of the work area. Also records the free
    /// spans between the bar's islands, for <see cref="GetFloatingPrimaryPos"/>.
    /// </summary>
    private bool TryGetFloatingBar(out RECT bar, out double dpiScale)
    {
        var monitor = MonitorUtil.GetSelectedMonitor(SettingsManager.Current.TaskbarWidgetSelectedMonitor);
        Rect m = monitor.monitorArea;
        Rect w = monitor.workArea;
        dpiScale = (monitor.dpiX > 0 ? monitor.dpiX : 96) / 96.0;

        RECT found = default;
        IntPtr backdrop = IntPtr.Zero;
        uint dockPid = 0;
        StringBuilder className = new(256);

        // 1. The rustyfiles Dock: its backdrop window spans the whole bar
        EnumWindows((wnd, _) =>
        {
            if (!IsWindowShown(wnd))
                return true;

            GetClassName(wnd, className, className.Capacity);
            if (className.ToString() != RustyfilesDockBackdropClass || !GetWindowRect(wnd, out RECT r))
                return true;

            var center = new Point((r.Left + r.Right) / 2.0, (r.Top + r.Bottom) / 2.0);
            if (!m.Contains(center))
                return true;

            found = r;
            backdrop = wnd;
            GetWindowProcessId(wnd, out dockPid);
            return false; // stop
        }, IntPtr.Zero);

        if (backdrop == IntPtr.Zero)
        {
            // 2. Whatever bar reserves space at an edge of the work area
            if (w.Bottom < m.Bottom)
                found = new RECT { Left = (int)m.Left, Top = (int)w.Bottom, Right = (int)m.Right, Bottom = (int)m.Bottom };
            else if (w.Top > m.Top)
                found = new RECT { Left = (int)m.Left, Top = (int)m.Top, Right = (int)m.Right, Bottom = (int)w.Top };
            else if (w.Left > m.Left)
                found = new RECT { Left = (int)m.Left, Top = (int)m.Top, Right = (int)w.Left, Bottom = (int)m.Bottom };
            else if (w.Right < m.Right)
                found = new RECT { Left = (int)w.Right, Top = (int)m.Top, Right = (int)m.Right, Bottom = (int)m.Bottom };
            else
            {
                // Nothing reserved: the taskbar is hidden with no bar in its place (or an auto-hiding one),
                // and there is nowhere to put the widget without covering other windows.
                bar = default;
                return false;
            }
        }

        bar = found;
        int barWidth = bar.Right - bar.Left;
        int barHeight = bar.Bottom - bar.Top;
        if (barWidth <= 0 || barHeight <= 0)
            return false;

        bool isVertical = barHeight > barWidth;
        int barStart = isVertical ? bar.Top : bar.Left;
        int barLength = isVertical ? barHeight : barWidth;
        int barCross = isVertical ? barWidth : barHeight;

        // The bar's islands: the Dock's other visible windows lying on the bar
        var islands = new List<(int Start, int End)>();
        if (dockPid != 0)
        {
            RECT barRect = bar;
            EnumWindows((wnd, _) =>
            {
                if (wnd == backdrop || !IsWindowShown(wnd))
                    return true;

                GetWindowProcessId(wnd, out uint pid);
                if (pid != dockPid || !GetWindowRect(wnd, out RECT r))
                    return true;

                int rw = r.Right - r.Left;
                int rh = r.Bottom - r.Top;
                if (rw <= 8 || rh <= 8)
                    return true; // corner patches

                bool onBar = isVertical
                    ? r.Left < barRect.Right && r.Right > barRect.Left && rw <= barCross * 2 && rh < barLength * 0.95
                    : r.Top < barRect.Bottom && r.Bottom > barRect.Top && rh <= barCross * 2 && rw < barLength * 0.95;

                if (onBar)
                    islands.Add(isVertical ? (r.Top - barStart, r.Bottom - barStart) : (r.Left - barStart, r.Right - barStart));

                return true;
            }, IntPtr.Zero);
        }

        // Free spans between the islands
        var gaps = new List<(int Start, int End)>();
        int cursor = 0;
        foreach (var island in islands.OrderBy(i => i.Start))
        {
            if (island.Start > cursor)
                gaps.Add((cursor, island.Start));
            cursor = Math.Max(cursor, island.End);
        }
        if (cursor < barLength)
            gaps.Add((cursor, barLength));

        _floatingGaps = gaps;
        return true;
    }

    private List<(int Start, int End)> _floatingGaps = [];

    /// <summary>
    /// Where the widget starts along a replacement bar: in the first free span that fits it
    /// (position "left"), the last one ("right"), or centred in the largest one ("center").
    /// </summary>
    private int GetFloatingPrimaryPos(int physicalWidth, double dpiScale)
    {
        bool visualizer = SettingsManager.Current.TaskbarVisualizerEnabled;
        int visualizerSpan = visualizer ? (int)(TaskbarVisualizer.Width * dpiScale) + 4 : 0;
        bool visualizerBefore = visualizer && SettingsManager.Current.TaskbarVisualizerPosition == 0;
        int content = physicalWidth + visualizerSpan;

        if (_floatingGaps.Count == 0)
            return FloatingIslandGap + (visualizerBefore ? visualizerSpan : 0);

        var fitting = _floatingGaps.Where(g => g.End - g.Start >= content + 2 * FloatingIslandGap).ToList();
        var candidates = fitting.Count > 0 ? fitting : _floatingGaps;

        int contentStart;
        switch (SettingsManager.Current.TaskbarWidgetPosition)
        {
            case 0:
                contentStart = candidates[0].Start + FloatingIslandGap;
                break;
            case 2:
                contentStart = candidates[^1].End - FloatingIslandGap - content;
                break;
            default:
                var largest = candidates.MaxBy(g => g.End - g.Start);
                contentStart = largest.Start + (largest.End - largest.Start - content) / 2;
                break;
        }

        return contentStart + (visualizerBefore ? visualizerSpan : 0);
    }

    private void CalculateAndSetPosition(IntPtr taskbarHandle, IntPtr taskbarWindowHandle, bool isMainTaskbarSelected)
    {
        // Prevent overlapping updates - if a previous update is still running
        // (e.g. waiting for an automation query timeout), skip this tick.
        if (_positionUpdateInProgress)
            return;
        _positionUpdateInProgress = true;

        try
        {
            double dpiScale;
            RECT taskbarRect;

            if (_floating)
            {
                // No Explorer taskbar: use the replacement bar's band on the selected monitor.
                // Without a bar to sit on, stay hidden rather than cover other windows.
                if (!IsWindow(taskbarWindowHandle))
                    return;

                if (!TryGetFloatingBar(out taskbarRect, out dpiScale))
                {
                    ShowWindow(taskbarWindowHandle, 0 /*SW_HIDE*/);
                    return;
                }
            }
            else
            {
            // get DPI scaling
            dpiScale = GetDpiForWindow(taskbarHandle) / 96.0;

            // Guard against invalid DPI (e.g. during explorer restart when handle is stale)
            if (dpiScale <= 0 || !IsWindow(taskbarHandle) || !IsWindow(taskbarWindowHandle))
                return;

            // Get Taskbar dimensions
            if (!SettingsManager.Current.LegacyTaskbarWidthEnabled)
            {
                // first, try to find the Taskbar.TaskbarFrame element in the XAML
                // this should give us the actual bounds of the taskbar, excluding invisible margins on some Windows configurations
                (bool success, Rect result) = GetTaskbarFrameRect(taskbarHandle);
                if (success)
                {
                    taskbarRect = new RECT
                    {
                        Left = (int)result.Left,
                        Top = (int)result.Top,
                        Right = (int)result.Right,
                        Bottom = (int)result.Bottom
                    };
                }
                else
                {
                    // fallback to GetWindowRect if we fail to get the frame bounds for some reason
                    GetWindowRect(taskbarHandle, out taskbarRect);
                }
            }
            else
            {
                // legacy method - GetWindowRect on the entire taskbar, which includes invisible margins on some Windows configurations
                GetWindowRect(taskbarHandle, out taskbarRect);
            }
            }

            int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
            int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

            // Vertical taskbar support: rotate and reposition widget when taskbar is taller than wide
            bool isVertical = taskbarHeight > taskbarWidth;
            double taskbarCrossSize = (isVertical ? taskbarWidth : taskbarHeight) / dpiScale;
            bool isSmallTaskbar = taskbarCrossSize < SmallTaskbarDetectionThreshold;
            int containerWidth = taskbarWidth;
            int containerHeight = taskbarHeight;

            Widget.SetSmallTaskbarMode(isSmallTaskbar);
            TaskbarVisualizer.SetSmallTaskbarMode(isSmallTaskbar);

            // Following SetWindowPos will set the position relative to the parent window,
            // so those coordinates need to be converted.
            if (_floating)
            {
                // Top-level window: screen coordinates, and above the replacement bar (itself topmost).
                // As a top-level window it can be minimized (e.g. by "show desktop"): bring it back,
                // without activating it, and hide it again if auto-hide wants it hidden.
                if (IsIconic(taskbarWindowHandle))
                {
                    ShowWindow(taskbarWindowHandle, 4 /*SW_SHOWNOACTIVATE*/);
                    if (Visibility != Visibility.Visible)
                        ShowWindow(taskbarWindowHandle, 0 /*SW_HIDE*/);
                }

                // A top-level WPF window gets its size back from WPF's own Width/Height on the next
                // layout pass (a child window does not), which would crop the widget: tell WPF too.
                double floatingWidth = containerWidth / dpiScale;
                double floatingHeight = containerHeight / dpiScale;
                if (Math.Abs(Width - floatingWidth) > 0.5 || Math.Abs(Height - floatingHeight) > 0.5)
                {
                    Width = floatingWidth;
                    Height = floatingHeight;
                }
                if (Math.Abs(Left - taskbarRect.Left / dpiScale) > 0.5 || Math.Abs(Top - taskbarRect.Top / dpiScale) > 0.5)
                {
                    Left = taskbarRect.Left / dpiScale;
                    Top = taskbarRect.Top / dpiScale;
                }

                // Only show it if WPF has it visible, so auto-hide keeps working.
                uint showFlag = Visibility == Visibility.Visible ? SWP_SHOWWINDOW : 0;
                SetWindowPos(taskbarWindowHandle, HWND_TOPMOST,
                         taskbarRect.Left, taskbarRect.Top,
                         containerWidth, containerHeight,
                         SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | showFlag);
            }
            else
            {
            POINT containerPos = new() { X = taskbarRect.Left, Y = taskbarRect.Top };
            ScreenToClient(taskbarHandle, ref containerPos);

            // Apply using SetWindowPos (Bypassing WPF layout engine).
            // HWND_TOP keeps this child window at the top of the taskbar's child z-order:
            // Explorer's taskbar XAML content bridge (Windows.UI.Composition.DesktopWindowContentBridge)
            // spans the whole taskbar and otherwise ends up above this window, hiding the widget.
            // Do NOT pass SWP_NOZORDER here, it would turn hWndInsertAfter into a no-op.
            SetWindowPos(taskbarWindowHandle, HWND_TOP,
                     containerPos.X, containerPos.Y,
                     containerWidth, containerHeight,
                     SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS | SWP_SHOWWINDOW);
            }
            var wRect = PositionWidget(taskbarHandle, taskbarRect, dpiScale, isMainTaskbarSelected, isVertical);
            var vRect = PositionVisualizer(taskbarHandle, taskbarRect, dpiScale, isMainTaskbarSelected, isVertical);

            UpdateWindowRegion(taskbarWindowHandle, wRect, vRect);

            _lastSelectedMonitor = SettingsManager.Current.TaskbarWidgetSelectedMonitor;
        }
        finally
        {
            _positionUpdateInProgress = false;
        }
    }

    private Rect PositionWidget(IntPtr taskbarHandle, RECT taskbarRect, double dpiScale, bool isMainTaskbarSelected, bool isVertical)
    {
        if (!SettingsManager.Current.TaskbarWidgetEnabled)
            return Rect.Empty;

        bool isTaskbarOnLeft = true;
        if (isVertical)
        {
            var monitorArea = MonitorUtil.GetMonitor(taskbarHandle).monitorArea;
            double distanceToLeft = Math.Abs(taskbarRect.Left - monitorArea.Left);
            double distanceToRight = Math.Abs(monitorArea.Right - taskbarRect.Right);
            isTaskbarOnLeft = distanceToLeft <= distanceToRight;
        }

        Widget.SetVerticalMode(isVertical, isTaskbarOnLeft);

        // Calculate widget size
        var (logicalWidth, logicalHeight) = Widget.CalculateSize(dpiScale);

        int physicalWidth = (int)(logicalWidth * dpiScale * _scale);
        int physicalHeight = (int)(logicalHeight * dpiScale);

        int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
        int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

        // Apply orientation transform
        Widget.LayoutTransform = isVertical ? new System.Windows.Media.RotateTransform(90) : null;
        Widget.RenderTransform = System.Windows.Media.Transform.Identity;

        // On a vertical taskbar the widget is rotated 90°, so the axes flip:
        //   primarySize = taskbarHeight, positioning runs along Y
        //   crossSize   = taskbarWidth,  widget is centered along X
        //   physicalWidth  = visual extent along primary axis (logical width = visual height after rotation)
        //   physicalHeight = visual extent along cross axis   (logical height = visual width after rotation)
        int primarySize = isVertical ? taskbarHeight : taskbarWidth;
        int crossSize = isVertical ? taskbarWidth : taskbarHeight;

        // Center on the cross axis; both orientations use physicalHeight for the cross dimension
        int crossPos = (crossSize - physicalHeight) / 2;

        // Primary axis position (calculated per-case below)
        int primaryPos = 0;

        if (_floating)
        {
            // Replacement bar: place the widget in the free space between its islands
            // instead of relative to Explorer's Widgets button and tray.
            primaryPos = GetFloatingPrimaryPos(physicalWidth, dpiScale);
        }
        else switch (SettingsManager.Current.TaskbarWidgetPosition)
        {
            case 0: // near start (left for horizontal, top for vertical)
                primaryPos = 20;

                if (SettingsManager.Current.TaskbarVisualizerEnabled && SettingsManager.Current.TaskbarVisualizerPosition == 0)
                    primaryPos += (int)(TaskbarVisualizer.Width * dpiScale) + 4;

                if (!SettingsManager.Current.TaskbarWidgetPadding)
                    break;

                // automatic widget padding to the start
                try
                {
                    // find widget button in XAML
                    (bool found, Rect nativeWidgetRect) = GetTaskbarWidgetRect(taskbarHandle);

                    // Accept only if the native Widgets button is in the start half of the taskbar
                    bool inStartHalf = isVertical
                        ? nativeWidgetRect.Bottom < (taskbarRect.Top + taskbarRect.Bottom) / 2.0
                        : nativeWidgetRect.Right < (taskbarRect.Left + taskbarRect.Right) / 2.0;

                    if (found && inStartHalf)
                    {
                        // Convert absolute screen position to relative position within taskbar
                        primaryPos = isVertical
                            ? (int)(nativeWidgetRect.Bottom - taskbarRect.Top) + 2
                            : (int)(nativeWidgetRect.Right - taskbarRect.Left) + 2;
                    }
                }
                catch (Exception ex)
                {
                    // fallback to default padding
                    Logger.Warn(ex, "Failed to get Widgets button position.");
                    primaryPos += _nativeWidgetsPadding + 2;
                }
                break;

            case 1: // center of the taskbar
                primaryPos = (primarySize - physicalWidth) / 2;

                if (SettingsManager.Current.TaskbarVisualizerEnabled)
                    if (SettingsManager.Current.TaskbarVisualizerPosition == 0)
                        primaryPos += (int)(TaskbarVisualizer.Width * dpiScale) / 2 + 4;
                    else
                        primaryPos -= (int)(TaskbarVisualizer.Width * dpiScale) / 2 - 4;
                break;

            case 2: // near end (right for horizontal, bottom for vertical)
                try
                {
                    if (SettingsManager.Current.TaskbarVisualizerEnabled && SettingsManager.Current.TaskbarVisualizerPosition == 1)
                        primaryPos -= (int)(TaskbarVisualizer.Width * dpiScale) - 4;

                    // Horizontal only: try to position next to native Widgets button on the end side
                    if (!isVertical && SettingsManager.Current.TaskbarWidgetPadding)
                    {
                        try
                        {
                            // find widget button in XAML
                            (bool found, Rect nativeWidgetRect) = GetTaskbarWidgetRect(taskbarHandle);

                            // make sure it's on the right side, otherwise ignore (widget might be to the left)
                            if (found && nativeWidgetRect.Left > (taskbarRect.Left + taskbarRect.Right) / 2.0)
                            {
                                // Convert absolute screen position to relative position within taskbar
                                primaryPos += (int)(nativeWidgetRect.Left - taskbarRect.Left) - 1 - physicalWidth;
                                break;
                            }
                        }
                        catch (Exception ex) // catch exception when getting widget position
                        {
                            Logger.Warn(ex, "Failed to get Widgets button position.");
                        }
                    }

                    // try to position next to system tray
                    if (!isMainTaskbarSelected)
                    {
                        // find secondary tray with automation
                        (bool found, Rect trayRect) = GetSystemTrayRect(taskbarHandle);

                        if (found)
                        {
                            // Convert absolute screen position to relative position within taskbar
                            double trayOffset = isVertical
                                ? trayRect.Top - taskbarRect.Top
                                : trayRect.Left - taskbarRect.Left;
                            primaryPos += (int)trayOffset - physicalWidth - (isVertical ? 2 : 1);
                            break;
                        }
                    }
                    else
                    {
                        // Primary taskbar: for vertical, try automation first (more reliable on ExplorerPatcher)
                        if (isVertical)
                        {
                            (bool trayFound, Rect trayAutomationRect) = GetSystemTrayRect(taskbarHandle);
                            if (trayFound && trayAutomationRect.Top >= taskbarRect.Top)
                            {
                                primaryPos += (int)(trayAutomationRect.Top - taskbarRect.Top) - physicalWidth - 2;
                                break;
                            }
                        }

                        // Primary taskbar: TrayNotifyWnd (original approach for horizontal, fallback for vertical)
                        if (_trayHandle == IntPtr.Zero || _lastSelectedMonitor != SettingsManager.Current.TaskbarWidgetSelectedMonitor)
                            _trayHandle = FindWindowEx(taskbarHandle, IntPtr.Zero, "TrayNotifyWnd", null);

                        if (_trayHandle != IntPtr.Zero)
                        {
                            GetWindowRect(_trayHandle, out RECT trayWndRect);
                            // Convert absolute screen position to relative position within taskbar
                            double trayOffset = isVertical
                                ? trayWndRect.Top - taskbarRect.Top
                                : trayWndRect.Left - taskbarRect.Left;

                            // For vertical: validate the tray is in the lower half of the taskbar
                            if (!isVertical || trayOffset > taskbarHeight / 2)
                            {
                                primaryPos += (int)trayOffset - physicalWidth - (isVertical ? 2 : 6); // trayOffset isn't 100% accurate, so we subtract a few pixels
                                break;
                            }
                        }
                        else if (!isVertical)
                        {
                            // TrayNotifyWnd not found on horizontal: fallback to right alignment,
                            // since we are aligning to the right side and know the size of the taskbar.
                            primaryPos += taskbarWidth - physicalWidth - 20;
                            break;
                        }
                    }

                    // Final fallback: place near the end of the taskbar
                    primaryPos += primarySize - physicalWidth - 20;
                }
                catch (Exception ex)
                {
                    // Fallback to left alignment
                    Logger.Warn(ex, "Failed to get System Tray position.");
                    primaryPos = isVertical ? primarySize - physicalWidth - 20 : 20;
                }
                break;
        }

        // The manual padding is tuned for Explorer's taskbar; on a replacement bar it would push
        // the widget out of its free space and over an island.
        if (!_floating)
            primaryPos += SettingsManager.Current.TaskbarWidgetManualPadding;

        // Set widget position within canvas
        // primaryPos → left (horizontal) or top (vertical); crossPos → top (horizontal) or left (vertical)
        Canvas.SetLeft(Widget, (isVertical ? crossPos : primaryPos) / dpiScale);
        Canvas.SetTop(Widget, (isVertical ? primaryPos : crossPos) / dpiScale);
        Widget.Width = physicalWidth / dpiScale;
        Widget.Height = physicalHeight / dpiScale;

        // After 90° LayoutTransform the visual bounding rect has swapped dimensions
        double rectW = isVertical ? physicalHeight : physicalWidth;
        double rectH = isVertical ? physicalWidth : physicalHeight;
        return new Rect(Canvas.GetLeft(Widget) * dpiScale, Canvas.GetTop(Widget) * dpiScale, rectW, rectH);
    }

    private Rect PositionVisualizer(IntPtr taskbarHandle, RECT taskbarRect, double dpiScale, bool isMainTaskbarSelected, bool isVertical)
    {
        if (!SettingsManager.Current.TaskbarVisualizerEnabled)
            return Rect.Empty;

        // Rotate visualizer 90° on vertical taskbar so it fits the slim width
        TaskbarVisualizer.LayoutTransform = isVertical ? new System.Windows.Media.RotateTransform(90) : null;

        int taskbarHeight = taskbarRect.Bottom - taskbarRect.Top;
        int taskbarWidth = taskbarRect.Right - taskbarRect.Left;

        // TaskbarVisualizer.Height (40) is the cross-axis extent for both orientations:
        //   horizontal: actual height = 40, centered vertically (-1 to match native element alignment)
        //   vertical:   visual width after rotation = 40, centered horizontally
        int crossSize = isVertical ? taskbarWidth : taskbarHeight;
        int crossOffset = isVertical ? 0 : -1; // -1 aligns with native taskbar elements on horizontal
        int crossPos = (crossSize - (int)(TaskbarVisualizer.Height * dpiScale)) / 2 + crossOffset;

        // TaskbarVisualizer.Width (84) is the primary-axis extent for both orientations:
        //   horizontal: actual width = 84
        //   vertical:   visual height after rotation = 84
        // Position adjacent to the widget along the primary axis
        double widgetPrimaryStart = isVertical ? Canvas.GetTop(Widget) : Canvas.GetLeft(Widget);
        int primaryPos;

        switch (SettingsManager.Current.TaskbarVisualizerPosition)
        {
            case 0: // before widget (left for horizontal, above for vertical)
                primaryPos = (int)(widgetPrimaryStart * dpiScale) - (int)(TaskbarVisualizer.Width * dpiScale);
                break;

            case 1: // after widget (right for horizontal, below for vertical)
                // Widget.Width holds the logical width; after 90° rotation its visual height = Widget.Width * dpiScale
                primaryPos = (int)(widgetPrimaryStart * dpiScale) + (int)(Widget.Width * dpiScale);
                break;

            default:
                primaryPos = 0;
                break;
        }

        // Set visualizer position within canvas
        // primaryPos → left (horizontal) or top (vertical); crossPos → top (horizontal) or left (vertical)
        Canvas.SetLeft(TaskbarVisualizer, (isVertical ? crossPos : primaryPos) / dpiScale);
        Canvas.SetTop(TaskbarVisualizer, (isVertical ? primaryPos : crossPos) / dpiScale);

        // After 90° LayoutTransform the visual bounding rect has swapped dimensions
        double rectW = isVertical ? TaskbarVisualizer.Height * dpiScale : TaskbarVisualizer.Width * dpiScale;
        double rectH = isVertical ? TaskbarVisualizer.Width * dpiScale : TaskbarVisualizer.Height * dpiScale;
        return new Rect(Canvas.GetLeft(TaskbarVisualizer) * dpiScale, Canvas.GetTop(TaskbarVisualizer) * dpiScale, rectW, rectH);
    }

    public void UpdateUi(string title, string artist, BitmapImage? icon, GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackStatus, GlobalSystemMediaTransportControlsSessionPlaybackControls? playbackControls = null, ImageSource? mediaPlayerIcon = null)
    {
        // Check premium status - hide widget if not unlocked
        if ((!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked))
        {
            if (_timer.IsEnabled) // pause timer to save resources
                _timer.Stop();

            Dispatcher.Invoke(() =>
            {
                Visibility = Visibility.Collapsed;
            });
            return;
        }

        // Autohide - Widget hides when playback is paused
        _lastPlaybackStatus = playbackStatus;

        bool hideWhilePaused = SettingsManager.Current.TaskbarWidgetAutoHide
            && playbackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        if ((SettingsManager.Current.TaskbarWidgetAutoHide))
        {
            // Media events arrive on arbitrary threads. A DispatcherTimer is bound to the dispatcher of the thread
            // that creates it, so one created on a thread without a message loop never ticks and, being kept in
            // _autoHideTimer, blocks every later hide timer. Keep all of this on the UI thread.
            Dispatcher.Invoke(() =>
            {
                if (playbackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    _autoHideTimer?.Stop();
                    _autoHideTimer = null;

                    Visibility = Visibility.Visible;
                }
                // Start delayed hide (not needed if the widget is already hidden)
                else if (_autoHideTimer == null && Visibility == Visibility.Visible)
                {
                    var localTimer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromMilliseconds(750)
                    };

                    localTimer.Tick += (s, e) =>
                    {
                        localTimer.Stop();
                        if (_autoHideTimer == localTimer)
                            _autoHideTimer = null;

                        if (_lastPlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            Visibility = Visibility.Collapsed;
                        }
                    };

                    _autoHideTimer = localTimer;
                    localTimer.Start();
                }
            });
        }

        if (!_timer.IsEnabled)
            _timer.Start();

        // Delegate UI update to widget control
        Widget.UpdateUi(title, artist, icon, playbackStatus, playbackControls, mediaPlayerIcon);

        // Update position after UI change
        Dispatcher.BeginInvoke(() => UpdatePosition(), DispatcherPriority.Background);

        // Don't re-show a widget that auto-hide has hidden: updates for paused/closed sessions
        // (e.g. another, filtered-out app being paused) must not make it flash up again
        if (!hideWhilePaused)
        {
            Dispatcher.Invoke(() =>
            {
                Visibility = Visibility.Visible;
            });
        }
    }

    public void RefreshAppVolumeTooltip()
    {
        Widget.RefreshAppVolumeTooltip();
    }

    public void UpdatePlaybackProgress(TimeSpan position, TimeSpan duration, DateTimeOffset lastUpdatedAt, bool isPlaying)
    {
        if (!SettingsManager.Current.TaskbarWidgetEnabled || !SettingsManager.Current.IsPremiumUnlocked)
        {
            Widget.StopPlaybackProgress();
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Widget.UpdatePlaybackProgress(position, duration, lastUpdatedAt, isPlaying));
            return;
        }

        Widget.UpdatePlaybackProgress(position, duration, lastUpdatedAt, isPlaying);
    }

    private (bool, Rect) GetTaskbarXamlElementRect(IntPtr taskbarHandle, ref AutomationElement? elementCache, string elementName)
    {
        if (taskbarHandle == IntPtr.Zero)
            return (false, Rect.Empty);

        try
        {
            // reset if monitor changed
            if (_lastSelectedMonitor != SettingsManager.Current.TaskbarWidgetSelectedMonitor)
                elementCache = null;

            // find widget in XAML
            if (elementCache == null)
            {
                if (_pendingAutomationTasks.TryGetValue(elementName, out var pendingTask) && !pendingTask.IsCompleted)
                    return (false, Rect.Empty);

                AutomationElement? found = null;
                var findTask = Task.Run(() =>
                {
                    var root = AutomationElement.FromHandle(taskbarHandle);
                    found = root.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, elementName));
                });
                _pendingAutomationTasks[elementName] = findTask;

                if (!findTask.Wait(1000))
                {
                    Logger.Warn("Timeout querying taskbar XAML element: " + elementName);
                    return (false, Rect.Empty);
                }

                // Propagate any exception from the background thread
                findTask.GetAwaiter().GetResult();
                elementCache = found;
            }

            if (elementCache == null) // widget most likely disabled
                return (false, Rect.Empty);

            try
            {
                if (_pendingAutomationTasks.TryGetValue(elementName, out var pendingTask) && !pendingTask.IsCompleted)
                {
                    elementCache = null;
                    return (false, Rect.Empty);
                }

                var cachedElement = elementCache;
                var boundsTask = Task.Run(() => cachedElement.Current.BoundingRectangle);
                _pendingAutomationTasks[elementName] = boundsTask;

                if (!boundsTask.Wait(500))
                {
                    Logger.Warn("Timeout getting bounds for taskbar XAML element: " + elementName);
                    elementCache = null;
                    return (false, Rect.Empty);
                }

                Rect elementRect = boundsTask.GetAwaiter().GetResult();

                if (elementRect == Rect.Empty) // widget shown before but most likely disabled now
                {
                    elementCache = null; // reset cache
                    return (false, Rect.Empty);
                }

                return (true, elementRect);
            }
            catch (ElementNotAvailableException)
            {
                // element became stale, reset cache
                Logger.Warn("Taskbar XAML element became stale, resetting cache: " + elementName);
                elementCache = null;
                return (false, Rect.Empty);
            }
        }
        catch (COMException ex)
        {
            Logger.Warn(ex, "COM error retrieving taskbar XAML element Rect: " + elementName);
            elementCache = null; // reset cache on error
            return (false, Rect.Empty);
        }
        catch (ElementNotAvailableException)
        {
            Logger.Warn("Taskbar XAML element not available, resetting cache: " + elementName);
            elementCache = null;
            return (false, Rect.Empty);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error retrieving taskbar XAML element Rect: " + elementName);
            elementCache = null; // reset cache on error
            return (false, Rect.Empty);
        }
    }

    /// <summary>
    /// Attempts to locate the Windows taskbar widgets button and retrieves its bounding rectangle.
    /// </summary>
    /// <returns>A tuple where the first value indicates whether the widgets button was found (<see langword="true"/> if found;
    /// otherwise, <see langword="false"/>), and the second value is the bounding rectangle of the button if found, or
    /// <see cref="Rect.Empty"/> if not found.</returns>
    private (bool, Rect) GetTaskbarWidgetRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _widgetElement, "WidgetsButton");
    }

    private (bool, Rect) GetSystemTrayRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _trayElement, "SystemTrayIcon");
    }

    private (bool, Rect) GetTaskbarFrameRect(IntPtr taskbarHandle)
    {
        return GetTaskbarXamlElementRect(taskbarHandle, ref _taskbarFrameElement, "TaskbarFrame");
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        _timer.Stop();
        _autoHideTimer?.Stop();
        _autoHideTimer = null;
        Widget.StopPlaybackProgress();
        _widgetElement = null;
        _trayElement = null;
        _taskbarFrameElement = null;
        _pendingAutomationTasks.Clear();
        base.OnClosed(e);
    }
}