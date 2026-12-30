// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyoutWPF.Classes;

/// <summary>
/// Transition played on the song title and artist when the track changes, shared by the media flyout
/// and the taskbar widget. The text dips to a configurable opacity instead of disappearing completely,
/// so the change reads as a soft refresh rather than a flash.
/// </summary>
internal static class SongChangeAnimation
{
    private const double SlideDistance = 4;

    public static void Play(UIElement target)
    {
        int durationMs = SettingsManager.Current.SongChangeAnimationDuration;
        if (SettingsManager.Current.FlyoutAnimationSpeed == 0 || durationMs <= 0)
            return;

        var duration = TimeSpan.FromMilliseconds(durationMs);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        double startOpacity = Math.Clamp(SettingsManager.Current.SongChangeAnimationStartOpacity, 0, 100) / 100.0;
        double from = Math.Min(target.Opacity, startOpacity); // don't jump up if a previous transition is still running

        target.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1.0, duration) { EasingFunction = easing });

        var slide = new TranslateTransform(-SlideDistance, 0);
        target.RenderTransform = slide;
        slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-SlideDistance, 0, duration) { EasingFunction = easing });
    }
}