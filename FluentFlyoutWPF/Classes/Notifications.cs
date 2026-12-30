// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyout.Classes.Utils;
using Microsoft.Toolkit.Uwp.Notifications;
using NLog;
using System.Runtime.InteropServices;
using System.Windows;

namespace FluentFlyout.Classes;

[ComVisible(true)]
[Guid("79086E7F-0D65-4507-82B6-85F2288930D5")]
internal static class Notifications
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Handle toast notification activation
    /// </summary>
    public static void HandleNotificationActivation(ToastNotificationActivatedEventArgsCompat toastArgs)
    {
        try
        {
            // Obtain the arguments from the notification
            ToastArguments args = ToastArguments.Parse(toastArgs.Argument);

            // Check if the user clicked the notification
            if (args.TryGetValue("action", out string action))
            {
                switch (action)
                {
                    case "openSettings":
                        // Opening settings automatically opens the changelog for new versions.
                        Application.Current.Dispatcher.Invoke(() => FluentFlyoutWPF.SettingsWindow.ShowInstance());
                        break;
                    case "downloadUpdate":
                        if (args.TryGetValue("url", out string url))
                        {
                            OpenUrlInBrowser(url);
                        }
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to handle notification activation");
        }
    }

    public static void OpenChangelogInBrowser()
    {
        OpenUrlInBrowser("https://fluentflyout.com/changelog/");
    }

    /// <summary>
    /// Show a Windows notification if the application is run for the first time or has been updated.
    /// </summary>
    /// <param name="lastKnownVersion"></param>
    /// <param name="currentVersion"></param>
    public static void ShowFirstOrUpdateNotification(string lastKnownVersion, string currentVersion)
    {
        if (string.IsNullOrEmpty(lastKnownVersion) || currentVersion == "debug")
        {
            return;
        }

        if (lastKnownVersion != currentVersion)
        {
            try
            {
                // updated app version
                new ToastContentBuilder()
                    .AddText(Application.Current.FindResource("UpdateToastTitle").ToString())
                    .AddText(string.Format(Application.Current.FindResource("UpdateToastMessage").ToString(), currentVersion))
                    .AddArgument("action", "openSettings")
                    .AddButton(new ToastButton()
                        .SetContent(Application.Current.FindResource("UpdateToastButton").ToString())
                        .AddArgument("action", "openSettings")
                        .SetBackgroundActivation())
                    .Show();

                Logger.Info($"Displayed update notification for {currentVersion}.");

                return;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to show update notification");
                return;
            }
        }
    }

    /// <summary>
    /// Show a Windows notification when an update is available
    /// </summary>
    /// <param name="newVersion">The new version available</param>
    /// <param name="updateUrl">The URL to download the update (can be empty)</param>
    public static void ShowUpdateAvailableNotification(string newVersion, string updateUrl)
    {
        if (!SettingsManager.Current.ShowUpdateNotifications) return;

        long currentUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (currentUnixSeconds - SettingsManager.Current.LastUpdateNotificationUnixSeconds < TimeSpan.FromDays(5).TotalSeconds) // 5 days cooldown
        {
            return;
        }

        try
        {
            var builder = new ToastContentBuilder()
                .AddText(Application.Current.FindResource("UpdateAvailableNotificationTitle").ToString())
                .AddText(string.Format(Application.Current.FindResource("UpdateAvailableNotificationMessage").ToString(), newVersion))
                .AddArgument("action", "downloadUpdate");

            // only add download button if URL is available
            if (!string.IsNullOrEmpty(updateUrl))
            {
                builder.AddButton(new ToastButton()
                    .SetContent(Application.Current.FindResource("UpdateAvailableNotificationButton").ToString())
                    .AddArgument("action", "downloadUpdate")
                    .AddArgument("url", updateUrl)
                    .SetBackgroundActivation());
            }

            builder.Show();

            SettingsManager.Current.LastUpdateNotificationUnixSeconds = currentUnixSeconds;

            Logger.Info($"Displayed update available notification for {newVersion}");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to show update available notification");
        }
    }

    /// <summary>
    /// Show a Windows notification when a media application could not be launched
    /// </summary>
    /// <param name="appName">Display name of the application</param>
    /// <param name="result">The non-successful launch result</param>
    public static void ShowMediaAppLaunchFailedNotification(string appName, MediaAppLaunchResult result)
    {
        try
        {
            string messageKey = result == MediaAppLaunchResult.NotInstalled
                ? "MediaAppNotFoundNotificationMessage"
                : "MediaAppLaunchFailedNotificationMessage";

            new ToastContentBuilder()
                .AddText(string.Format(Application.Current.FindResource("MediaAppLaunchFailedNotificationTitle").ToString(), appName))
                .AddText(string.Format(Application.Current.FindResource(messageKey).ToString(), appName))
                .Show();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to show media app launch notification");
        }
    }

    public static void OpenUrlInBrowser(string url)
    {
        if (string.IsNullOrEmpty(url)) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open URL in browser");
        }
    }
}