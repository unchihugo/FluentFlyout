// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyout.Classes.Utils;

/// <summary>
/// Scrolls a <see cref="TextBlock"/> that is too long for its container and fades the text out at the container's edges.
///
/// NOTE: Only does work when <see cref="Update"/> is called; the scrolling itself is run by WPF's animations.
/// </summary>
internal sealed class TextMarquee
{
    // width in pixels of the gradient fade on the left and right hand edges of the container
    private const double FadeWidth = 12.0;

    // extra distance so the text scrolls past the container's edge before reversing (this prevents abrupt cutoffs)
    private const double ScrollEndPadding = 10.0;

    // seconds to wait at the start and end of the scroll
    private const double PauseSeconds = 2.0;

    // gap between the repeated texts when looping. "\u00A0" are non-breaking spaces so WPF doesn't collapse/trim them
    private const string LoopSpacer = "\u00A0\u00A0\u00A0\u00A0\u00A0";

    private static readonly Color TransparentWhite = Color.FromArgb(0, 255, 255, 255);
    private static readonly Color SolidWhite = Color.FromArgb(255, 255, 255, 255);

    private readonly TextBlock _textBlock;
    private readonly Canvas _container;
    private readonly TranslateTransform _transform = new();

    private LinearGradientBrush? _fadeMask;
    private Storyboard? _storyboard;
    private double _fadeMaskWidth = -1;
    private bool _isPaused;

    /// <param name="textBlock">The text to scroll. Its <see cref="UIElement.RenderTransform"/> is replaced</param>
    /// <param name="container">The canvas that holds only the text block. Needs <see cref="UIElement.ClipToBounds"/>
    /// to hide the overflowing text. Its <see cref="UIElement.OpacityMask"/> is replaced</param>
    public TextMarquee(TextBlock textBlock, Canvas container)
    {
        _textBlock = textBlock;
        _container = container;
        _textBlock.RenderTransform = _transform;
    }

    /// <summary>
    /// Shows the text and restarts the scrolling. Call when the text, its font, the available width or an option changes.
    /// </summary>
    /// <param name="text">The text to show</param>
    /// <param name="availableWidth">Width of the container. The text doesn't scroll while this is 0 or NaN</param>
    /// <param name="isEnabled">Whether the text may scroll when it doesn't fit</param>
    /// <param name="speed">Scrolling speed in pixels per second. The text doesn't scroll at 0 or less</param>
    /// <param name="loopForever">True to repeat the text in one direction, false to scroll back and forth</param>
    /// <param name="textWidth">Width of the text if already known, otherwise it's measured with the text block's font</param>
    public void Update(string text, double availableWidth, bool isEnabled, double speed, bool loopForever, double? textWidth = null)
    {
        _storyboard?.Remove(_container);
        _storyboard = null;

        if (isEnabled && speed > 0 && availableWidth > 0)
        {
            double width = textWidth ?? MeasureText(text);

            if (width > availableWidth)
            {
                Scroll(text, width, availableWidth, speed, loopForever);
                return;
            }
        }

        ShowStill(text, availableWidth);
    }

    public void SetPaused(bool isPaused)
    {
        if (_isPaused == isPaused)
            return;

        _isPaused = isPaused;

        if (_storyboard == null)
            return;

        if (isPaused)
            _storyboard.Pause(_container);
        else
            _storyboard.Resume(_container);
    }

    private void Scroll(string text, double textWidth, double availableWidth, double speed, bool loopForever)
    {
        _textBlock.Width = double.NaN;
        _textBlock.TextTrimming = TextTrimming.None;

        LinearGradientBrush fadeMask = GetFadeMask(availableWidth);
        _container.OpacityMask = fadeMask;
        _storyboard = new Storyboard();

        if (loopForever)
        {
            ScrollInLoop(text, textWidth, speed, fadeMask);
        }
        else
        {
            ScrollBackAndForth(text, textWidth, availableWidth, speed, fadeMask);
        }

        _storyboard.Begin(_container, HandoffBehavior.SnapshotAndReplace, true);
        if (_isPaused)
            _storyboard.Pause(_container);
    }

    private void ScrollInLoop(string text, double textWidth, double speed, LinearGradientBrush fadeMask)
    {
        // continuous looping should have the fades constantly active (as its infinite)
        StopFadeAnimations(fadeMask);

        _textBlock.Text = text + LoopSpacer + text;

        double scrollDistance = textWidth + MeasureText(LoopSpacer);
        var animation = new DoubleAnimation
        {
            From = 0,
            To = -scrollDistance,
            Duration = TimeSpan.FromSeconds(scrollDistance / speed),
            RepeatBehavior = RepeatBehavior.Forever
        };

        Timeline.SetDesiredFrameRate(animation, 30);
        AddAnimation(_textBlock,
            new PropertyPath("(0).(1)", UIElement.RenderTransformProperty, TranslateTransform.XProperty), animation);
    }

