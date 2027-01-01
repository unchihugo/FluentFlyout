// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyoutWPF.Classes.Services;
using FluentFlyoutWPF.Classes.Utils;
using FluentFlyoutWPF.Models;
using MicaWPF.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FluentFlyoutWPF.Windows;

/// <summary>
/// Scrollable synced lyrics popup anchored above the taskbar lyrics widget.
/// </summary>
public partial class TaskbarLyricsPopupWindow : MicaWindow
{
    private const double DragThreshold = 6.0;
    private const double ManualScrollPauseSeconds = 3.0;
    private const double EdgeMarginDips = 8.0;

    private sealed record LineRow(Border Container, TextBlock LyricText, TextBlock TimeText, int LineIndex, double TimeSeconds);

    private readonly List<LineRow> _rows = [];
    private readonly Action<int> _onLineSelected;

    private Brush _activeRowBrush;
    private Brush _hoverRowBrush;
    private Brush _inactiveTextBrush;
    private Brush _accentBrush;

    private int _activeIndex = -1;
    private double _durationSeconds;
    private double _indicatorTimeSeconds;
    private bool _isPointerDown;
    private bool _isDraggingScroll;
    private double _dragStartY;
    private double _dragStartOffset;
    private DateTime _lastManualScrollUtc = DateTime.MinValue;
    private bool _isClosing;

    public TaskbarLyricsPopupWindow(
        string title,
        string artist,
        IReadOnlyList<LyricLine> lines,
        int activeIndex,
        double durationSeconds,
        Brush accentBrush,
        Action<int> onLineSelected)
    {
        _onLineSelected = onLineSelected;
        _accentBrush = accentBrush;

        DataContext = SettingsManager.Current;
        WindowStartupLocation = WindowStartupLocation.Manual;
        InitializeComponent();
        CustomWindowChrome.CaptionHeight = 0;

        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        _activeRowBrush = CreateFrozenBrush(isDark ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        _hoverRowBrush = CreateFrozenBrush(isDark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x10, 0x00, 0x00, 0x00));
        _inactiveTextBrush = CreateFrozenBrush(isDark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE4, 0x1C, 0x1C, 0x1C));

