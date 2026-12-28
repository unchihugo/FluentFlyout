// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyoutWPF;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyout.Controls;

internal sealed class TaskbarHoverBehavior
{
    private readonly Border _mainBorder;
    private readonly Border _topBorder;
    private Storyboard? _hoverStoryboard;
    private bool _hoverAnimationsPaused;

    public TaskbarHoverBehavior(Border mainBorder, Border topBorder)
    {
        _mainBorder = mainBorder;
        _topBorder = topBorder;

        if (_mainBorder.Background is not SolidColorBrush)
        {
            _mainBorder.Background = new SolidColorBrush(Colors.Transparent);
            _mainBorder.Background.Opacity = 0;
        }
    }

    public void OnMouseEnter()
    {
        SolidColorBrush targetBackgroundBrush;
        // hover effects with animations, hard-coded colors because I can't find the resource brushes
        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        if (isDark)
        { // dark mode
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(197, 255, 255, 255)) { Opacity = 0.075 };
            _topBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(93, 255, 255, 255)) { Opacity = 0.25 };
        }
        else
        { // light mode
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)) { Opacity = 0.6 };
            _topBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(93, 255, 255, 255)) { Opacity = 1 };
        }

        // Animate background
        var backgroundAnimation = new ColorAnimation
        {
            To = targetBackgroundBrush.Color,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        var backgroundOpacityAnimation = new DoubleAnimation
        {
            To = targetBackgroundBrush.Opacity,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        Timeline.SetDesiredFrameRate(backgroundAnimation, 30);
        Timeline.SetDesiredFrameRate(backgroundOpacityAnimation, 30);
        BeginHoverAnimation(backgroundAnimation, backgroundOpacityAnimation);
    }

    public void OnMouseLeave()
    {
        // Animate back to transparent
        var backgroundAnimation = new ColorAnimation
        {
            To = Colors.Transparent,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        var backgroundOpacityAnimation = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        Timeline.SetDesiredFrameRate(backgroundAnimation, 30);
        Timeline.SetDesiredFrameRate(backgroundOpacityAnimation, 30);
        BeginHoverAnimation(backgroundAnimation, backgroundOpacityAnimation);

        _topBorder.BorderBrush = Brushes.Transparent;
    }

    public void SetPaused(bool isPaused)
    {
        if (_hoverAnimationsPaused == isPaused)
            return;

        _hoverAnimationsPaused = isPaused;
        if (_hoverStoryboard == null)
            return;

        if (isPaused)
            _hoverStoryboard.Pause(_mainBorder);
        else
            _hoverStoryboard.Resume(_mainBorder);
    }

    private void BeginHoverAnimation(ColorAnimation colorAnimation, DoubleAnimation opacityAnimation)
    {
        // rare case where background is not a SolidColorBrush after SetupWindow
        if (_mainBorder.Background is not SolidColorBrush backgroundBrush)
        {
            _mainBorder.Background = new SolidColorBrush(Colors.Transparent);
            _mainBorder.Background.Opacity = 0;
            backgroundBrush = (SolidColorBrush)_mainBorder.Background;
        }

        colorAnimation.From = backgroundBrush.Color;
        opacityAnimation.From = backgroundBrush.Opacity;

        _hoverStoryboard?.Remove(_mainBorder);

        Storyboard storyboard = new();
        AddHoverAnimation(storyboard, colorAnimation,
            new PropertyPath("(0).(1)", Border.BackgroundProperty, SolidColorBrush.ColorProperty));
        AddHoverAnimation(storyboard, opacityAnimation,
            new PropertyPath("(0).(1)", Border.BackgroundProperty, SolidColorBrush.OpacityProperty));

        _hoverStoryboard = storyboard;
        storyboard.Begin(_mainBorder, HandoffBehavior.SnapshotAndReplace, true);
        if (_hoverAnimationsPaused)
            storyboard.Pause(_mainBorder);
    }

    private void AddHoverAnimation(Storyboard storyboard, AnimationTimeline animation, PropertyPath propertyPath)
    {
        Storyboard.SetTarget(animation, _mainBorder);
        Storyboard.SetTargetProperty(animation, propertyPath);
        storyboard.Children.Add(animation);
    }
}