// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;

namespace FluentFlyoutWPF.Classes.Utils;

internal static class StartupHelper
{
    private const string StartupArgument = "--startup";

    /// <summary>
    /// Command stored in the Run registry key. The argument tells a launch by Windows apart from a manual one.
    /// </summary>
    public static string GetRunCommand(string executablePath) => $"\"{executablePath}\" {StartupArgument}";

    /// <summary>
    /// Whether Windows started this process at sign-in, through the Run registry key or the MSIX startup task.
    /// </summary>
    public static bool IsStartupLaunch()
    {
        if (Environment.GetCommandLineArgs().Contains(StartupArgument))
            return true;

        try
        {
            return AppInstance.GetActivatedEventArgs()?.Kind == ActivationKind.StartupTask;
        }
        catch
        {
            return false; // not running as a packaged app
        }
    }
}