    private void ScrollBackAndForth(string text, double textWidth, double availableWidth, double speed, LinearGradientBrush fadeMask)
    {
        _textBlock.Text = text;

        double scrollDistance = textWidth - availableWidth + ScrollEndPadding;
        double durationSeconds = scrollDistance / speed;

        TimeSpan waitStart = TimeSpan.FromSeconds(PauseSeconds);
        TimeSpan scrollEnd = TimeSpan.FromSeconds(PauseSeconds + durationSeconds);
        TimeSpan waitEnd = TimeSpan.FromSeconds(PauseSeconds + durationSeconds + PauseSeconds);
        TimeSpan scrollBackEnd = TimeSpan.FromSeconds(PauseSeconds + durationSeconds + PauseSeconds + durationSeconds);
        TimeSpan totalCycle = TimeSpan.FromSeconds(PauseSeconds + durationSeconds + PauseSeconds + durationSeconds + PauseSeconds);

        var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(animation, 30);
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(waitStart)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(-scrollDistance, KeyTime.FromTimeSpan(scrollEnd)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(-scrollDistance, KeyTime.FromTimeSpan(waitEnd)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(scrollBackEnd)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(totalCycle)));

        // sync fades with the "ping pong" movement

        // 300 ms is the capped duration for the fade transition; we clamp it so that the fade animation
        // doesn't overlap with the scroll animation on certain shorter texts
        TimeSpan fadeTime = TimeSpan.FromMilliseconds(Math.Min(300, durationSeconds * 1000 / 2.0));

        var leftColorAnim = new ColorAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(leftColorAnim, 30);
        leftColorAnim.KeyFrames.Add(new DiscreteColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(waitStart)));
        leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(waitStart + fadeTime)));
        leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(scrollBackEnd - fadeTime)));
        leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(scrollBackEnd)));
        leftColorAnim.KeyFrames.Add(new LinearColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(totalCycle)));

        var rightColorAnim = new ColorAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(rightColorAnim, 30);
        rightColorAnim.KeyFrames.Add(new DiscreteColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(scrollEnd - fadeTime)));
        rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(scrollEnd)));
        rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(SolidWhite, KeyTime.FromTimeSpan(waitEnd)));
        rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(waitEnd + fadeTime)));
        rightColorAnim.KeyFrames.Add(new LinearColorKeyFrame(TransparentWhite, KeyTime.FromTimeSpan(totalCycle)));

        AddAnimation(_container,
            new PropertyPath("(0).(1)[0].(2)", UIElement.OpacityMaskProperty, GradientBrush.GradientStopsProperty, GradientStop.ColorProperty),
            leftColorAnim);
        AddAnimation(_container,
            new PropertyPath("(0).(1)[3].(2)", UIElement.OpacityMaskProperty, GradientBrush.GradientStopsProperty, GradientStop.ColorProperty),
            rightColorAnim);

        AddAnimation(_textBlock,
            new PropertyPath("(0).(1)", UIElement.RenderTransformProperty, TranslateTransform.XProperty), animation);
    }

    private void ShowStill(string text, double availableWidth)
    {
        // prevent memory leaks and/or unwanted behavior by clearing the color animations when the mask is hidden
        if (_fadeMask != null)
            StopFadeAnimations(_fadeMask);

        _transform.BeginAnimation(TranslateTransform.XProperty, null);
        _textBlock.Text = text;
        _textBlock.Width = availableWidth;
        _textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        _container.OpacityMask = null;
    }

    private LinearGradientBrush GetFadeMask(double width)
    {
        if (_fadeMask != null && Math.Abs(width - _fadeMaskWidth) <= 0.5)
            return _fadeMask;

        double fadeFraction = Math.Min(FadeWidth / width, 0.5);

        _fadeMask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(width, 0),
            MappingMode = BrushMappingMode.Absolute
        };

        _fadeMask.GradientStops.Add(new GradientStop(TransparentWhite, 0.0));
        _fadeMask.GradientStops.Add(new GradientStop(SolidWhite, fadeFraction));
        _fadeMask.GradientStops.Add(new GradientStop(SolidWhite, 1.0 - fadeFraction));
        _fadeMask.GradientStops.Add(new GradientStop(TransparentWhite, 1.0));
        _fadeMaskWidth = width;

        return _fadeMask;
    }

    // without an animation the outer stops fall back to transparent, so both edges are faded
    private static void StopFadeAnimations(LinearGradientBrush fadeMask)
    {
        fadeMask.GradientStops[0].BeginAnimation(GradientStop.ColorProperty, null);
        fadeMask.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, null);
    }

    private void AddAnimation(DependencyObject target, PropertyPath property, AnimationTimeline animation)
    {
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        _storyboard!.Children.Add(animation);
    }

    private double MeasureText(string text)
    {
        var typeface = new Typeface(_textBlock.FontFamily, _textBlock.FontStyle, _textBlock.FontWeight, _textBlock.FontStretch);
        var formattedText = new FormattedText(
                text,
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                _textBlock.FontSize,
                Brushes.Black,
                1
        );

        return formattedText.Width;
    }
}