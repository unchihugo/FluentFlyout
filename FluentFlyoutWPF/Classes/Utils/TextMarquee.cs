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
/// Unified marquees whose containers share the same parent scroll in unison: each one waits at the end of its scroll
/// until all of them have finished, then they continue together. Other marquees scroll on their own.
/// 
/// NOTE: Only does work when <see cref="Update"/> is called or a scroll finishes; the scrolling itself is run by WPF's animations.
/// </summary>
internal sealed class TextMarquee
{
    // width in pixels of the gradient fade on the left and right hand edges of the container
    private const double FadeWidth = 12.0;

    // extra distance so the text scrolls past the container's edge before reversing (this prevents abrupt cutoffs)
    private const double ScrollEndPadding = 10.0;

    // seconds to wait at the start and end of the scroll
    private const double PauseSeconds = 2.0;

    // longest duration of the fade transition at the edges
    private const double MaxFadeSeconds = 0.3;

    // gap between the repeated texts when looping. "\u00A0" are non-breaking spaces so WPF doesn't collapse/trim them
    private const string LoopSpacer = "\u00A0\u00A0\u00A0\u00A0\u00A0";

    private static readonly Color TransparentWhite = Color.FromArgb(0, 255, 255, 255);
    private static readonly Color SolidWhite = Color.FromArgb(255, 255, 255, 255);

    // stored on the containers' parent, so that marquees with the same parent find each other
    private static readonly DependencyProperty GroupProperty =
        DependencyProperty.RegisterAttached("Group", typeof(MarqueeGroup), typeof(TextMarquee));

    private readonly TextBlock _textBlock;
    private readonly Canvas _container;
    private readonly TranslateTransform _transform = new();
    private readonly MarqueeGroup _ownGroup = new();
    private MarqueeGroup _group;

    private LinearGradientBrush? _fadeMask;
    private double _fadeMaskWidth = -1;

    private bool _isScrolling;
    private bool _isFinished;
    private bool _loopForever;
    private double _scrollDistance;
    private double _scrollSeconds;
    private int _currentScrollId; // to ignore the completion of scrolls that were replaced

    /// <param name="textBlock">The text to scroll. Its <see cref="UIElement.RenderTransform"/> is replaced</param>
    /// <param name="container">The canvas that holds only the text block. Needs <see cref="UIElement.ClipToBounds"/>
    /// to hide the overflowing text. Its <see cref="UIElement.OpacityMask"/> is replaced</param>
    public TextMarquee(TextBlock textBlock, Canvas container)
    {
        _textBlock = textBlock;
        _container = container;
        _textBlock.RenderTransform = _transform;
        _group = _ownGroup;
        _group.Add(this);
    }

    /// <summary>
    /// Shows the text and restarts the scrolling, including that of the marquees it's unified with. Call when the text, its font, the available width or an option changes.
    /// </summary>
    /// <param name="text">The text to show</param>
    /// <param name="availableWidth">Width of the container. The text doesn't scroll while this is 0 or NaN</param>
    /// <param name="isEnabled">Whether the text may scroll when it doesn't fit</param>
    /// <param name="speed">Scrolling speed in pixels per second. The text doesn't scroll at 0 or less</param>
    /// <param name="loopForever">True to repeat the text in one direction, false to scroll back and forth</param>
    /// <param name="isUnified">True to scroll in unison with the other unified marquees below the same parent</param>
    /// <param name="textWidth">Width of the text if already known, otherwise it's measured with the text block's font</param>
    public void Update(string text, double availableWidth, bool isEnabled, double speed, bool loopForever, bool isUnified, double? textWidth = null)
    {
        double width = 0;
        if (isEnabled && speed > 0 && availableWidth > 0)
            width = textWidth ?? MeasureText(text);

        if (width > availableWidth)
            PrepareScroll(text, width, availableWidth, speed, loopForever);
        else
            ShowStill(text, availableWidth);

        SetGroup(isUnified ? MarqueeGroup.GetShared(_container.Parent) ?? _ownGroup : _ownGroup);
        _group.Restart();
    }

    private void SetGroup(MarqueeGroup group)
    {
        if (group == _group)
            return;

        _group.Remove(this);
        _group = group;
        _group.Add(this);
    }

    private void PrepareScroll(string text, double textWidth, double availableWidth, double speed, bool loopForever)
    {
        _textBlock.Width = double.NaN;
        _textBlock.TextTrimming = TextTrimming.None;
        _textBlock.Text = loopForever ? text + LoopSpacer + text : text;
        _container.OpacityMask = GetFadeMask(availableWidth);

        _scrollDistance = loopForever
            ? textWidth + MeasureText(LoopSpacer)
            : textWidth - availableWidth + ScrollEndPadding;
        _scrollSeconds = _scrollDistance / speed;
        _loopForever = loopForever;
        _isScrolling = true;
    }

