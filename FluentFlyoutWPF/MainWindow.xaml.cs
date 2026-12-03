// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyout.Classes.Utils;
using FluentFlyout.Controls;
using FluentFlyout.Windows;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Services;
using FluentFlyoutWPF.Classes.Utils;
using FluentFlyoutWPF.ViewModels;
using FluentFlyoutWPF.Windows;
using MicaWPF.Controls;
using MicaWPF.Core.Extensions;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Windows.ApplicationModel;
using Windows.Media.Control;
using static FluentFlyout.Classes.NativeMethods;
using static FluentFlyoutWPF.Classes.Utils.MonitorUtil;
using static WindowsMediaController.MediaManager;


namespace FluentFlyoutWPF;

public partial class MainWindow : MicaWindow
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private int WM_TASKBARCREATED, WM_SHELLHOOK;

    private IntPtr _hookId = IntPtr.Zero;
    private LowLevelKeyboardProc _hookProc;

    private CancellationTokenSource cts; // to close the flyout after a certain time
    private long _lastFlyoutTime = 0;

    public readonly WindowsMediaController.MediaManager mediaManager = new();

    // for detecting changes in settings (lazy way)
    private int _position = SettingsManager.Current.Position;
    private bool _layout = SettingsManager.Current.CompactLayout;
    private bool _repeatEnabled = SettingsManager.Current.RepeatEnabled;
    private bool _shuffleEnabled = SettingsManager.Current.ShuffleEnabled;
    private bool _playerInfoEnabled = SettingsManager.Current.PlayerInfoEnabled;
    private bool _centerTitleArtist = SettingsManager.Current.CenterTitleArtist;
    private bool _seekBarEnabled = SettingsManager.Current.SeekbarEnabled;
    private bool _alwaysDisplay = SettingsManager.Current.MediaFlyoutAlwaysDisplay;
    private bool _showDragHandle = SettingsManager.Current.MediaFlyoutShowDragHandle;
    private bool _mediaSessionSupportsSeekbar = false; // default off to handle initialization
    private bool _acrylicEnabled = false; // default off to handle initialization

    static Mutex singleton = new Mutex(true, "FluentFlyout"); // to prevent multiple instances of the app
    private bool _volumeShortcutKeyDown;
    private NextUpWindow? nextUpWindow = null; // to prevent multiple instances of NextUpWindow
    private string currentTitle = ""; // to prevent NextUpWindow from showing the same song

    private readonly int _seekbarUpdateInterval = 300;
    private readonly Timer _positionTimer;
    private bool _isActive;
    private bool _isDragging;
    private bool _isDraggingFlyout;
    private bool _hasDraggedFlyout;
    private NativeMethods.POINT _dragStartCursor;
    private Rect _dragStartWindowRect;
    private Rect _dragStartVolumeRect;
    private bool _hasVolumeMixerOpen;
    private bool _isHiding = true;

    private LockWindow? lockWindow;
    private DateTime _lastSelfUpdateTimestamp = DateTime.MinValue;

    internal TaskbarWindow? taskbarWindow;

    private VolumeMixerWindow? volumeMixerWindow;

    private readonly DispatcherTimer _displayRefreshTimer;
    private string _pendingDisplayRefreshReason = "Unknown";
    private bool _displayRefreshInProgress;
    private bool _isCleaningUp;

    internal static volatile bool ExplorerRestarting = false;

    private readonly FantCover _songCover;

    public MainWindow()
    {
        DataContext = SettingsManager.Current;
        WindowHelper.SetNoActivate(this); // prevents some fullscreen apps from minimizing
        InitializeComponent();
        _songCover = new FantCover(SongImageBorder, SongImage);
        WindowHelper.SetTopmost(this); // more prevention of fullscreen apps minimizing

        _displayRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _displayRefreshTimer.Tick += DisplayRefreshTimer_Tick;

        if (!singleton.WaitOne(TimeSpan.Zero, true)) // if another instance is already running, close this one
        {
            // Signal the existing instance to open settings
            Task.Run(() =>
            {
                try
                {
                    using (EventWaitHandle settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "FluentFlyout_OpenSettings"))
                    {
                        settingsEvent.Set();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Failed to signal existing instance");
                }
            });

            Environment.Exit(0);
        }

        Logger.Info("Starting FluentFlyout MainWindow");

        // in the existing instance, listen for the signal to open settings
        Task.Run(() =>
        {
            try
            {
                using (EventWaitHandle settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "FluentFlyout_OpenSettings"))
                {
                    while (true)
                    {
                        settingsEvent.WaitOne();
                        Application.Current.Dispatcher.Invoke(() => { SettingsWindow.ShowInstance(); });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Settings event listener error");
            }
        });

        try
        {
            SettingsManager.RestoreSettings();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to restore settings: {ex.Message}");
            Logger.Error(ex, "Failed to restore settings");
        }

        // RestoreSettings may replace SettingsManager.Current instance, so rebind DataContext.
        DataContext = SettingsManager.Current;

        if (SettingsManager.Current.Startup == true) // add to startup programs if enabled, needs improvement
        {
            RegistryKey? key = Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
            string? executablePath = Environment.ProcessPath;
            if (key != null && executablePath != null)
                key.SetValue("FluentFlyout", executablePath);
        }

        // display tray icon if enabled
        if (!SettingsManager.Current.NIconHide)
        {
            nIcon.Visibility = Visibility.Visible;
        }

        cts = new CancellationTokenSource();

        mediaManager.Start();

        _hookProc = HookCallback;
        _hookId = SetHook(_hookProc);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -Width - 20; // workaround for window appearing on the screen before the animation starts
        CustomWindowChrome.CaptionHeight = 0; // hide the title bar

        mediaManager.OnAnyMediaPropertyChanged += MediaManager_OnAnyMediaPropertyChanged;
        mediaManager.OnAnyPlaybackStateChanged += CurrentSession_OnPlaybackStateChanged;
        mediaManager.OnAnyTimelinePropertyChanged += MediaManager_OnAnyTimelinePropertyChanged;
        mediaManager.OnAnySessionClosed += MediaManager_OnAnySessionClosed;

        InitializeHeadsetControls();

        WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");
        WM_SHELLHOOK = RegisterWindowMessage("SHELLHOOK");
        RegisterShellHookWindow(new WindowInteropHelper(this).Handle);

        _positionTimer = new Timer(SeekbarUpdateUi, null, Timeout.Infinite, Timeout.Infinite);
        if (_seekBarEnabled && GetActiveMediaSession() is { } session)
        {
            UpdateSeekbarCurrentDuration(session.ControlSession.GetTimelineProperties().Position);
        }

        string previousVersion = SettingsManager.Current.LastKnownVersion;
        _ = CheckForExperimentsOnStartupAsync(previousVersion);

        // apply other things on new thread
        Dispatcher.Invoke(() =>
        {
            LocalizationManager.ApplyLocalization();

            string currentVersion;
            try // update last known version. gets the version of the app, works only in release mode
            {
                var version = Package.Current.Id.Version;
                currentVersion = $"v{version.Major}.{version.Minor}.{version.Build}";
            }
            catch
            {
                currentVersion = "debug";
            }

            if (string.IsNullOrWhiteSpace(SettingsManager.Current.LastViewedChangelogVersion))
            {
                SettingsManager.Current.LastViewedChangelogVersion =
                    string.IsNullOrWhiteSpace(previousVersion) ? currentVersion : previousVersion;
            }

            SettingsManager.Current.LastKnownVersion = currentVersion;
            Logger.Info($"Current version: {SettingsManager.Current.LastKnownVersion}");

            Notifications.ShowFirstOrUpdateNotification(previousVersion, SettingsManager.Current.LastKnownVersion);
            FlowDirection = SettingsManager.Current.FlowDirection;

            // check for updates on startup
            _ = CheckForUpdatesOnStartupAsync();
        });
    }

    private async Task CheckForExperimentsOnStartupAsync(string previousVersion)
    {
        OnboardingExperiment(previousVersion);
    }

    private void OnboardingExperiment(string previousVersion)
    {
        // show onboarding to new users (no previous version stored = user has never run the app before)
        if (string.IsNullOrEmpty(previousVersion))
        {
            if (ExperimentsService.HasExperiments)
            {
                if (ExperimentsService.CheckUuidInExperiment("onboarding") == "A")
                    OnboardingWindow.ShowInstance();
                else
                {
                    SettingsWindow.ShowInstance();
                    _ = TelemetryService.SendTelemetryEventAsync("onboarding_completed", "onboarding");
                }
            }
            else
                OnboardingWindow.ShowInstance();
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            var result = await UpdateCheckerService.CheckForUpdatesAsync(SettingsManager.Current.LastKnownVersion);

            if (result.Success)
            {
                UpdateState.Current.IsUpdateAvailable = result.IsUpdateAvailable;
                UpdateState.Current.NewestVersion = result.NewestVersion;
                UpdateState.Current.UpdateUrl = result.UpdateUrl;
                UpdateState.Current.LastUpdateCheck = result.CheckedAt;

                if (result.IsUpdateAvailable)
                {
                    Notifications.ShowUpdateAvailableNotification(result.NewestVersion, result.UpdateUrl);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to check for updates on startup");
        }
    }

    public bool IsSessionAllowed(MediaSession? session)
    {
        if (session == null) return false;
        if (!SettingsManager.Current.AppFilteringEnabled) return true;

        string appId = session.Id ?? string.Empty;
        string appName = MediaPlayerData.GetAndCacheMediaPlayerData(appId).Item1 ?? appId;

        if (SettingsManager.Current.AppFilteringMode == 0) // Blacklist mode
        {
            if (SettingsManager.Current.BlockedApps != null &&
                SettingsManager.Current.BlockedApps.Any(b => MatchesFilterEntry(b, appName, appId)))
                return false;

            return true;
        }
        else // Whitelist mode
        {
            if (SettingsManager.Current.AllowedApps != null &&
                SettingsManager.Current.AllowedApps.Any(a => MatchesFilterEntry(a, appName, appId)))
                return true;

            return false;
        }
    }

    // display names are matched in full: entries always hold a whole app name, and a substring match let one entry
    // swallow others (blocking "Amazon Music" also blocked "Amazon Music SMTC Bridge"). the session id keeps substring
    // matching so an entry can still target a whole package or publisher
    private static bool MatchesFilterEntry(string entry, string appName, string appId)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false; // an empty entry would match every session

        return appName.Equals(entry, StringComparison.OrdinalIgnoreCase) || appId.Contains(entry, StringComparison.OrdinalIgnoreCase);
    }

    public MediaSession? GetActiveMediaSession()
    {
        var validSessions = mediaManager.CurrentMediaSessions.Values.Where(IsSessionAllowed).ToList();

        if (validSessions.Count == 0) return null;

        var pinnedId = SettingsManager.Current.PinnedSessionId;
        if (!string.IsNullOrEmpty(pinnedId))
        {
            var pinned = validSessions.FirstOrDefault(s => s.Id == pinnedId);
            if (pinned != null)
                return pinned;

            SettingsManager.Current.PinnedSessionId = string.Empty;
        }

        var focused = mediaManager.GetFocusedSession();
        if (focused != null && validSessions.Any(s => s.Id == focused.Id))
            return focused;

        return validSessions.FirstOrDefault();
    }

    public float? GetActiveMediaAppVolume()
    {
        if (volumeMixerWindow?.ViewModel is not { } volumeMixerViewModel ||
            GetActiveMediaSession() is not { } activeSession)
            return null;

        int? processId = MediaPlayerData.GetAndCacheProcessId(activeSession.Id);
        return processId.HasValue
            ? volumeMixerViewModel.GetSessionVolume(processId.Value)
            : null;
    }

    public void AdjustTaskbarVolume(float delta)
    {
        if (volumeMixerWindow?.ViewModel is not { } volumeMixerViewModel) return;

        switch (SettingsManager.Current.TaskbarWidgetScrollVolumeMode)
        {
            // 0 = disabled, 1 = master volume, 2 = active media session
            case 1:
                bool success = volumeMixerViewModel.TryAdjustMasterVolume(delta);

                if (success && SettingsManager.Current.VolumeControlEnabled)
                    volumeMixerWindow?.ShowFlyout();
                break;

            case 2:
                if (GetActiveMediaSession() is not { } activeSession) return;

                int? processId = MediaPlayerData.GetAndCacheProcessId(activeSession.Id);
                if (processId.HasValue)
                {
                    volumeMixerViewModel.TryAdjustSessionVolume(processId.Value, delta);
                }
                break;
        }
    }

    public void RefreshFilteredMedia()
    {
        UpdateTaskbar();

        if (IsVisible)
        {
            var activeSession = GetActiveMediaSession();

            // UpdateUI handles a null value internally so we haven't checked for null here.
            UpdateUI(activeSession!);

            if (activeSession != null)
            {
                HandlePlayBackState(activeSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus);
            }
            else
            {
                HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            }
        }
    }

    public async Task<bool> TrySkipPreviousAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession == null) return false;
        return await focusedSession.ControlSession.TrySkipPreviousAsync();
    }

    public async Task<bool> TryTogglePlayPauseAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession == null) return false;
        return await focusedSession.ControlSession.TryTogglePlayPauseAsync();
    }

    public async Task<bool> TrySkipNextAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession == null) return false;
        return await focusedSession.ControlSession.TrySkipNextAsync();
    }

    public async Task<bool> TryOpenMediaPlayerAsync()
    {
        try
        {
            if (GetActiveMediaSession() is { } activeSession)
            {
                var mediaProperties = TryGetMediaProperties(activeSession.ControlSession);
                return await Task.Run(() => MediaPlayerData.TryActivateMediaPlayer(activeSession.Id, mediaProperties?.Title));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open media player");
        }
        return false;
    }

    private static GlobalSystemMediaTransportControlsSessionMediaProperties? TryGetMediaProperties(GlobalSystemMediaTransportControlsSession controlSession)
    {
        try
        {
            return controlSession.TryGetMediaPropertiesAsync().GetAwaiter().GetResult();
        }
        catch (COMException ex)
        {
            Logger.Error(ex, "Failed to retrieve data from the player");
            return null;
        }
    }

    private void openSettings(object? sender, EventArgs e)
    {
        SettingsWindow.ShowInstance();
    }

    public static int getDuration() // get the duration of the animation based on the speed setting
    {
        int msDuration = SettingsManager.Current.FlyoutAnimationSpeed switch
        {
            0 => 0, // off
            1 => 150, // 0.5x
            2 => 300, // 1x
            3 => 450, // 1.5x
            4 => 600, // 2x
            _ => 900 // 3x
        };
        return msDuration;
    }

    public EasingFunctionBase getEasingStyle(bool easeOut)
    {
        EasingMode easingMode = easeOut ? EasingMode.EaseOut : EasingMode.EaseIn;
        EasingFunctionBase easingStyle = SettingsManager.Current.FlyoutAnimationEasingStyle switch
        {
            // 0 is linear, null
            1 => new SineEase { EasingMode = easingMode }, // sine
            2 => new QuadraticEase { EasingMode = easingMode }, // quadratic
            _ => new CubicEase { EasingMode = easingMode }, // cubic
        };
        return easingStyle;
    }

    private MonitorUtil.MonitorInfo getSelectedMonitor()
    {
        return MonitorUtil.GetSelectedMonitor(SettingsManager.Current.FlyoutSelectedMonitor);
    }

    /// <summary>
    /// Computes the final resting position (left, top) for a window based on the current
    /// position setting and the selected monitor's work area.
    /// </summary>
    private static double GetBottomCenterFlyoutBottomMargin(bool reserveNativeVolumeOsdSpace)
    {
        if (!reserveNativeVolumeOsdSpace)
            return 16;

        return SettingsManager.Current.VolumeControlEnabled && SettingsManager.Current.VolumeControlAboveMediaFlyout ? 16 : 80;
    }

    public void UpdatePositionFromSettings()
    {
        if (Application.Current == null || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.Invoke(() =>
        {
            if (!IsVisible || _isDraggingFlyout)
            {
                return;
            }

            var monitor = getSelectedMonitor();
            var workArea = monitor.workArea;
            var windowRect = WindowHelper.GetPlacement(this);
            double rawWidth = Width > 0 ? (Width * monitor.dpiX / 96.0) : windowRect.Width;
            double rawHeight = Height > 0 ? (Height * monitor.dpiY / 96.0) : windowRect.Height;
            windowRect = new Rect(windowRect.Left, windowRect.Top, rawWidth, rawHeight);
            var (finalLeft, finalTop) = GetFinalPosition(windowRect, workArea, reserveNativeVolumeOsdSpace: true);

            WindowHelper.SetPositionAndSize(this, finalLeft, finalTop, rawWidth, rawHeight);

            if (volumeMixerWindow != null && volumeMixerWindow.IsVisible)
            {
                if (SettingsManager.Current.VolumeControlAboveMediaFlyout)
                {
                    volumeMixerWindow.Width = this.Width;
                    volumeMixerWindow.UpdateLayout();
                    var volRect = WindowHelper.GetPlacement(volumeMixerWindow);
                    double volRawHeight = volumeMixerWindow.ActualHeight > 0
                        ? (volumeMixerWindow.ActualHeight * monitor.dpiY / 96.0)
                        : (volRect.Height > 0 ? volRect.Height : (volumeMixerWindow.Height * monitor.dpiY / 96.0));

                    bool isTop = SettingsManager.Current.Position switch
                    {
                        3 or 4 or 5 => true,
                        6 => finalTop < (workArea.Top + workArea.Height / 2),
                        _ => false
                    };
                    double volLeft = finalLeft;
                    double volTop = isTop ? finalTop + windowRect.Height + 8 : finalTop - volRawHeight - 8;
                    WindowHelper.SetPositionAndSize(volumeMixerWindow, volLeft, volTop, windowRect.Width, volRawHeight);
                    volumeMixerWindow.UpdateChevronOrientation();
                }
                else
                {
                    volumeMixerWindow.Width = volumeMixerWindow.NormalWidth;
                    volumeMixerWindow.UpdateLayout();
                    var volRect = WindowHelper.GetPlacement(volumeMixerWindow);
                    double volRawWidth = volumeMixerWindow.NormalWidth * monitor.dpiX / 96.0;
                    double volRawHeight = volumeMixerWindow.ActualHeight > 0
                        ? (volumeMixerWindow.ActualHeight * monitor.dpiY / 96.0)
                        : (volRect.Height > 0 ? volRect.Height : (volumeMixerWindow.Height * monitor.dpiY / 96.0));

                    double volLeft = workArea.Left + workArea.Width / 2 - volRawWidth / 2;
                    double volTop = workArea.Top + workArea.Height - volRawHeight - 16;
                    WindowHelper.SetPositionAndSize(volumeMixerWindow, volLeft, volTop, volRawWidth, volRawHeight);
                    volumeMixerWindow.UpdateChevronOrientation();
                }
            }
        });
    }

    private (double left, double top) GetFinalPosition(Rect windowRect, Rect workArea, bool reserveNativeVolumeOsdSpace = false)
    {
        int position = SettingsManager.Current.Position;
        if (position == 6)
        {
            double customLeft = SettingsManager.Current.CustomFlyoutLeft;
            double customTop = SettingsManager.Current.CustomFlyoutTop;
            if (!double.IsNaN(customLeft) && !double.IsNaN(customTop))
            {
                double customClampedLeft = Math.Max(workArea.Left, Math.Min(customLeft, workArea.Left + workArea.Width - windowRect.Width));
                double customClampedTop = Math.Max(workArea.Top, Math.Min(customTop, workArea.Top + workArea.Height - windowRect.Height));
                return (customClampedLeft, customClampedTop);
            }

            return (workArea.Left + 16, workArea.Top + workArea.Height - windowRect.Height - 16);
        }

        double left = position switch
        {
            0 or 3 => workArea.Left + 16,
            2 or 5 => workArea.Left + workArea.Width - windowRect.Width - 16,
            _ => workArea.Left + workArea.Width / 2 - windowRect.Width / 2
        };
        double top = position switch
        {
            0 or 2 => workArea.Top + workArea.Height - windowRect.Height - 16,
            1 => workArea.Top + workArea.Height - windowRect.Height - GetBottomCenterFlyoutBottomMargin(reserveNativeVolumeOsdSpace),
            _ => workArea.Top + 16
        };
        return (left, top);
    }

    public void OpenAnimation(MicaWindow window, bool alwaysBottom = false, MonitorInfo? selectedMonitor = null, MicaWindow? aboveReference = null, bool reserveNativeVolumeOsdSpace = false)
    {
        if (window.Triggers[0] is not EventTrigger eventTriggers)
        {
            Logger.Error("OpenAnimation: EventTriggers is null.");
            return;
        }
        if (eventTriggers.Actions[0] is not BeginStoryboard beginStoryboard)
        {
            Logger.Error("OpenAnimation: BeginStoryboard is null.");
            return;
        }
        var storyboard = beginStoryboard.Storyboard;

        DoubleAnimation moveAnimation = (DoubleAnimation)storyboard.Children[0];
        var monitor = selectedMonitor != null ? selectedMonitor.Value : getSelectedMonitor();
        var workArea = monitor.workArea;

        // prevent flickering
        WindowHelper.SetVisibility(window, false); // window.Visibility = Visibility.Hidden works with some delay

        // Update the DPI by moving the window to the target workArea, ignoring WPF scaling
        WindowHelper.SetPosition(window, workArea.Left, workArea.Top);
        var windowRect = WindowHelper.GetPlacement(window); // here we take the updated window size in raw coordinates.
        double rawWidth = window.Width > 0 ? (window.Width * monitor.dpiX / 96.0) : windowRect.Width;
        double rawHeight = window.Height > 0 ? (window.Height * monitor.dpiY / 96.0) : windowRect.Height;
        windowRect = new Rect(windowRect.Left, windowRect.Top, rawWidth, rawHeight);

        double window_left = 0;

        // If a reference window is provided and visible, position the window next to it
        if (aboveReference != null && aboveReference.IsVisible)
        {
            // Here we work with raw monitor coordinates, without taking DPI into account.
            var refPlacement = WindowHelper.GetPlacement(aboveReference);
            double refWidth = aboveReference.Width > 0 ? (aboveReference.Width * monitor.dpiX / 96.0) : refPlacement.Width;
            double refHeight = aboveReference.Height > 0 ? (aboveReference.Height * monitor.dpiY / 96.0) : refPlacement.Height;

            var refRect = new Rect(0, 0, refWidth, refHeight);
            var (refLeft, refTop) = GetFinalPosition(refRect, workArea, reserveNativeVolumeOsdSpace);

            if (refPlacement.Left != refLeft || refPlacement.Top != refTop)
            {
                WindowHelper.SetPosition(aboveReference, refLeft, refTop);
            }

            window_left = refLeft + refWidth / 2 - windowRect.Width / 2;
            double aboveTop = refTop - windowRect.Height - 8;
            bool isTop = SettingsManager.Current.Position switch
            {
                3 or 4 or 5 => true,
                6 => refTop < (workArea.Top + workArea.Height / 2),
                _ => false
            };

            // If the reference window is too close to the top edge, we place the flyout below it instead of above to prevent it from going off-screen.
            if (isTop)
                aboveTop = refTop + refHeight + 8;
            else
                aboveTop = Math.Max(workArea.Top, aboveTop);

            moveAnimation.To = aboveTop;
            if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                moveAnimation.From = moveAnimation.To;
            else
                moveAnimation.From = isTop ? aboveTop - 20 : aboveTop + 20;
        }
        // default behavior: position the flyout based on the user's settings
        else if (alwaysBottom == false)
        {
            _position = SettingsManager.Current.Position;
            if (_position == 0)
            {
                window_left = workArea.Left + 16;
                moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0) // if off, don't animate (just appear at the bottom)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4; // appear from the bottom of the screen
            }
            else if (_position == 1)
            {
                window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
                double bottomMargin = GetBottomCenterFlyoutBottomMargin(reserveNativeVolumeOsdSpace);
                double moveTo = workArea.Top + workArea.Height - windowRect.Height - bottomMargin;
                moveAnimation.To = moveTo;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveTo;
                else
                    moveAnimation.From = moveTo + 20;
            }
            else if (_position == 2)
            {
                window_left = workArea.Left + workArea.Width - windowRect.Width - 16;
                moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4;
            }
            else if (_position == 3)
            {
                window_left = workArea.Left + 16;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
            else if (_position == 4)
            {
                window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
            else if (_position == 5)
            {
                window_left = workArea.Left + workArea.Width - windowRect.Width - 16;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
            else if (_position == 6)
            {
                double targetLeft = SettingsManager.Current.CustomFlyoutLeft;
                double targetTop = SettingsManager.Current.CustomFlyoutTop;

                if (double.IsNaN(targetLeft) || double.IsNaN(targetTop))
                {
                    targetLeft = workArea.Left + 16;
                    targetTop = workArea.Top + workArea.Height - windowRect.Height - 16;
                }
                else
                {
                    targetLeft = Math.Max(workArea.Left, Math.Min(targetLeft, workArea.Left + workArea.Width - windowRect.Width));
                    targetTop = Math.Max(workArea.Top, Math.Min(targetTop, workArea.Top + workArea.Height - windowRect.Height));
                }

                window_left = targetLeft;
                moveAnimation.To = targetTop;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                {
                    bool isTopHalf = targetTop < (workArea.Top + workArea.Height / 2);
                    moveAnimation.From = isTopHalf ? targetTop - 8 : targetTop + 8;
                }
            }
        }
        // other cases (e.g. if alwaysBottom is true): position the flyout at the bottom center of the screen
        else
        {
            window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
            moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
            if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                moveAnimation.From = moveAnimation.To;
            else
                moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4;
        }

        // Set the initial position in raw coordinates.
        WindowHelper.SetPosition(window, window_left, moveAnimation.From!.Value);

        // Next coordinates will be used to set Window.Top, which takes DPI into account,
        // so we need to convert the coordinates to DPI scale.
        moveAnimation.From *= 96.0 / monitor.dpiY;
        moveAnimation.To *= 96.0 / monitor.dpiY;

        int msDuration = getDuration();

        DoubleAnimation opacityAnimation = (DoubleAnimation)storyboard.Children[1];
        if (SettingsManager.Current.FlyoutAnimationSpeed != 0) opacityAnimation.From = 0;
        opacityAnimation.To = 1;
        opacityAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        if (SettingsManager.Current.FlyoutAnimationEasingStyle == 0) moveAnimation.EasingFunction = opacityAnimation.EasingFunction = null;
        else moveAnimation.EasingFunction = opacityAnimation.EasingFunction = getEasingStyle(true);
        moveAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        storyboard.Begin(window);
        WindowHelper.SetVisibility(window, true);
        WindowHelper.SetTopmost(window);
    }

    public void CloseAnimation(MicaWindow window, MonitorInfo? selectedMonitor = null)
    {
        if (window.Triggers[0] is not EventTrigger eventTriggers)
        {
            Logger.Error("CloseAnimation: EventTriggers is null.");
            return;
        }
        if (eventTriggers.Actions[0] is not BeginStoryboard beginStoryboard)
        {
            Logger.Error("CloseAnimation: BeginStoryboard is null.");
            return;
        }
        var storyboard = beginStoryboard.Storyboard;

        DoubleAnimation moveAnimation = (DoubleAnimation)storyboard.Children[0];
        var monitor = selectedMonitor != null ? selectedMonitor.Value : getSelectedMonitor();
        var workArea = monitor.workArea;
        Rect windowRect = WindowHelper.GetPlacement(window);

        // Use the window's actual current position as the animation start
        moveAnimation.From = windowRect.Top;

        if (SettingsManager.Current.FlyoutAnimationSpeed != 0)
        {
            // Determine slide direction
            bool isTopHalf = windowRect.Top + windowRect.Height / 2 < workArea.Top + workArea.Height / 2;
            moveAnimation.To = windowRect.Top + (isTopHalf ? -20 : 20);
        }

        moveAnimation.From *= 96.0 / monitor.dpiY;
        if (moveAnimation.To != null)
            moveAnimation.To *= 96.0 / monitor.dpiY;

        int msDuration = getDuration();

        DoubleAnimation opacityAnimation = (DoubleAnimation)storyboard.Children[1];
        opacityAnimation.From = 1;
        if (SettingsManager.Current.FlyoutAnimationSpeed != 0) opacityAnimation.To = 0;
        opacityAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        if (SettingsManager.Current.FlyoutAnimationEasingStyle == 0) moveAnimation.EasingFunction = opacityAnimation.EasingFunction = null;
        else moveAnimation.EasingFunction = opacityAnimation.EasingFunction = getEasingStyle(false);
        moveAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        storyboard.Begin(window);
    }

    public void UpdateTaskbar()
    {
        var activeSession = GetActiveMediaSession();
        if (!mediaManager.IsStarted || activeSession == null)
        {
            taskbarWindow?.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            UpdateTaskbarPlaybackProgress();
            return;
        }

        var songInfo = TryGetMediaProperties(activeSession.ControlSession);
        if (songInfo == null)
            return;

        var playbackInfo = activeSession.ControlSession.GetPlaybackInfo();
        var thumbnail = BitmapHelper.GetThumbnail(songInfo.Thumbnail);
        var mediaPlayerIcon = MediaPlayerData.GetAndCacheMediaPlayerData(activeSession.Id).Item2;
        BitmapHelper.GetDominantColors(1);
        taskbarWindow?.UpdateUi(songInfo.Title, songInfo.Artist, thumbnail, playbackInfo.PlaybackStatus, playbackInfo.Controls, mediaPlayerIcon);
        UpdateTaskbarPlaybackProgress(activeSession);
    }

    private void UpdateTaskbarPlaybackProgress(MediaSession? mediaSession = null)
    {
        var session = mediaSession ?? GetActiveMediaSession();
        if (session?.ControlSession == null)
        {
            taskbarWindow?.UpdatePlaybackProgress(TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.Now, false);
            return;
        }

        var timeline = session.ControlSession.GetTimelineProperties();
        if (timeline == null)
        {
            taskbarWindow?.UpdatePlaybackProgress(TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.Now, false);
            return;
        }

        TimeSpan duration = timeline.MaxSeekTime > timeline.StartTime
            ? timeline.MaxSeekTime - timeline.StartTime
            : timeline.EndTime - timeline.StartTime;
        TimeSpan position = timeline.Position - timeline.StartTime;
        var playbackInfo = session.ControlSession.GetPlaybackInfo();

        taskbarWindow?.UpdatePlaybackProgress(
            position,
            duration,
            timeline.LastUpdatedTime,
            playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
    }

    public void reportBug(object? sender, EventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://github.com/unchihugo/FluentFlyout/issues/new/choose",
            UseShellExecute = true
        });
    }

    private void openRepository(object? sender, EventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://github.com/unchihugo/FluentFlyout",
            UseShellExecute = true
        });
    }

    public void openLogsFolder(object? sender, EventArgs e)
    {
        try
        {
            Process.Start("explorer.exe", FileSystemHelper.GetLogsPath());
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open logs folder");
        }
    }

    private void pauseOtherMediaSessionsIfNeeded(MediaSession mediaSession)
    {
        if (
            SettingsManager.Current.PauseOtherSessionsEnabled
            && mediaSession.ControlSession.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
            )
        {
            PauseOtherSessions(mediaSession);
        }
    }

    private void CurrentSession_OnPlaybackStateChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionPlaybackInfo? playbackInfo = null)
    {
#if DEBUG
        Logger.Debug("Playback state changed: " + mediaSession.Id + " " + mediaSession.ControlSession.GetPlaybackInfo().PlaybackStatus);
#endif     
        pauseOtherMediaSessionsIfNeeded(mediaSession);

        var focusedSession = GetActiveMediaSession();
        if (focusedSession == null)
        {
            taskbarWindow?.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            UpdateTaskbarPlaybackProgress();
            return;
        }

        var tbSongInfo = TryGetMediaProperties(focusedSession.ControlSession);
        if (tbSongInfo != null)
        {
            var tbThumbnail = BitmapHelper.GetThumbnail(tbSongInfo.Thumbnail);
            var mediaPlayerIcon = MediaPlayerData.GetAndCacheMediaPlayerData(focusedSession.Id).Item2;
            BitmapHelper.GetDominantColors(1);
            var tbPlayback = focusedSession.ControlSession.GetPlaybackInfo();

            taskbarWindow?.UpdateUi(tbSongInfo.Title, tbSongInfo.Artist, tbThumbnail, tbPlayback?.PlaybackStatus, tbPlayback?.Controls, mediaPlayerIcon);
        }

        UpdateTaskbarPlaybackProgress(focusedSession);

        if (IsVisible)
        {
            UpdateUI(focusedSession);
            HandlePlayBackState(playbackInfo?.PlaybackStatus);
        }
    }

    // for determining whether MediaPropertyChanged has no changes
    private string previousMediaProperty = "";
    private int previousMediaPropertyThumbnail = 0;
    private void MediaManager_OnAnyMediaPropertyChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionMediaProperties mediaProperties)
    {
        // sometimes mediaSession.ControlSession can be null
        if (mediaSession.ControlSession == null)
            return;

#if DEBUG
        Logger.Debug("Media property changed: " + mediaProperties.Title + " " + mediaSession.ControlSession.GetPlaybackInfo().PlaybackStatus);
#endif
        var currentActiveSession = GetActiveMediaSession();
        if (currentActiveSession == null)
        {
            taskbarWindow?.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            UpdateTaskbarPlaybackProgress();
            return;
        }

        var songInfo = TryGetMediaProperties(currentActiveSession.ControlSession);
        if (songInfo == null)
            return;

        var playbackInfo = currentActiveSession.ControlSession.GetPlaybackInfo();

        string check = songInfo.Title + songInfo.Artist + playbackInfo.PlaybackStatus;
        int checkThumbnail = BitmapHelper.GetStableThumbnailHash(songInfo.Thumbnail);
        bool onlyThumbnailChanged = false;
        if (previousMediaProperty == check)
        {
            onlyThumbnailChanged = true;
            if (previousMediaPropertyThumbnail == checkThumbnail)
                return; // prevent multiple calls for the same song info
        }

        previousMediaProperty = check;
        previousMediaPropertyThumbnail = checkThumbnail;

        var thumbnail = BitmapHelper.GetThumbnail(songInfo.Thumbnail);
        var mediaPlayerIcon = MediaPlayerData.GetAndCacheMediaPlayerData(currentActiveSession.Id).Item2;
        BitmapHelper.GetDominantColors(1);

        taskbarWindow?.UpdateUi(songInfo.Title, songInfo.Artist, thumbnail, playbackInfo.PlaybackStatus, playbackInfo.Controls, mediaPlayerIcon);
        UpdateTaskbarPlaybackProgress(currentActiveSession);

        pauseOtherMediaSessionsIfNeeded(mediaSession);

        if (SettingsManager.Current.NextUpEnabled && !FullscreenDetector.IsFullscreenApplicationRunning()) // show NextUpWindow if enabled in settings
        {
            void createNewNextUpWindow()
            {
                Dispatcher.Invoke(() =>
                {
                    if (nextUpWindow == null && playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) // double-check within the Dispatcher to prevent race conditions
                    {
                        nextUpWindow = new NextUpWindow(songInfo.Title, songInfo.Artist, thumbnail);
                        currentTitle = songInfo.Title;
                        nextUpWindow.Closed += (s, e) => nextUpWindow = null; // set nextUpWindow to null when closed
                    }
                });
            }

            if (nextUpWindow == null && IsVisible == false && songInfo.Thumbnail != null && currentTitle != songInfo.Title)
            {
                createNewNextUpWindow();
            }
            else if (nextUpWindow != null && !onlyThumbnailChanged)
            {
                Dispatcher.Invoke(() =>
                {
                    if (nextUpWindow != null)
                    {
                        WindowHelper.SetVisibility(nextUpWindow, false); // prevents rare flickering during rapid closing
                        nextUpWindow.Close(); // must be cleared by the Closed event
                    }
                });
                createNewNextUpWindow();
            }
            else if (nextUpWindow != null && songInfo.Thumbnail != null)
            {
                Dispatcher.Invoke(() =>
                {
                    nextUpWindow?.UpdateThumbnail(thumbnail);
                });
            }
        }

        if (IsVisible)
        {
            var focusedSession = GetActiveMediaSession();
            if (focusedSession != null)
            {
                HandlePlayBackState(focusedSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus);
                UpdateUI(focusedSession);
            }
        }
    }

    private void MediaManager_OnAnyTimelinePropertyChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionTimelineProperties timelineProperties)
    {
        if (GetActiveMediaSession() is not { } session || session.Id != mediaSession.Id) return;

        UpdateTaskbarPlaybackProgress(session);

        if (_seekBarEnabled)
        {
            Dispatcher.Invoke(() =>
            {
                if (Visibility != Visibility.Visible || _isHiding || _isDragging) return;

                _lastSelfUpdateTimestamp = DateTime.Now;
                UpdateSeekbarCurrentDuration(session.ControlSession.GetTimelineProperties().Position);
                HandlePlayBackState(session.ControlSession.GetPlaybackInfo().PlaybackStatus);
            });
        }
    }

    private void MediaManager_OnAnySessionClosed(MediaSession mediaSession)
    {
#if DEBUG
        Logger.Debug("Session closed: " + (mediaSession.Id).ToString());
#endif
        if (!string.IsNullOrEmpty(SettingsManager.Current.PinnedSessionId)
            && SettingsManager.Current.PinnedSessionId == mediaSession.Id)
        {
            SettingsManager.Current.PinnedSessionId = string.Empty;
        }
        UpdateTaskbar();
    }

    private static IntPtr SetHook(LowLevelKeyboardProc proc) // set the keyboard hook
    {
        using Process curProcess = Process.GetCurrentProcess();
        using ProcessModule? curModule = curProcess.MainModule;
        if (curModule == null)
        {
            Logger.Warn("Failed to set keyboard hook - FluentFlyout will now rely on WndProc only");
            return IntPtr.Zero;
        }
        return SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == WM_KEYDOWN || wParam == WM_KEYUP || wParam == WM_SYSKEYDOWN || wParam == WM_SYSKEYUP))
        {
            int vkCode = Marshal.ReadInt32(lParam);
            bool isKeyDown = wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN;
            bool isKeyUp = wParam == WM_KEYUP || wParam == WM_SYSKEYUP;

            if (vkCode == VK_V)
            {
                if (isKeyUp)
                {
                    _volumeShortcutKeyDown = false;
                }
                else if (isKeyDown && !_volumeShortcutKeyDown)
                {
                    _volumeShortcutKeyDown = true;

                    if (SettingsManager.Current.VolumeFlyoutShortcutEnabled
                        && (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                        && (GetAsyncKeyState(VK_MENU) & 0x8000) != 0)
                    {
                        var activeSession = GetActiveMediaSession();
                        if (activeSession == null) ShowVolumeFlyout();
                        else ShowMediaFlyout(withVolume: true);
                    }
                }
            }

            // Don't check media/volume: WndProc() already handles media and volume keys, so it's redundant and can cause triggers even on rebound keys.

            if (SettingsManager.Current.LockKeysEnabled
                && !FullscreenDetector.IsFullscreenApplicationRunning()
                && isKeyUp)
            {
                if (vkCode == 0x14 && SettingsManager.Current.LockKeysCapsEnabled) // Caps Lock
                {
                    ShowLockFlyoutAfterHook(FindResource("LockWindow_CapsLock").ToString(), Keyboard.IsKeyToggled(Key.CapsLock));
                }
                else if (vkCode == 0x90 && SettingsManager.Current.LockKeysNumEnabled) // Num Lock
                {
                    ShowLockFlyoutAfterHook(FindResource("LockWindow_NumLock").ToString(), Keyboard.IsKeyToggled(Key.NumLock));
                }
                else if (vkCode == 0x91 && SettingsManager.Current.LockKeysScrollEnabled) // Scroll Lock
                {
                    ShowLockFlyoutAfterHook(FindResource("LockWindow_ScrollLock").ToString(), Keyboard.IsKeyToggled(Key.Scroll));
                }
                else if (vkCode == 0x2D && SettingsManager.Current.LockKeysInsertEnabled) // Insert
                {
                    ShowLockFlyoutAfterHook("Insert", Keyboard.IsKeyToggled(Key.Insert));
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    // Windows holds the key until the hook returns, and it can call the hook while WPF waits inside
    // its pen and touch code. Creating a window then makes that code throw, so the Lock Keys window
    // is created and shown after the hook returns. See App.OnDispatcherUnhandledException.
    private void ShowLockFlyoutAfterHook(string? key, bool isOn) =>
        Dispatcher.BeginInvoke(() =>
        {
            lockWindow ??= new LockWindow();
            lockWindow.ShowLockFlyout(key, isOn);
        });

    // show the media flyout with debounce
    private bool TryShowMediaFlyoutDebounced()
    {
        long currentTime = Environment.TickCount64;
        // debounce to prevent hangs with rapid key presses
        if ((currentTime - _lastFlyoutTime) < 500) // 500ms debounce time
        {
            return false;
        }
        _lastFlyoutTime = currentTime;
        ShowMediaFlyout();
        return true;
    }

    private void ShowVolumeFlyout()
    {
        if (!SettingsManager.Current.VolumeControlEnabled)
            return;

        volumeMixerWindow?.ViewModel.SyncMasterFromDevice();
        volumeMixerWindow?.ShowFlyout();
    }

    /// <summary>
    /// Shows the media flyout.
    /// </summary>
    /// <param name="withVolume">
    /// Also shows the volume flyout, and hides it again when this call hides the media flyout.
    /// Passed by the manual triggers (tray icon, taskbar widget) so the two stay in sync;
    /// the media and volume key handlers already show both on their own.
    /// </param>
    public async void ShowMediaFlyout(bool toggleMode = false, bool forceShow = false, bool withVolume = false)
    {
        var activeSession = GetActiveMediaSession();
        if (activeSession == null ||
            (!forceShow && !SettingsManager.Current.MediaFlyoutEnabled) ||
            FullscreenDetector.IsFullscreenApplicationRunning())
            return;

        bool showVolumeTogether = withVolume && SettingsManager.Current.VolumeControlEnabled;

        // If in toggle mode and flyout is visible, close it
        if (toggleMode && Visibility == Visibility.Visible && !_isHiding)
        {
            if (showVolumeTogether)
                volumeMixerWindow?.HideFlyout(); // start both close animations back to back

            CloseAnimation(this);
            _isHiding = true;
            cts.Cancel();
            await Task.Delay(getDuration());
            if (_isHiding)
            {
                Hide();
                if (_seekBarEnabled)
                    HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused);
            }
            return;
        }

        UpdateUI(activeSession);
        if (_seekBarEnabled)
            HandlePlayBackState(activeSession.ControlSession.GetPlaybackInfo().PlaybackStatus);

        if (nextUpWindow != null) // close NextUpWindow if it's open
        {
            nextUpWindow.Close();
            nextUpWindow = null;
        }

        if (_isHiding == true)
        {
            _isHiding = false;
            OpenAnimation(this, reserveNativeVolumeOsdSpace: true);
            if (volumeMixerWindow != null && volumeMixerWindow.IsVisible && SettingsManager.Current.VolumeControlAboveMediaFlyout)
            {
                UpdatePositionFromSettings();
            }
        }
        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Visibility = Visibility.Visible;
        WindowHelper.SetTopmost(this);

        if (showVolumeTogether)
            ShowVolumeFlyout(); // the media flyout is already on screen: both appear together

        await RunFlyoutAutoHideLoopAsync(token);
    }

    private async Task RunFlyoutAutoHideLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(100, token); // check if mouse is over every 100ms

                if (_isDraggingFlyout)
                {
                    continue;
                }

                bool mouseOverMedia = WindowHelper.IsMouseOverWindow(this);
                bool mouseOverVolume = SettingsManager.Current.VolumeControlAboveMediaFlyout
                    && SettingsManager.Current.VolumeControlEnabled
                    && volumeMixerWindow != null
                    && volumeMixerWindow.IsVisible
                    && WindowHelper.IsMouseOverWindow(volumeMixerWindow); // sync with VolumeMixerWindow

                if (!mouseOverMedia && !mouseOverVolume && !SettingsManager.Current.MediaFlyoutAlwaysDisplay)
                {
                    await Task.Delay(SettingsManager.Current.Duration, token);

                    if (_isDraggingFlyout)
                    {
                        continue;
                    }

                    mouseOverMedia = WindowHelper.IsMouseOverWindow(this);
                    mouseOverVolume = SettingsManager.Current.VolumeControlAboveMediaFlyout
                        && SettingsManager.Current.VolumeControlEnabled
                        && volumeMixerWindow != null
                        && volumeMixerWindow.IsVisible
                        && WindowHelper.IsMouseOverWindow(volumeMixerWindow);

                    if (!mouseOverMedia && !mouseOverVolume)
                    {
                        CloseAnimation(this);
                        _isHiding = true;
                        await Task.Delay(getDuration());
                        if (_isHiding == false) return;
                        Hide();
                        if (_seekBarEnabled)
                            HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused);
                        break;
                    }
                }
            }
        }
        catch (TaskCanceledException)
        {
            // task was canceled, do nothing
        }
    }

    private void RestartFlyoutAutoHide()
    {
        if (Visibility != Visibility.Visible || _isHiding)
        {
            return;
        }

        cts.Cancel();
        cts = new CancellationTokenSource();
        var token = cts.Token;
        _ = RunFlyoutAutoHideLoopAsync(token);
    }

    private void UpdateMediaFlyoutCloseButtonVisibility()
    {
        MediaFlyoutCloseButton.Visibility = SettingsManager.Current.MediaFlyoutAlwaysDisplay && !SettingsManager.Current.CompactLayout ? Visibility.Visible : Visibility.Collapsed;
        ControlClose.Visibility = SettingsManager.Current.MediaFlyoutAlwaysDisplay && SettingsManager.Current.CompactLayout ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateUI(MediaSession mediaSession)
    {
        if (_layout != SettingsManager.Current.CompactLayout ||
            _shuffleEnabled != SettingsManager.Current.ShuffleEnabled ||
            _repeatEnabled != SettingsManager.Current.RepeatEnabled ||
            _playerInfoEnabled != SettingsManager.Current.PlayerInfoEnabled ||
            _centerTitleArtist != SettingsManager.Current.CenterTitleArtist ||
            _seekBarEnabled != SettingsManager.Current.SeekbarEnabled ||
            _alwaysDisplay != SettingsManager.Current.MediaFlyoutAlwaysDisplay ||
            _showDragHandle != SettingsManager.Current.MediaFlyoutShowDragHandle)
            UpdateUILayout();

        // sometimes mediaSession.ControlSession can be null
        if (mediaSession.ControlSession == null)
            return;

        var controlSession = mediaSession.ControlSession;

        Dispatcher.Invoke(() =>
        {
            UpdateMediaFlyoutCloseButtonVisibility();
            this.EnableBackdrop(); // ensures the backdrop is enabled as sometimes it gets disabled

            if (mediaSession == null)
            {
                SongTitle.Text = "No media playing";
                SongArtist.Text = string.Empty;
                _songCover.Source = null;
                SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Stop16;
                ControlPlayPause.IsEnabled = false;
                ControlPlayPause.Opacity = 0.35;
                ControlBack.IsEnabled = ControlForward.IsEnabled = false;
                ControlBack.Opacity = ControlForward.Opacity = 0.35;
                SongInfoStackPanel.ToolTip = string.Empty;
                return;
            }

            var mediaProperties = controlSession.GetPlaybackInfo();
            if (mediaProperties != null)
            {
                if (mediaProperties.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Pause16;
                }
                else
                {
                    SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Play16;
                }

                ControlPlayPause.IsEnabled = mediaProperties.Controls.IsPlayEnabled || mediaProperties.Controls.IsPauseEnabled;

                ControlPlayPause.Opacity = ControlPlayPause.IsEnabled ? 1 : 0.35;

                ControlBack.IsEnabled = ControlForward.IsEnabled = mediaProperties.Controls.IsNextEnabled;
                ControlBack.Opacity = ControlForward.Opacity = mediaProperties.Controls.IsNextEnabled ? 1 : 0.35;

                if (SettingsManager.Current.RepeatEnabled && !SettingsManager.Current.CompactLayout)
                {
                    ControlRepeat.Visibility = Visibility.Visible;
                    ControlRepeat.IsEnabled = mediaProperties.Controls.IsRepeatEnabled;
                    ControlRepeat.Opacity = mediaProperties.Controls.IsRepeatEnabled ? 1 : 0.35;
                    if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.List)
                    {
                        SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAll24;
                        SymbolRepeat.Opacity = 1;
                    }
                    else if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track)
                    {
                        SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeat124;
                        SymbolRepeat.Opacity = 1;
                    }
                    else if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.None)
                    {
                        SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAllOff24;
                        SymbolRepeat.Opacity = 0.5;
                    }
                }
                else ControlRepeat.Visibility = Visibility.Collapsed;


                if (SettingsManager.Current.ShuffleEnabled && !SettingsManager.Current.CompactLayout)
                {
                    ControlShuffle.Visibility = Visibility.Visible;
                    ControlShuffle.IsEnabled = mediaProperties.Controls.IsShuffleEnabled;
                    ControlShuffle.Opacity = mediaProperties.Controls.IsShuffleEnabled ? 1 : 0.35;
                    if (mediaProperties.IsShuffleActive == true)
                    {
                        SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffle24;
                        SymbolShuffle.Opacity = 1;
                    }
                    else
                    {
                        SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffleOff24;
                        SymbolShuffle.Opacity = 0.5;
                    }
                }
                else ControlShuffle.Visibility = Visibility.Collapsed;


                if (SettingsManager.Current.PlayerInfoEnabled && !SettingsManager.Current.CompactLayout)
                {
                    MediaIdButton.Visibility = Visibility.Visible;
                    (string title, ImageSource? Icon) = MediaPlayerData.GetAndCacheMediaPlayerData(mediaSession.Id);
                    MediaId.Text = title;
                    if (Icon != null)
                    {
                        MediaIdIcon.Source = Icon;
                        MediaIdIcon.Visibility = Visibility.Visible;
                    }
                    else
                    {
                        MediaIdIcon.Visibility = Visibility.Collapsed;
                    }
                }
                else MediaIdButton.Visibility = Visibility.Collapsed;

                // background blurred image visibility setting
                BackgroundImageStyle1.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 1 ? Visibility.Visible : Visibility.Collapsed;
                BackgroundImageStyle2.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 2 ? Visibility.Visible : Visibility.Collapsed;
                BackgroundImageStyle3.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 3 ? Visibility.Visible : Visibility.Collapsed;

                // color play/pause button
                if (BitmapHelper.SavedDominantColors.Count > 0)
                {
                    SolidColorBrush brush = BitmapHelper.SavedDominantColors.First();
                    ControlPlayPause.Background = brush;
                }

                // acrylic effect setting
                if (SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled != _acrylicEnabled)
                {
                    _acrylicEnabled = SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled;
                    ToggleBlur(); // called enabled but it actually toggles based on the setting
                }
            }

            var songInfo = TryGetMediaProperties(controlSession);
            if (songInfo == null)
                return;

            if (songInfo != null)
            {
                SongTitle.Text = songInfo.Title;
                SongArtist.Text = songInfo.Artist;
                var image = BitmapHelper.GetThumbnail(songInfo.Thumbnail);
                _songCover.Source = image;

                // set tooltip
                SongInfoStackPanel.ToolTip = string.Empty;
                SongInfoStackPanel.ToolTip += !String.IsNullOrEmpty(songInfo.Title) ? songInfo.Title : string.Empty;
                SongInfoStackPanel.ToolTip += !String.IsNullOrEmpty(songInfo.Artist) ? "\n\n" + songInfo.Artist : string.Empty;

                // background blurred image
                if (SettingsManager.Current.MediaFlyoutBackgroundBlur != 0)
                {
                    // make image 1:1 aspect ratio so gradient masks work for non-square images
                    var croppedImage = BitmapHelper.CropToSquare(image);

                    switch (SettingsManager.Current.MediaFlyoutBackgroundBlur)
                    {
                        case 1:
                            BackgroundImageStyle1.Source = croppedImage;
                            break;
                        case 2:
                            BackgroundImageStyle2.Source = croppedImage;
                            break;
                        case 3:
                            BackgroundImageStyle3.Source = croppedImage;
                            break;
                    }
                }

                SongImagePlaceholder.Visibility = SongImage.ImageSource == null ? Visibility.Visible : Visibility.Collapsed;

                if (_seekBarEnabled)
                {
                    var timeline = controlSession.GetTimelineProperties();

                    // State tracking
                    bool mediaSessionSupportsSeekbar = timeline.MaxSeekTime.TotalSeconds >= 1.0; // Heuristics

                    if (_mediaSessionSupportsSeekbar != mediaSessionSupportsSeekbar)
                    {
                        _mediaSessionSupportsSeekbar = mediaSessionSupportsSeekbar;
                        UpdateUILayout();
                        // Force refly
                        _isHiding = true;
                        ShowMediaFlyout();
                    }

                    if (mediaSessionSupportsSeekbar)
                    {
                        Seekbar.Maximum = timeline.MaxSeekTime.TotalSeconds;
                        SeekbarMaxDuration.Text = timeline.MaxSeekTime.ToString(timeline.MaxSeekTime.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
                    }
                }
            }
        });
    }

    private void UpdateUILayout() // update the layout based on the settings
    {
        Dispatcher.Invoke(() =>
        {
            int extraWidth = SettingsManager.Current.RepeatEnabled ? 36 : 0;
            extraWidth += SettingsManager.Current.ShuffleEnabled ? 36 : 0;
            extraWidth += SettingsManager.Current.PlayerInfoEnabled ? 90 : 0;
            // keep minimum width at 72 even if all extra features are disabled to prevent the widget from being too small
            extraWidth = Math.Max(extraWidth, 72);

            int extraHeight = SettingsManager.Current.SeekbarEnabled && _mediaSessionSupportsSeekbar ? 36 : 0;

            if (SettingsManager.Current.CompactLayout) // compact layout
            {
                Height = 60 + extraHeight;
                Width = SettingsManager.Current.MediaFlyoutShowDragHandle ? 428 : 400;
                MediaFlyoutTopRightPanel.Margin = new Thickness(0, 16, 8, 0);
                BodyStackPanel.Orientation = Orientation.Horizontal;
                BodyStackPanel.Width = 300;
                ControlsStackPanelContainer.Margin = new Thickness(2, 0, 0, 0);
                ControlsStackPanelContainer.Width = 104;
                ControlsStackPanelContainer.HorizontalAlignment = HorizontalAlignment.Left;
                ControlsStackPanel.HorizontalAlignment = HorizontalAlignment.Left;
                MediaIdButton.Visibility = Visibility.Collapsed;
                SongImageBorder.Margin = new Thickness(0);
                SongImageBorder.Height = 36;
                SongInfoStackPanel.Margin = new Thickness(8, 0, 0, 0);
                SongInfoStackPanel.Width = 182;
                if (SettingsManager.Current.MediaFlyoutAlwaysDisplay)
                {
                    SongInfoStackPanel.Width -= 36;
                    ControlsStackPanelContainer.Width += 44;
                }
            }
            else // normal layout
            {
                MediaFlyoutTopRightPanel.Margin = new Thickness(0, 8, 8, 0);
                bool centerControlsWithSongInfo = SettingsManager.Current.CenterTitleArtist && !SettingsManager.Current.PlayerInfoEnabled;
                Height = 112 + extraHeight;
                Width = 310 - 72 + extraWidth;
                BodyStackPanel.Orientation = Orientation.Vertical;
                BodyStackPanel.Width = 194 - 72 + extraWidth;
                ControlsStackPanelContainer.Margin = new Thickness(8, 8, 0, 0);
                ControlsStackPanelContainer.Width = double.NaN;
                ControlsStackPanelContainer.HorizontalAlignment = HorizontalAlignment.Stretch;
                ControlsStackPanel.HorizontalAlignment = centerControlsWithSongInfo ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                MediaIdButton.Visibility = Visibility.Visible;
                SongImageBorder.Margin = new Thickness(6);
                SongImageBorder.Height = 82;
                SongInfoStackPanel.Margin = new Thickness(8, 0, 0, 0);
                SongInfoStackPanel.Width = 182 - 72 + extraWidth;
            }

            var alignment = SettingsManager.Current.CenterTitleArtist ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            SongTitle.HorizontalAlignment = alignment;
            SongArtist.HorizontalAlignment = alignment;

            SeekbarWrapper.Visibility = SettingsManager.Current.SeekbarEnabled ? Visibility.Visible : Visibility.Collapsed;
            MediaFlyoutDragHandle.Visibility = SettingsManager.Current.MediaFlyoutShowDragHandle ? Visibility.Visible : Visibility.Collapsed;
            UpdateMediaFlyoutCloseButtonVisibility();
            UpdateLayout();

            if (IsVisible)
            {
                UpdatePositionFromSettings();
            }
        });

        _layout = SettingsManager.Current.CompactLayout;
        _repeatEnabled = SettingsManager.Current.RepeatEnabled;
        _shuffleEnabled = SettingsManager.Current.ShuffleEnabled;
        _playerInfoEnabled = SettingsManager.Current.PlayerInfoEnabled;
        _centerTitleArtist = SettingsManager.Current.CenterTitleArtist;
        _seekBarEnabled = SettingsManager.Current.SeekbarEnabled;
        _alwaysDisplay = SettingsManager.Current.MediaFlyoutAlwaysDisplay;
        _showDragHandle = SettingsManager.Current.MediaFlyoutShowDragHandle;
    }

    public void UpdateMediaFlyoutLayout()
    {
        Dispatcher.Invoke(UpdateUILayout);
    }

    public void UpdateMediaFlyoutDragHandleVisibility()
    {
        UpdateMediaFlyoutLayout();
    }

    private async void MediaIdButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SettingsManager.Current.PlayerInfoEnabled || SettingsManager.Current.CompactLayout) return;
        e.Handled = true;

        if (e.OriginalSource is ToggleButton dropdownButton)
        {
            ShowSessionSwitcherMenu();
            return;
        }

        _ = TryOpenMediaPlayerAsync();
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        _ = TrySkipPreviousAsync();
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        _ = TryTogglePlayPauseAsync();
    }

    private async void Forward_Click(object sender, RoutedEventArgs e)
    {
        _ = TrySkipNextAsync();
    }

    private async void Repeat_Click(object sender, RoutedEventArgs e)
    {
        var activeSession = GetActiveMediaSession();
        if (activeSession == null) return;

        if (activeSession.ControlSession.GetPlaybackInfo().AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.None)
        {
            SymbolRepeat.Dispatcher.Invoke(() => SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAll24);
            await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.List);
        }
        else if (activeSession.ControlSession.GetPlaybackInfo().AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.List)
        {
            SymbolRepeat.Dispatcher.Invoke(() => SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeat124);
            await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.Track);
        }
        else if (activeSession.ControlSession.GetPlaybackInfo().AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track)
        {
            SymbolRepeat.Dispatcher.Invoke(() => SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAllOff24);
            await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.None);
        }
    }

    private async void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        var activeSession = GetActiveMediaSession();
        if (activeSession == null) return;

        if (activeSession.ControlSession.GetPlaybackInfo().IsShuffleActive == true)
        {
            SymbolShuffle.Dispatcher.Invoke(() => SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffleOff24);
            await activeSession.ControlSession.TryChangeShuffleActiveAsync(false);
        }
        else
        {
            SymbolShuffle.Dispatcher.Invoke(() => SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffle24);
            await activeSession.ControlSession.TryChangeShuffleActiveAsync(true);
        }
    }

    private void Seekbar_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging) return;
        _isDragging = true;

        Slider slider = (Slider)sender;
        System.Windows.Point clickPosition = e.GetPosition(slider);
        double thumbWidth = slider.Template.FindName("Thumb", slider) is Thumb thumb ? thumb.ActualWidth : 0;
        double ratio = (clickPosition.X - thumbWidth / 2) / (slider.ActualWidth - thumbWidth);
        ratio = Math.Max(0, Math.Min(1, ratio));
        double targetSeconds = ratio * slider.Maximum;
        // Bug: if the position is 0, then it will cause the position to not change when changing playback position
        if (targetSeconds == 0) targetSeconds = 1;
        Dispatcher.Invoke(() =>
        {
            Seekbar.Value = TimeSpan.FromSeconds(targetSeconds).TotalSeconds;
        });
    }

    private async void Seekbar_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (GetActiveMediaSession() is { } session)
        {
            var seekPosition = TimeSpan.FromSeconds(Seekbar.Value);
            if (seekPosition == TimeSpan.Zero) seekPosition = TimeSpan.FromSeconds(1);
            await session.ControlSession.TryChangePlaybackPositionAsync(seekPosition.Ticks);
        }
        _isDragging = false;
    }

    private void Seekbar_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isDragging) return;
        var timespan = TimeSpan.FromSeconds(e.NewValue);
        Dispatcher.Invoke(() =>
        {
            SeekbarCurrentDuration.Text = timespan.ToString(timespan.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
        });
    }

    private void SeekbarUpdateUi(object? sender)
    {
        if (DateTime.Now.Subtract(_lastSelfUpdateTimestamp).TotalSeconds < 1) return;

        if (!_seekBarEnabled || Visibility != Visibility.Visible || _isDragging) return;
        if (GetActiveMediaSession() is not { } session) return;

        var timeline = session.ControlSession.GetTimelineProperties();
        var pos = timeline.Position + (DateTime.Now - timeline.LastUpdatedTime.DateTime);
        if (pos > timeline.EndTime)
        {
            HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            return;
        }

        UpdateSeekbarCurrentDuration(pos);
    }

    private void UpdateSeekbarCurrentDuration(TimeSpan pos)
    {
        Dispatcher.Invoke(() =>
        {
            Seekbar.Value = pos.TotalSeconds;
            SeekbarCurrentDuration.Text = pos.ToString(pos.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
        });
    }

    private void HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus? status)
    {
        if (status == null) return;
        if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            if (_isActive) return;
            _isActive = true;
            _positionTimer.Change(0, _seekbarUpdateInterval);
        }
        else
        {
            if (!_isActive) return;
            _isActive = false;
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void CleanupResources()
    {
        // try saving settings before exiting if window is still open
        // disabled because it caused too many issues (race conditions, shutdown exceptions), could look into another time
        //try
        //{
        //    SettingsManager.SaveSettings();
        //    Logger.Info("Settings saved successfully on cleanup");
        //}
        //catch (Exception ex)
        //{
        //    Logger.Error(ex, "Error while saving settings on cleanup");
        //}

        // should be handled automatically on app exit but just in case
        try
        {
            _isCleaningUp = true;
            _displayRefreshTimer.Stop();
            _displayRefreshTimer.Tick -= DisplayRefreshTimer_Tick;

            // unsubscribe from events
            mediaManager.OnAnyMediaPropertyChanged -= MediaManager_OnAnyMediaPropertyChanged;
            mediaManager.OnAnyPlaybackStateChanged -= CurrentSession_OnPlaybackStateChanged;
            mediaManager.OnAnyTimelinePropertyChanged -= MediaManager_OnAnyTimelinePropertyChanged;
            mediaManager.OnAnySessionClosed -= MediaManager_OnAnySessionClosed;

            DisposeHeadsetControls();

            // dispose managed resources
            _positionTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _positionTimer?.Dispose();
            cts?.Cancel();
            cts?.Dispose();

            TaskbarVisualizerControl.DisposeVisualizer();

            // unhook hooks
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            DeregisterShellHookWindow(new WindowInteropHelper(this).Handle);

            // clean up other resources
            if (lockWindow?.IsLoaded == true)
                lockWindow.Close();

            if (nextUpWindow?.IsLoaded == true)
                nextUpWindow.Close();

            if (taskbarWindow?.IsLoaded == true)
                taskbarWindow.Close();

            if (volumeMixerWindow?.IsLoaded == true)
                volumeMixerWindow.Close();

            // restore native volume OSD
            VolumeMixerWindow.ShowVolumeOsd();

            // dispose mutex
            singleton?.Dispose();

            // flush and close NLog
            NLog.LogManager.Shutdown();
        }
        catch (ObjectDisposedException)
        {
            // harmless shutdown exceptions
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            CleanupResources();
        }
        finally
        {
            base.OnClosed(e);
        }
    }

    private void MicaWindow_MouseEnter(object sender, MouseEventArgs e) // keep the flyout open when mouse is over
    {
        ShowMediaFlyout();
    }

    private void NotifyIconQuit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CleanupResources();
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private async Task<bool> WaitForExplorerReadyAsync(int timeoutMs = 60000)
    {
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero &&
                GetWindowRect(taskbar, out NativeMethods.RECT rect) &&
                rect.Right > rect.Left &&
                rect.Bottom > rect.Top)
            {
                return true; // taskbar exists and has geometry
            }

            await Task.Delay(200);
        }

        return false;
    }

    private void ScheduleDisplayEnvironmentRefresh(string reason)
    {
        if (_isCleaningUp)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ScheduleDisplayEnvironmentRefresh(reason));
            return;
        }

        _pendingDisplayRefreshReason = reason;
        _displayRefreshTimer.Stop();
        _displayRefreshTimer.Start();
        Logger.Debug($"Scheduled display environment refresh: {reason}");
    }

    private void DisplayRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _displayRefreshTimer.Stop();

        if (_displayRefreshInProgress || _isCleaningUp)
            return;

        _displayRefreshInProgress = true;
        try
        {
            RefreshDisplayEnvironment(_pendingDisplayRefreshReason);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to refresh windows after a display environment change");
        }
        finally
        {
            _displayRefreshInProgress = false;
        }
    }

    private void RefreshDisplayEnvironment(string reason)
    {
        var monitors = MonitorUtil.GetMonitors();
        if (monitors.Count == 0)
        {
            Logger.Warn($"Display environment refresh skipped because no monitors were found ({reason})");
            return;
        }

        Logger.Info($"Refreshing window DPI and placement after display change ({reason}); monitors={monitors.Count}");

        // Stop placement animations that were calculated for the previous work area.
        cts.Cancel();
        _isHiding = true;
        Hide();

        // Move the reusable main flyout to its current target monitor while hidden. This
        // makes WPF process the per-monitor DPI transition before the next animation.
        var targetMonitor = getSelectedMonitor();
        WindowHelper.SetPosition(this, targetMonitor.workArea.Left, targetMonitor.workArea.Top);
        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
        UpdateLayout();
        SyncMainFlyoutSizeToCurrentDpi(new WindowInteropHelper(this).Handle);

        // These windows retain an HWND for their lifetime. Recreate them so they cannot
        // keep DPI, work-area, taskbar-parent, or UI Automation state from the old topology.
        if (lockWindow != null)
        {
            lockWindow.Close();
            lockWindow = null;
        }

        if (nextUpWindow != null)
        {
            nextUpWindow.Close();
            nextUpWindow = null;
        }

        if (volumeMixerWindow != null)
        {
            volumeMixerWindow.Close();
            volumeMixerWindow = new VolumeMixerWindow();
        }

        RecreateTaskbarWindow();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // detect key presses from both keyboard hook and shell hook to show flyouts
        if (msg == WM_SHELLHOOK && wParam == HSHELL_APPCOMMAND)
        {
            int highWord = (int)(lParam >> 16);
            int cmd = highWord & 0x0FFF;
            int device = highWord & 0xF000;

            bool isMediaCommand = cmd switch
            {
                APPCOMMAND_MEDIA_PLAY_PAUSE => true,
                APPCOMMAND_MEDIA_NEXTTRACK => true,
                APPCOMMAND_MEDIA_PREVIOUSTRACK => true,
                APPCOMMAND_MEDIA_STOP => true,
                _ => false
            };

            bool isVolumeCommand = cmd switch
            {
                APPCOMMAND_VOLUME_MUTE => true,
                APPCOMMAND_VOLUME_DOWN => true,
                APPCOMMAND_VOLUME_UP => true,
                _ => false
            };

            if (!isMediaCommand && !isVolumeCommand)
                return 0;

            bool isKeyCommand = device == FAPPCOMMAND_KEY;
            bool isHeadsetCommand = device == FAPPCOMMAND_OEM;

            if (!isKeyCommand && !isHeadsetCommand)
                return 0;

            bool result = false;

            if (isMediaCommand || isVolumeCommand)
            {
                if (isMediaCommand || (!SettingsManager.Current.MediaFlyoutVolumeKeysExcluded && isVolumeCommand))
                    result = TryShowMediaFlyoutDebounced();

                ShowVolumeFlyout();
            }

            if (!result && !isVolumeCommand)
            {
                return 0;
            }

            handled = true;
        }
        else if (msg == WM_TASKBARCREATED)
        {
            Logger.Warn("Explorer restart detected (TaskbarCreated)");

            ExplorerRestarting = true;

            // Defer recovery, do NOT touch tray/taskbar immediately
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    // Wait for Explorer to actually stabilize
                    if (await WaitForExplorerReadyAsync())
                    {
                        ExplorerRestarting = false;
                        Logger.Info("Explorer stabilized, resuming taskbar integration");

                        // Now it is safe to recreate tray icon
                        RecreateTrayIconSafely();
                    }
                    else
                    {
                        Logger.Warn("Explorer did not stabilize within timeout; keeping integration disabled");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Explorer recovery failed");
                }
            }, DispatcherPriority.Background);

            handled = true;
            return 0;
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            ScheduleDisplayEnvironmentRefresh("WM_DISPLAYCHANGE");
            return 0;
        }
        else if (msg == WM_DPICHANGED)
        {
            // Leave the message unhandled so WPF can update its internal DPI state,
            // then size the native HWND from the logical WPF dimensions exactly once.
            Dispatcher.BeginInvoke(() =>
            {
                InvalidateMeasure();
                InvalidateArrange();
                InvalidateVisual();
                UpdateLayout();
                SyncMainFlyoutSizeToCurrentDpi(hwnd);
            }, DispatcherPriority.Loaded);
            return 0;
        }
        else if (msg == WM_SETTINGCHANGE) // system settings changed
        {
            if (wParam.ToInt64() == SPI_SETWORKAREA)
            {
                ScheduleDisplayEnvironmentRefresh("WM_SETTINGCHANGE/SPI_SETWORKAREA");
                return 0;
            }

            string? changedSetting = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
            if (changedSetting == "SystemDockMode")
            {
                ScheduleDisplayEnvironmentRefresh($"WM_SETTINGCHANGE/{changedSetting}");
                return 0;
            }

            // check if the changed setting is related to theme or accent color
            if (changedSetting != "ImmersiveColorSet" && changedSetting != "WindowsThemeElement")
                return 0;

            Logger.Info($"System setting changed: {changedSetting}, from {msg}");

            try
            {
                // update theme for taskbar widget since it's independent from the main app theme
                ThemeManager.UpdateTaskbarWidget();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to apply theme changes to the taskbar widget");
            }
            return 0;
        }

        return 0;
    }

    private void SyncMainFlyoutSizeToCurrentDpi(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0)
            return;

        double dpiScale = dpi / 96.0;
        int pixelWidth = (int)Math.Ceiling(Width * dpiScale);
        int pixelHeight = (int)Math.Ceiling(Height * dpiScale);

        if (!SetWindowPos(
            hwnd,
            0,
            0,
            0,
            pixelWidth,
            pixelHeight,
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE))
        {
            Logger.Warn($"Failed to resize MainWindow for DPI; HWND=0x{hwnd.ToInt64():X}, DPI={dpi}, Size={pixelWidth}x{pixelHeight}, Win32Error={Marshal.GetLastWin32Error()}");
        }
    }

    private void RecreateTrayIconSafely()
    {
        try
        {
            nIcon.Visibility = Visibility.Collapsed;

            if (!SettingsManager.Current.NIconHide)
            {
                nIcon.Visibility = Visibility.Visible;
                nIcon.Register();
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to recreate tray icon safely");
        }
    }

    private async void MicaWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Hide();
        UpdateUILayout();
        ThemeManager.ApplySavedTheme();

        // add tray icon hook when taskbar resets
        try
        {
            HwndSource? source = PresentationSource.FromVisual(this) as HwndSource;
            if (source != null)
            {
                source.AddHook(WndProc);
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to initialize tray icon");
        }

        try
        {
            await LicenseManager.Instance.InitializeAsync();

            // Sync license status from LicenseManager to SettingsManager
            SettingsManager.Current.IsPremiumUnlocked = LicenseManager.Instance.IsPremiumUnlocked;
            SettingsManager.Current.IsStoreVersion = LicenseManager.Instance.IsStoreVersion;
            SettingsManager.SaveSettings();

            Logger.Info($"License synced on startup - Store: {SettingsManager.Current.IsStoreVersion}, Premium: {SettingsManager.Current.IsPremiumUnlocked}");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to initialize license");
        }

        // Add the experiments loading here
        await ExperimentsService.GetExperimentsAsync();

        BitmapHelper.GetDominantColors(1);
        volumeMixerWindow = new VolumeMixerWindow();
        taskbarWindow = new TaskbarWindow();
        UpdateTaskbar();
    }

    public void RecreateTaskbarWindow()
    {
        try
        {
            Logger.Info("Recreating Taskbar Widget window");

            if (taskbarWindow != null)
            {
                try
                {
                    taskbarWindow.Close();
                }
                catch { }

                taskbarWindow = null;
            }

            taskbarWindow = new();
            UpdateTaskbar();

            Logger.Info("Taskbar Widget window recreated successfully");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to recreate Taskbar Widget window");
        }
    }

    private void nIcon_LeftClick(Wpf.Ui.Tray.Controls.NotifyIcon sender, RoutedEventArgs e) // change the behavior of the tray icon
    {
        if (SettingsManager.Current.NIconLeftClick == 0)
        {
            openSettings(sender, e);
            //Wpf.Ui.Appearance.ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica); // to change the theme
            //ThemeService themeService = new ThemeService();
            //themeService.ChangeTheme(MicaWPF.Core.Enums.WindowsTheme.Light);
        }
        else if (SettingsManager.Current.NIconLeftClick == 1) ShowMediaFlyout(withVolume: true);
    }

    private Task PauseOtherSessions(MediaSession currentMediaSession)
    {
        return Task.WhenAll(
            mediaManager.CurrentMediaSessions.Values.Select(session =>
            {
                if (
                    session.Id != currentMediaSession.Id &&
                    session.ControlSession.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                )
                {
                    return session.ControlSession.TryPauseAsync().AsTask();
                }
                return Task.CompletedTask;
            })
        );
    }
    internal void ToggleBlur()
    {
        if (SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }
    }

    private void MediaFlyoutCloseButton_Click(object sender, RoutedEventArgs e)
    {
        // Use the updated ShowMediaFlyout method with toggle mode to close the flyout
        ShowMediaFlyout(toggleMode: true, withVolume: true);
    }

    private void MediaFlyoutDragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            if (NativeMethods.GetCursorPos(out _dragStartCursor))
            {
                _dragStartWindowRect = WindowHelper.GetPlacement(this);
                if (volumeMixerWindow != null && volumeMixerWindow.IsVisible && SettingsManager.Current.VolumeControlAboveMediaFlyout)
                {
                    volumeMixerWindow.Width = this.Width;
                    volumeMixerWindow.UpdateLayout();
                    var volRect = WindowHelper.GetPlacement(volumeMixerWindow);
                    var monitor = getSelectedMonitor();
                    double volRawHeight = volumeMixerWindow.ActualHeight > 0
                        ? (volumeMixerWindow.ActualHeight * monitor.dpiY / 96.0)
                        : (volRect.Height > 0 ? volRect.Height : (volumeMixerWindow.Height * monitor.dpiY / 96.0));
                    WindowHelper.SetPositionAndSize(volumeMixerWindow, _dragStartWindowRect.Left, volRect.Top, _dragStartWindowRect.Width, volRawHeight);

                    _hasVolumeMixerOpen = true;
                    _dragStartVolumeRect = new Rect(_dragStartWindowRect.Left, volRect.Top, _dragStartWindowRect.Width, volRawHeight);
                }
                else
                {
                    _hasVolumeMixerOpen = false;
                }

                _isDraggingFlyout = true;
                _hasDraggedFlyout = false;
                MediaFlyoutDragHandle.CaptureMouse();
                cts.Cancel();
                e.Handled = true;
            }
        }
    }

    private void MediaFlyoutDragHandle_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingFlyout || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        if (NativeMethods.GetCursorPos(out NativeMethods.POINT currentCursor))
        {
            int deltaX = currentCursor.X - _dragStartCursor.X;
            int deltaY = currentCursor.Y - _dragStartCursor.Y;

            if (!_hasDraggedFlyout && (Math.Abs(deltaX) > 2 || Math.Abs(deltaY) > 2))
            {
                _hasDraggedFlyout = true;
            }

            if (_hasDraggedFlyout)
            {
                var monitor = getSelectedMonitor();
                var workArea = monitor.workArea;

                double minDeltaX = workArea.Left - _dragStartWindowRect.Left;
                double maxDeltaX = (workArea.Left + workArea.Width) - (_dragStartWindowRect.Left + _dragStartWindowRect.Width);
                double minDeltaY = workArea.Top - _dragStartWindowRect.Top;
                double maxDeltaY = (workArea.Top + workArea.Height) - (_dragStartWindowRect.Top + _dragStartWindowRect.Height);

                if (_hasVolumeMixerOpen && volumeMixerWindow != null && volumeMixerWindow.IsVisible)
                {
                    double volMinDeltaX = workArea.Left - _dragStartVolumeRect.Left;
                    double volMaxDeltaX = (workArea.Left + workArea.Width) - (_dragStartVolumeRect.Left + _dragStartVolumeRect.Width);
                    double volMinDeltaY = workArea.Top - _dragStartVolumeRect.Top;
                    double volMaxDeltaY = (workArea.Top + workArea.Height) - (_dragStartVolumeRect.Top + _dragStartVolumeRect.Height);

                    minDeltaX = Math.Max(minDeltaX, volMinDeltaX);
                    maxDeltaX = Math.Min(maxDeltaX, volMaxDeltaX);
                    minDeltaY = Math.Max(minDeltaY, volMinDeltaY);
                    maxDeltaY = Math.Min(maxDeltaY, volMaxDeltaY);
                }

                double clampedDeltaX = Math.Max(minDeltaX, Math.Min(deltaX, maxDeltaX));
                double clampedDeltaY = Math.Max(minDeltaY, Math.Min(deltaY, maxDeltaY));

                double newLeft = _dragStartWindowRect.Left + clampedDeltaX;
                double newTop = _dragStartWindowRect.Top + clampedDeltaY;

                WindowHelper.SetPosition(this, newLeft, newTop);

                if (_hasVolumeMixerOpen && volumeMixerWindow != null && volumeMixerWindow.IsVisible)
                {
                    WindowHelper.SetPosition(volumeMixerWindow, _dragStartVolumeRect.Left + clampedDeltaX, _dragStartVolumeRect.Top + clampedDeltaY);
                }

                e.Handled = true;
            }
        }
    }

    private void MediaFlyoutDragHandle_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingFlyout)
        {
            EndFlyoutDrag();
            e.Handled = true;
        }
    }

    private void MediaFlyoutDragHandle_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDraggingFlyout)
        {
            EndFlyoutDrag();
        }
    }

    private void EndFlyoutDrag()
    {
        if (!_isDraggingFlyout)
        {
            return;
        }

        _isDraggingFlyout = false;
        if (MediaFlyoutDragHandle.IsMouseCaptured)
        {
            MediaFlyoutDragHandle.ReleaseMouseCapture();
        }

        if (_hasDraggedFlyout)
        {
            var currentPlacement = WindowHelper.GetPlacement(this);
            SettingsManager.Current.CustomFlyoutLeft = currentPlacement.Left;
            SettingsManager.Current.CustomFlyoutTop = currentPlacement.Top;
            SettingsManager.Current.Position = 6;
            _hasDraggedFlyout = false;

            if (_hasVolumeMixerOpen && volumeMixerWindow != null && volumeMixerWindow.IsVisible && SettingsManager.Current.VolumeControlAboveMediaFlyout)
            {
                var monitor = getSelectedMonitor();
                var workArea = monitor.workArea;
                volumeMixerWindow.Width = this.Width;
                volumeMixerWindow.UpdateLayout();
                var volRect = WindowHelper.GetPlacement(volumeMixerWindow);
                double volRawHeight = volumeMixerWindow.ActualHeight > 0
                    ? (volumeMixerWindow.ActualHeight * monitor.dpiY / 96.0)
                    : (volRect.Height > 0 ? volRect.Height : (volumeMixerWindow.Height * monitor.dpiY / 96.0));

                bool isTop = currentPlacement.Top < (workArea.Top + workArea.Height / 2);
                double volLeft = currentPlacement.Left;
                double volTop = isTop ? currentPlacement.Top + currentPlacement.Height + 8 : currentPlacement.Top - volRawHeight - 8;
                WindowHelper.SetPositionAndSize(volumeMixerWindow, volLeft, volTop, currentPlacement.Width, volRawHeight);
                volumeMixerWindow.UpdateChevronOrientation();
            }
        }

        RestartFlyoutAutoHide();
    }
}