// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes.Services;
using Microsoft.Toolkit.Uwp.Notifications;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Wpf.Ui.Appearance;

namespace FluentFlyoutWPF;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    protected override async void OnStartup(StartupEventArgs e)
    {
        // log unhandled exceptions before crashing
        AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
        {
            NLog.LogManager.GetCurrentClassLogger().Fatal(args.ExceptionObject as Exception, "Unhandled exception occurred");
            NLog.LogManager.Flush(); // Ensure logs are written before application dies
        };

        // Register before asynchronous startup work so Restart Manager can restart the app after an update.
        int restartRegistrationResult = NativeMethods.RegisterApplicationRestart(
            null,
            NativeMethods.RESTART_NO_CRASH | NativeMethods.RESTART_NO_HANG);
        if (restartRegistrationResult == NativeMethods.S_OK)
        {
            Logger.Info("Registered for application restart after an update");
        }
        else
        {
            Logger.Warn($"Failed to register for application restart. HRESULT: 0x{restartRegistrationResult:X8}");
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // Register AUMID for toast notifications
        ToastNotificationManagerCompat.OnActivated += Notifications.HandleNotificationActivation;

        // WPF-UI still updates the window backdrop after raising Changed.
        ApplicationThemeManager.Changed += (_, _) =>
            Dispatcher.InvokeAsync(() =>
            {
                RefreshAcrylic();
                (MainWindow as MainWindow)?.RefreshAmbientBackground();
            }, DispatcherPriority.Background);

        await ExperimentsService.GetExperimentsAsync();

        base.OnStartup(e);
    }

    // WispLogic is WPF's pen and touch code. When a pen or touch device is added or removed, for
    // example when a Remote Desktop session connects from a touch screen, it loops over every WPF
    // window and waits for its pen thread inside the loop. That wait dispatches sent messages and
    // keyboard hook calls, and a window created by one of them makes the loop throw "Collection was
    // modified". See dotnet/wpf#7222 and dotnet/wpf#11123. Handling the exception ends that device
    // update early. Touch input may then miss some windows until the next device change.
    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (!IsWpfTabletUpdateException(e.Exception))
            return;

        NLog.LogManager.GetCurrentClassLogger().Warn(e.Exception, "Ignored a WPF error while it updated pen and touch devices");
        e.Handled = true;
    }

    private static bool IsWpfTabletUpdateException(Exception exception) =>
        exception is InvalidOperationException
        && new StackTrace(exception).GetFrames().Any(frame => frame.GetMethod() is
        {
            DeclaringType.FullName: "System.Windows.Input.StylusWisp.WispLogic",
            Name: "RefreshTablets" or "OnTabletAdded" or "OnTabletRemovedImpl" or "EnableCore",
        });

    private static void RefreshAcrylic()
    {
        try
        {
            WindowBlurHelper.AdjustBlurOpacityForAllWindows(SettingsManager.Current.AcrylicBlurOpacity);
        }
        catch (Exception ex)
        {
            NLog.LogManager.GetCurrentClassLogger().Error(ex, "Failed to refresh acrylic after applying the theme");
        }
    }
}