    /// <summary>
    /// Scrolls once and then reports to the group, which decides when to continue.
    /// </summary>
    /// <param name="forward">False to scroll back to the start. Has no effect when looping, as that only goes in one direction</param>
    private void BeginScroll(bool forward)
    {
        _isFinished = false;

        int scrollId = ++_currentScrollId;
        AnimationTimeline animation = _loopForever ? CreateLoopScroll() : CreateBackAndForthScroll(forward);
        animation.Completed += (_, _) =>
        {
            if (scrollId != _currentScrollId)
                return;

            _isFinished = true;
            _group.OnScrollFinished(this);
        };

        _transform.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private DoubleAnimation CreateLoopScroll()
    {
        // both edges are faded while looping. The left one may have been revealed by OnWaiting
        _fadeMask!.GradientStops[0].BeginAnimation(GradientStop.ColorProperty,
            new ColorAnimation(TransparentWhite, TimeSpan.FromSeconds(MaxFadeSeconds)));
        _fadeMask.GradientStops[3].BeginAnimation(GradientStop.ColorProperty, null);

        // the end looks identical to the start, so waiting there or starting over isn't noticeable
        var animation = new DoubleAnimation(0, -_scrollDistance, TimeSpan.FromSeconds(_scrollSeconds));

        // with nobody to wait for, WPF can repeat the scroll by itself
        if (_group.HasSingleScroll)
            animation.RepeatBehavior = RepeatBehavior.Forever;

        return animation;
    }

    private DoubleAnimationUsingKeyFrames CreateBackAndForthScroll(bool forward)
    {
        double from = forward ? 0 : -_scrollDistance;
        double to = forward ? -_scrollDistance : 0;

        TimeSpan scrollStart = TimeSpan.FromSeconds(PauseSeconds);
        TimeSpan scrollEnd = TimeSpan.FromSeconds(PauseSeconds + _scrollSeconds);

        var animation = new DoubleAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(scrollStart)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(to, KeyTime.FromTimeSpan(scrollEnd)));

        // rest a bit longer at the start of the text before the next round
        if (!forward)
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(to, KeyTime.FromTimeSpan(scrollEnd + TimeSpan.FromSeconds(PauseSeconds))));

        // sync fades with the "ping pong" movement: the edge that text scrolls out of fades once it starts moving,
        // the opposite edge is revealed once the end is reached

        // clamp the duration so that the fades don't overlap on certain shorter texts
        TimeSpan fadeTime = TimeSpan.FromSeconds(Math.Min(MaxFadeSeconds, _scrollSeconds / 2.0));

        GradientStop fadingEdge = _fadeMask!.GradientStops[forward ? 0 : 3];
        GradientStop revealedEdge = _fadeMask.GradientStops[forward ? 3 : 0];
        fadingEdge.BeginAnimation(GradientStop.ColorProperty,
            CreateFade(SolidWhite, TransparentWhite, scrollStart, scrollStart + fadeTime));
        revealedEdge.BeginAnimation(GradientStop.ColorProperty,
            CreateFade(TransparentWhite, SolidWhite, scrollEnd - fadeTime, scrollEnd));

        return animation;
    }

    private static ColorAnimationUsingKeyFrames CreateFade(Color from, Color to, TimeSpan start, TimeSpan end)
    {
        var animation = new ColorAnimationUsingKeyFrames();
        animation.KeyFrames.Add(new DiscreteColorKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearColorKeyFrame(from, KeyTime.FromTimeSpan(start)));
        animation.KeyFrames.Add(new LinearColorKeyFrame(to, KeyTime.FromTimeSpan(end)));
        return animation;
    }

    private void OnWaiting()
    {
        // a looping text rests at its start while waiting, so don't leave its first letters faded
        if (_loopForever)
        {
            _fadeMask!.GradientStops[0].BeginAnimation(GradientStop.ColorProperty,
                new ColorAnimation(SolidWhite, TimeSpan.FromSeconds(MaxFadeSeconds)));
        }
    }

    private void ShowStill(string text, double availableWidth)
    {
        _isScrolling = false;
        _currentScrollId++;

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

    /// <summary>
    /// Keeps its marquees in step.
    /// </summary>
    private sealed class MarqueeGroup
    {
        private readonly List<TextMarquee> _marquees = [];
        private bool _forward = true;

        public bool HasSingleScroll => _marquees.Count(m => m._isScrolling) == 1;

        /// <summary>
        /// Gets the group shared by the unified marquees below the parent, or null without a parent.
        /// </summary>
        public static MarqueeGroup? GetShared(DependencyObject? parent)
        {
            if (parent == null)
                return null;

            if (parent.GetValue(GroupProperty) is not MarqueeGroup group)
            {
                group = new MarqueeGroup();
                parent.SetValue(GroupProperty, group);
            }

            return group;
        }

        public void Add(TextMarquee marquee) => _marquees.Add(marquee);

        public void Remove(TextMarquee marquee)
        {
            _marquees.Remove(marquee);

            // the others may have been waiting for it
            Restart();
        }

        public void Restart() => BeginScroll(forward: true);

        public void OnScrollFinished(TextMarquee marquee)
        {
            // hidden marquees scroll along (they may be shown again at any time), but nobody should wait for them
            bool allFinished = _marquees.All(m =>
                !m._isScrolling || m._isFinished || m._container.Visibility != Visibility.Visible);

            if (allFinished)
                BeginScroll(!_forward);
            else
                marquee.OnWaiting();
        }

        private void BeginScroll(bool forward)
        {
            _forward = forward;

            foreach (TextMarquee marquee in _marquees)
            {
                if (marquee._isScrolling)
                    marquee.BeginScroll(forward);
            }
        }
    }
}