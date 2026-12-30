// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

// Portions of this code are derived from:
// - gpkgpk/HideVolumeOSD: https://github.com/gpkgpk/HideVolumeOSD
//
// Copyright (c) 2022 gpkgpk
// Modifications copyright (c) 2026 The FluentFlyout Authors

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.ViewModels;
using MicaWPF.Controls;
using NLog;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Animation;
using static FluentFlyout.Classes.NativeMethods;

namespace FluentFlyoutWPF.Windows;

/// <summary>
/// Interaction logic for VolumeMixerWindow.xaml
/// </summary>
public partial class VolumeMixerWindow : MicaWindow
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
    public VolumeMixerViewModel ViewModel { get; } = new();
    public UserSettings UserSettings => SettingsManager.Current;

    private static IntPtr _nativeOsdElement = IntPtr.Zero;
    private static int _nativeOsdOriginalExStyle;
    private static readonly object _nativeOsdLock = new();
    private CancellationTokenSource _cts;
    private MainWindow _mainWindow;
    private readonly double _collapsedHeight = 50;
    private readonly double _normalWidth;
    private bool _isHiding = true;
    private long _visibilityTransitionVersion;
    private long _nativeOsdHideRequestVersion;

    private long _lastFlyoutTime = 0;
    private readonly TimeSpan _flyoutCooldown = TimeSpan.FromMilliseconds(500);

    public VolumeMixerWindow()
    {
        DataContext = this;
        WindowHelper.SetNoActivate(this);
        InitializeComponent();
        WindowHelper.SetTopmost(this);
        CustomWindowChrome.CaptionHeight = 0;
        CustomWindowChrome.UseAeroCaptionButtons = false;
        CustomWindowChrome.GlassFrameThickness = new Thickness(0);

        _mainWindow = (MainWindow)Application.Current.MainWindow;
        _cts = new CancellationTokenSource();
        _normalWidth = Width;

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.SessionVolumeChanged += OnSessionVolumeChanged;
    }

    // one day we might want to convert these to an interface
    public async void ShowFlyout(bool startExpanded = false)
    {
        if (FullscreenDetector.IsFullscreenApplicationRunning())
            return;

        long currentTime = Environment.TickCount64;

        if (currentTime - _lastFlyoutTime < _flyoutCooldown.TotalMilliseconds)
        {
            // Windows can raise its OSD for every repeated volume-key event while
            // our flyout is already open. The cooldown must not skip suppression.
            if (!_isHiding)
                ScheduleNativeOsdHide(Volatile.Read(ref _visibilityTransitionVersion));

            return;
        }

        _lastFlyoutTime = currentTime;

        if (_isHiding)
        {
            Interlocked.Increment(ref _visibilityTransitionVersion);
            _isHiding = false;
            if (SettingsManager.Current.VolumeMixerAcrylicWindowEnabled)
            {
                WindowBlurHelper.EnableBlur(this);
            }
            else
            {
                WindowBlurHelper.DisableBlur(this);
            }

            // refresh all data
            ViewModel.OnPollTick(null, EventArgs.Empty);

            bool aboveMedia = SettingsManager.Current.VolumeControlAboveMediaFlyout;
            if (aboveMedia)
            {
                Width = _mainWindow.Width;
                _mainWindow.OpenAnimation(this, aboveReference: _mainWindow, reserveNativeVolumeOsdSpace: true);
            }
            else
            {
                Width = _normalWidth;
                _mainWindow.OpenAnimation(this, alwaysBottom: true);
            }

            Show();
            WindowHelper.SetTopmost(this);

            _ = Task.Run(() =>
            {
                Thread.Sleep(MainWindow.getDuration());
                Dispatcher.Invoke(() =>
                {
                    if (startExpanded) ViewModel.IsExpanded = true;
                });
            });
        }
        else
        {
            // only expand if the flyout isn't expanded already
            if (startExpanded) ViewModel.IsExpanded = true;
        }

        // Windows may recreate/show its native OSD for every volume-key event,
        // including while this flyout is already visible. Retry briefly because
        // the native OSD island can be created just after the key event arrives.
        ScheduleNativeOsdHide(Volatile.Read(ref _visibilityTransitionVersion));

        _cts.Cancel();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(100, token); // check if mouse is over every 100ms
                // update master volume again because it can be slow to update when coming from a hardware key press
                ViewModel.SyncMasterFromDevice();

                bool mouseOverThis = WindowHelper.IsMouseOverWindow(this);
                bool mouseOverMedia = SettingsManager.Current.VolumeControlAboveMediaFlyout
                    && _mainWindow.Visibility == Visibility.Visible
                    && WindowHelper.IsMouseOverWindow(_mainWindow); // sync with media flyout

                if (!mouseOverThis && !mouseOverMedia)
                {
                    await Task.Delay(SettingsManager.Current.VolumeControlDuration, token);

                    mouseOverThis = WindowHelper.IsMouseOverWindow(this);
                    mouseOverMedia = SettingsManager.Current.VolumeControlAboveMediaFlyout
                        && _mainWindow.Visibility == Visibility.Visible
                        && WindowHelper.IsMouseOverWindow(_mainWindow);

                    if (!mouseOverThis && !mouseOverMedia)
                    {
                        await FinishHideAsync();
                        break;
                    }
                }
            }
        }
        catch (TaskCanceledException)
        {
            // do nothing
        }
    }

    /// <summary>
    /// Hides the flyout immediately, without waiting for the stay duration.
    /// Used when the volume flyout is synced with the media flyout.
    /// </summary>
    public async void HideFlyout()
    {
        if (_isHiding)
            return;

        _cts.Cancel();
        _lastFlyoutTime = 0; // dismissed on purpose: don't let the show cooldown swallow the next trigger
        await FinishHideAsync();
    }

    /// <summary>
    /// Plays the close animation, waits for it and hides the window.
    /// Returns without hiding when the flyout was reopened while the animation was running.
    /// </summary>
    private async Task FinishHideAsync()
    {
        long transitionVersion = Interlocked.Increment(ref _visibilityTransitionVersion);
        _mainWindow.CloseAnimation(this);
        _isHiding = true;
        await Task.Delay(MainWindow.getDuration());

        if (transitionVersion != _visibilityTransitionVersion || !_isHiding)
            return;

        WindowHelper.SetVisibility(this, false);
        ViewModel.IsExpanded = false;
        _ = Task.Run(() => ShowVolumeOsd());
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VolumeMixerViewModel.IsExpanded))
        {
            AnimateExpandCollapse(ViewModel.IsExpanded);
        }
    }

    private void OnSessionVolumeChanged(object? sender, EventArgs e)
    {
        _mainWindow.taskbarWindow?.RefreshAppVolumeTooltip();
    }

    protected override void OnClosed(EventArgs e)
    {
        Interlocked.Increment(ref _visibilityTransitionVersion);
        _cts.Cancel();
        _cts.Dispose();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.SessionVolumeChanged -= OnSessionVolumeChanged;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void ScheduleNativeOsdHide(long transitionVersion)
    {
        long requestVersion = Interlocked.Increment(ref _nativeOsdHideRequestVersion);

        _ = Task.Run(async () =>
        {
            int[] retryDelays = [0, 15, 35, 70, 120];

            foreach (int delay in retryDelays)
            {
                if (delay > 0)
                    await Task.Delay(delay);

                if (requestVersion != Volatile.Read(ref _nativeOsdHideRequestVersion)
                    || transitionVersion != Volatile.Read(ref _visibilityTransitionVersion)
                    || Volatile.Read(ref _isHiding)
                    || !SettingsManager.Current.VolumeControlEnabled)
                    return;

                try
                {
                    HideVolumeOsd();
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "Failed to hide native volume OSD; another attempt may succeed.");
                }
            }
        });
    }

    // derived from gpkgpk/HideVolumeOSD: https://github.com/gpkgpk/HideVolumeOSD
    private static void HideVolumeOsd()
    {
        lock (_nativeOsdLock)
        {
            if (_nativeOsdElement != IntPtr.Zero)
            {
                try
                {
                    Marshal.SetLastPInvokeError(0);
                    int previousStyle = SetWindowLong(_nativeOsdElement, GWL_EXSTYLE,
                        _nativeOsdOriginalExStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT);
                    if (previousStyle == 0 && Marshal.GetLastWin32Error() != 0)
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowLong failed");

                    if (!SetWindowPos(_nativeOsdElement, 0, -99999, -99999, 0, 0,
                        SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowPos failed");

                    ShowWindow(_nativeOsdElement, SW_SHOWMINNOACTIVE);
                    Logger.Debug("Successfully hid volume OSD using cached handle.");
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "Failed to hide volume OSD using previous handle. Attempting to find it again.");
                    _nativeOsdElement = IntPtr.Zero;
                }
            }

            // find widget in XAML; FindWindowEx must be given the previous handle as hwndChildAfter,
            // otherwise it returns the same first island forever and this loop never terminates
            IntPtr hwndXamlIsland = IntPtr.Zero, hwndOsd = IntPtr.Zero;
            while ((hwndXamlIsland = FindWindowEx(IntPtr.Zero, hwndXamlIsland, "XamlExplorerHostIslandWindow", null)) != IntPtr.Zero)
            {
                hwndOsd = FindWindowEx(hwndXamlIsland, IntPtr.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", "DesktopWindowXamlSource");
                if (hwndOsd == IntPtr.Zero)
                {
                    continue;
                }

                // check if the child window has the expected class name and title
                IntPtr hwndInputClass = FindWindowEx(hwndOsd, IntPtr.Zero, "Windows.UI.Input.InputSite.WindowClass", null);
                if (hwndInputClass == IntPtr.Zero)
                {
                    hwndOsd = IntPtr.Zero;
                    continue;
                }

                ShowWindow(hwndInputClass, SW_SHOWNOACTIVATE);
                if (GetWindowRect(hwndInputClass, out RECT rect))
                {
                    if (rect.Top == 0 && rect.Left == 0 && rect.Bottom == 0 && rect.Right == 0)
                    {
                        hwndOsd = IntPtr.Zero;
                    }
                    else break;
                }
            }

            if (hwndOsd == IntPtr.Zero)
            {
                Logger.Warn("OSD window not found.");
                return;
            }

            // the parent owns the hit-test region on the desktop
            _nativeOsdElement = hwndXamlIsland;
            _nativeOsdOriginalExStyle = GetWindowLong(_nativeOsdElement, GWL_EXSTYLE);
            Marshal.SetLastPInvokeError(0);
            int discoveredPreviousStyle = SetWindowLong(_nativeOsdElement, GWL_EXSTYLE,
                _nativeOsdOriginalExStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT);
            if (discoveredPreviousStyle == 0 && Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowLong failed while hiding volume OSD");

            if (!SetWindowPos(_nativeOsdElement, 0, -99999, -99999, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowPos failed while hiding volume OSD");

            ShowWindow(_nativeOsdElement, SW_SHOWMINNOACTIVE);
            Logger.Debug("Successfully hid volume OSD.");
        }
    }

    public static void ShowVolumeOsd()
    {
        lock (_nativeOsdLock)
        {
            if (_nativeOsdElement == IntPtr.Zero)
            {
                Logger.Warn("Did not try to restore OSD because it was either not found or was not hidden.");
                return;
            }

            SetWindowLong(_nativeOsdElement, GWL_EXSTYLE, _nativeOsdOriginalExStyle);
            SetWindowPos(_nativeOsdElement, 0, 0, 0, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            ShowWindow(_nativeOsdElement, SW_SHOWNOACTIVATE);
            Logger.Debug("Successfully restored volume OSD.");
        }
    }

    private void AnimateExpandCollapse(bool expand)
    {
        int msDuration = MainWindow.getDuration();
        var easing = msDuration > 0 ? _mainWindow.getEasingStyle(true) : null;
        var duration = new Duration(TimeSpan.FromMilliseconds(msDuration > 0 ? msDuration / 1.4 : 1));

        bool isTop = false;

        // check if the media flyout is at the top or bottom of the screen if applicable
        if (SettingsManager.Current.VolumeControlAboveMediaFlyout)
        {
            isTop = SettingsManager.Current.Position switch
            {
                3 or 4 or 5 => true,
                _ => false
            };
        }

        double expandedHeight;
        if (expand)
        {
            SessionsExpanded.Visibility = Visibility.Visible;
            SessionsSeparator.Visibility = Visibility.Visible;
            SessionsPanel.UpdateLayout();
        }

        // measure desired size
        SessionsExpanded.Measure(new Size(ActualWidth, double.PositiveInfinity));
        expandedHeight = _collapsedHeight + Math.Min(SessionsExpanded.DesiredSize.Height, 220);

        double targetHeight = expand ? expandedHeight : _collapsedHeight;
        double currentHeight = ActualHeight;
        double heightDelta = targetHeight - currentHeight;

        // When at the top, chevron points down (0°) when collapsed and up (180°) when expanded.
        // When at the bottom, chevron points up (180°) when expanded and down (0°) when collapsed.
        var chevronAnimation = new DoubleAnimation
        {
            To = isTop ? (expand ? 0 : 180) : (expand ? 180 : 0),
            Duration = duration,
            EasingFunction = easing
        };
        Dispatcher.Invoke(() =>
        {
            ChevronRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, chevronAnimation);
        });

        var heightAnimation = new DoubleAnimation
        {
            From = currentHeight,
            To = targetHeight,
            Duration = duration,
            EasingFunction = easing
        };

        // When at the top, the window grows downward so Top stays fixed.
        // When at the bottom, the window grows upward so Top shifts up by heightDelta.
        var topAnimation = new DoubleAnimation
        {
            From = Top,
            To = isTop ? Top : Top - heightDelta,
            Duration = duration,
            EasingFunction = easing
        };

        if (!expand)
        {
            heightAnimation.Completed += (s, e) =>
            {
                SessionsExpanded.Visibility = Visibility.Collapsed;
                SessionsSeparator.Visibility = Visibility.Collapsed;
            };
        }

        Dispatcher.Invoke(() =>
        {
            BeginAnimation(TopProperty, topAnimation);
            BeginAnimation(HeightProperty, heightAnimation);
        });
    }
}