        UpdateContent(title, artist, lines, activeIndex, durationSeconds, accentBrush);
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        Opacity = 0;
        BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        Dispatcher.BeginInvoke(() => ScrollToActiveLine(force: true), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Window_Deactivated(object? sender, EventArgs e) => SafeClose();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SafeClose();
        }
    }

    public void SafeClose()
    {
        if (_isClosing)
            return;

        _isClosing = true;
        Close();
    }

    public void PositionRelativeTo(Rect anchorScreenPx, double anchorLogicalWidth)
    {
        var monitor = MonitorUtil.GetMonitor(new NativeMethods.POINT
        {
            X = (int)Math.Round(anchorScreenPx.Left),
            Y = (int)Math.Round(anchorScreenPx.Top)
        });

        double dpiX = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
        double dpiY = monitor.dpiY > 0 ? monitor.dpiY / 96.0 : 1.0;

        Rect workAreaDips = monitor.workArea.IsEmpty
            ? SystemParameters.WorkArea
            : new Rect(
                monitor.workArea.Left / dpiX,
                monitor.workArea.Top / dpiY,
                monitor.workArea.Width / dpiX,
                monitor.workArea.Height / dpiY);

        Rect anchorDips = new(
            anchorScreenPx.Left / dpiX,
            anchorScreenPx.Top / dpiY,
            anchorScreenPx.Width / dpiX,
            anchorScreenPx.Height / dpiY);

        double popupWidth = Math.Clamp(anchorLogicalWidth + 40, 320, 460);
        Width = popupWidth;

        double targetLeft = anchorDips.Left + ((anchorDips.Width - popupWidth) / 2.0);
        double minLeft = workAreaDips.Left + EdgeMarginDips;
        double maxLeft = workAreaDips.Right - popupWidth - EdgeMarginDips;
        Left = maxLeft >= minLeft ? Math.Clamp(targetLeft, minLeft, maxLeft) : minLeft;

        // Place above bottom taskbars, or below top taskbars.
        bool isTopTaskbar = anchorDips.Bottom <= workAreaDips.Top + 24;
        double targetTop = isTopTaskbar
            ? anchorDips.Bottom + EdgeMarginDips
            : anchorDips.Top - Height - EdgeMarginDips;

        double minTop = workAreaDips.Top + EdgeMarginDips;
        double maxTop = workAreaDips.Bottom - Height - EdgeMarginDips;
        Top = maxTop >= minTop ? Math.Clamp(targetTop, minTop, maxTop) : minTop;
    }

    public void UpdateContent(
        string title,
        string artist,
        IReadOnlyList<LyricLine> lines,
        int activeIndex,
        double durationSeconds,
        Brush accentBrush)
    {
        TrackTitleText.Text = title;
        TrackArtistText.Text = artist;
        TrackArtistText.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;

        _durationSeconds = durationSeconds;
        _accentBrush = accentBrush;
        _rows.Clear();
        LinesPanel.Children.Clear();

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.TimeSeconds >= 9000 || string.IsNullOrWhiteSpace(line.Text))
                continue;

            int lineIndex = i;
            string displayText = LyricsService.IsInstrumentalNotice(line.Text.Trim())
                ? Application.Current?.TryFindResource("TaskbarLyricsInstrumentalText") as string ?? "♪ Instrumental"
                : line.Text.Trim();

            var timeText = new TextBlock
            {
                Text = FormatTimestamp(line.TimeSeconds),
                FontSize = 11,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 6, 0),
                Foreground = _inactiveTextBrush
            };

            var lyricText = new TextBlock
            {
                Text = displayText,
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = _inactiveTextBrush
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(timeText, 0);
            Grid.SetColumn(lyricText, 1);
            rowGrid.Children.Add(timeText);
            rowGrid.Children.Add(lyricText);

            var border = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Tag = lineIndex,
                Child = rowGrid
            };

            border.MouseEnter += (_, _) =>
            {
                if (lineIndex != _activeIndex)
                    border.Background = _hoverRowBrush;

                UpdateDurationIndicator(line.TimeSeconds);
            };
            border.MouseLeave += (_, _) =>
            {
                if (lineIndex != _activeIndex)
                    border.Background = Brushes.Transparent;

                RestoreActiveDurationIndicator();
            };
            border.MouseLeftButtonUp += (_, e) =>
            {
                if (_isDraggingScroll)
                    return;

                e.Handled = true;
                _onLineSelected(lineIndex);
            };

            _rows.Add(new LineRow(border, lyricText, timeText, lineIndex, line.TimeSeconds));
            LinesPanel.Children.Add(border);
        }

        UpdateActiveLine(activeIndex, accentBrush, forceScroll: true);
    }

    public void UpdateActiveLine(int activeIndex, Brush accentBrush, bool forceScroll = false)
    {
        _activeIndex = activeIndex;
        _accentBrush = accentBrush;

        foreach (var row in _rows)
        {
            if (row.LineIndex == activeIndex)
            {
                row.Container.Background = _activeRowBrush;
                row.LyricText.FontWeight = FontWeights.SemiBold;
                row.LyricText.Foreground = _accentBrush;
                row.LyricText.Opacity = 1.0;
                row.TimeText.Opacity = 0.75;
            }
            else if (activeIndex >= 0 && row.LineIndex < activeIndex)
            {
                row.Container.Background = Brushes.Transparent;
                row.LyricText.FontWeight = FontWeights.Normal;
                row.LyricText.Foreground = _inactiveTextBrush;
                row.LyricText.Opacity = 0.55;
                row.TimeText.Opacity = 0.4;
            }
            else
            {
                row.Container.Background = Brushes.Transparent;
                row.LyricText.FontWeight = FontWeights.Normal;
                row.LyricText.Foreground = _inactiveTextBrush;
                row.LyricText.Opacity = 0.85;
                row.TimeText.Opacity = 0.45;
            }
        }

        RestoreActiveDurationIndicator();
        ScrollToActiveLine(forceScroll);
    }

    private void RestoreActiveDurationIndicator()
    {
        var activeRow = _rows.FirstOrDefault(r => r.LineIndex == _activeIndex);
        UpdateDurationIndicator(activeRow?.TimeSeconds ?? 0);
    }

    private void UpdateDurationIndicator(double timeSeconds)
    {
        _indicatorTimeSeconds = Math.Max(0, timeSeconds);
        double effectiveDuration = _durationSeconds > 0
            ? _durationSeconds
            : (_rows.Count > 0 ? _rows[^1].TimeSeconds : 0);

        DurationIndicatorText.Text = effectiveDuration > 0
            ? $"{FormatTimestamp(_indicatorTimeSeconds)} / {FormatTimestamp(effectiveDuration)}"
            : FormatTimestamp(_indicatorTimeSeconds);

        PopupProgressFill.Background = _accentBrush;
        PopupProgressFill.Width = effectiveDuration > 0 && PopupProgressContainer.ActualWidth > 0
            ? PopupProgressContainer.ActualWidth * Math.Clamp(_indicatorTimeSeconds / effectiveDuration, 0.0, 1.0)
            : 0;
    }

    private void PopupProgressContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDurationIndicator(_indicatorTimeSeconds);
    }

    private void ScrollToActiveLine(bool force)
    {
        if (_rows.Count == 0 || _activeIndex < 0)
            return;

        if (!force && (DateTime.UtcNow - _lastManualScrollUtc).TotalSeconds < ManualScrollPauseSeconds)
            return;

        var target = _rows.FirstOrDefault(r => r.LineIndex == _activeIndex);
        if (target == null)
            return;

        if (LyricsScrollViewer.ViewportHeight <= 0 || !target.Container.IsLoaded)
            return;

        try
        {
            Point pos = target.Container.TransformToAncestor(LinesPanel).Transform(new Point(0, 0));
            double desiredOffset = pos.Y + (target.Container.ActualHeight / 2.0) - (LyricsScrollViewer.ViewportHeight / 2.0);
            double clampedOffset = Math.Clamp(desiredOffset, 0, Math.Max(0, LyricsScrollViewer.ScrollableHeight));
            LyricsScrollViewer.ScrollToVerticalOffset(clampedOffset);
        }
        catch (InvalidOperationException)
        {
            // Layout not ready yet.
        }
    }

    private void LyricsScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isPointerDown = true;
        _isDraggingScroll = false;
        _dragStartY = e.GetPosition(LyricsScrollViewer).Y;
        _dragStartOffset = LyricsScrollViewer.VerticalOffset;
    }

    private void LyricsScrollViewer_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown || e.LeftButton != MouseButtonState.Pressed)
            return;

        double dy = e.GetPosition(LyricsScrollViewer).Y - _dragStartY;
        if (!_isDraggingScroll && Math.Abs(dy) > DragThreshold)
        {
            _isDraggingScroll = true;
            LyricsScrollViewer.CaptureMouse();
        }

        if (_isDraggingScroll)
        {
            _lastManualScrollUtc = DateTime.UtcNow;
            LyricsScrollViewer.ScrollToVerticalOffset(_dragStartOffset - dy);
            e.Handled = true;
        }
    }

    private void LyricsScrollViewer_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDragging = _isDraggingScroll;
        _isPointerDown = false;
        _isDraggingScroll = false;

        if (LyricsScrollViewer.IsMouseCaptured)
            LyricsScrollViewer.ReleaseMouseCapture();

        if (wasDragging)
            e.Handled = true;
    }

    private void LyricsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        _lastManualScrollUtc = DateTime.UtcNow;
    }

    private static string FormatTimestamp(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.Hours > 0 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}