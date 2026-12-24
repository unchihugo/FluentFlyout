// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Controls;

namespace FluentFlyoutWPF.Pages;

public partial class TaskbarLyricsPage : Page
{
    public TaskbarLyricsPage()
    {
        InitializeComponent();
        DataContext = SettingsManager.Current;
    }

    private void ResetOffset_Click(object sender, RoutedEventArgs e)
    {
        SettingsManager.Current.TaskbarLyricsOffsetMs = 0;
    }

    private void TaskbarWidget_Click(object sender, RoutedEventArgs e)
    {
        SettingsWindow.NavigateToPage(typeof(TaskbarWidgetPage));
    }
}
