// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes.Settings;
using FluentFlyout.Classes.Utils;
using FluentFlyoutWPF;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Services;
using FluentFlyoutWPF.Classes.Utils;
using FluentFlyoutWPF.Models;
using FluentFlyoutWPF.Windows;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FluentFlyout.Controls;

/// <summary>
/// Interaction logic for TaskbarLyricsControl.xaml
/// </summary>
public partial class TaskbarLyricsControl : UserControl
{
    private const double DefaultHeight = 40;
    private const double SmallHeight = 28;
    private const double ContentScale = 0.9;
    private const double HorizontalPadding = 16;

    private sealed record KaraokePage(List<LyricWord> Words, string DisplayText, double StartTimeSeconds, double EndTimeSeconds);

    private readonly LyricsService _lyricsService = new();
    private readonly TextMarquee _currentLineMarquee;
    private readonly DispatcherTimer _wheelCommitTimer;
    private MainWindow? _mainWindow;
    private bool _isRenderingSubscribed;

    private CancellationTokenSource? _fetchCts;
    private string _currentTrackKey = string.Empty;
    private string _currentTrackTitle = string.Empty;
    private string _currentTrackArtist = string.Empty;
    private TaskbarLyricsPopupWindow? _popupWindow;
    private DateTime _lastPopupClosedUtc = DateTime.MinValue;
    private int _wheelPreviewIndex = -1;
    private LyricsResult? _lyrics;
    private int _lastActiveIndex = -1;
    private string _displayedCurrentText = string.Empty;
    private string _displayedNextText = string.Empty;
    private double _textContainerWidth = -1;
    private bool _isSmallTaskbar;

    private double _playbackPosSeconds;
    private long _anchorTimestamp;
    private double _lastRawSmtcPosSeconds = -1;
    private DateTimeOffset _lastSmtcUpdatedAt;
    private double _pendingSeekTargetSeconds;
    private DateTimeOffset _pendingSeekIssuedUtc;
    private long _pendingSeekUntilTimestamp;
    private int _seekRequestVersion;
    private bool _hasInitialSmtcSync;
    private bool _isPlaying;
    private double _trackDurationSeconds;

    private SolidColorBrush _sungBrush = Brushes.White;
    private SolidColorBrush _unsungBrush = Brushes.Gray;
    private LinearGradientBrush _activeWordBrush = new();
    private List<Run>? _activeWordRuns;
    private List<LyricWord>? _activeWords;
    private List<KaraokePage>? _activeLinePages;
    private int _lastActivePageIndex = -1;
    private string _upcomingLyricLineText = string.Empty;
    private double _activeLineEndSeconds;
    private bool _isKaraokeLineActive;
    private bool _suppressNextAnimation;

    public bool HasVisibleLyrics { get; private set; }

    public event Action? LayoutInvalidated;

    public TaskbarLyricsControl()
    {
        InitializeComponent();
        _currentLineMarquee = new TextMarquee(CurrentLyricText, CurrentLyricContainer);
        _wheelCommitTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _wheelCommitTimer.Tick += (_, _) =>
        {
            _wheelCommitTimer.Stop();
            if (_wheelPreviewIndex >= 0)
                SeekToLineIndex(_wheelPreviewIndex);
        };

        DataContext = SettingsManager.Current;
        ApplyWindowsTheme();

        MainBorder.SizeChanged += (_, _) =>
        {
            var rect = new RectangleGeometry(new Rect(0, 0, MainBorder.ActualWidth, MainBorder.ActualHeight), 6, 6);
            MainBorder.Clip = rect;
        };

        if (MainBorder.Background is not SolidColorBrush)
        {
            MainBorder.Background = new SolidColorBrush(Colors.Transparent);
            MainBorder.Background.Opacity = 0;
        }

        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Unloaded += (_, _) =>
        {
            StopSyncLoop();
            _wheelCommitTimer.Stop();
            ClosePopup();
        };

        SetLogicalWidth(SettingsManager.Current.TaskbarLyricsWidth);
    }

    public void SetMainWindow(MainWindow mainWindow) => _mainWindow = mainWindow;

    public void ClosePopup()
    {
        if (_popupWindow == null)
            return;

        var popup = _popupWindow;
        _popupWindow = null;
        _lastPopupClosedUtc = DateTime.UtcNow;
        popup.SafeClose();
    }

    private void StartSyncLoop()
    {
        if (_isRenderingSubscribed)
            return;

        _isRenderingSubscribed = true;
        CompositionTarget.Rendering += OnCompositionTargetRendering;
    }

    private void StopSyncLoop()
    {
        if (!_isRenderingSubscribed)
            return;

        _isRenderingSubscribed = false;
        CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        if (_lyrics == null || !_isPlaying || !SettingsManager.Current.TaskbarLyricsEnabled)
        {
            StopSyncLoop();
            return;
        }

        RefreshCurrentLyric();
    }

    private double GetCurrentPlaybackPositionSeconds()
    {
        if (!_isPlaying || _anchorTimestamp == 0)
            return Math.Max(0, _playbackPosSeconds);

        double elapsed = Stopwatch.GetElapsedTime(_anchorTimestamp).TotalSeconds;
        double pos = _playbackPosSeconds + elapsed;
        if (_trackDurationSeconds > 0)
            pos = Math.Min(_trackDurationSeconds, pos);

        return Math.Max(0, pos);
    }

    public void UpdateTrack(
        string title,
        string artist,
        double durationSeconds = -1,
        double initialPositionSeconds = 0,
        bool isPlaying = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateTrack(title, artist, durationSeconds, initialPositionSeconds, isPlaying));
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || title == "-" || !SettingsManager.Current.TaskbarLyricsEnabled)
        {
            ClearLyrics(resetTrackKey: true);
            return;
        }

        string safeArtist = artist ?? string.Empty;
        string trackKey = $"{title}|{safeArtist}";
        if (string.Equals(trackKey, _currentTrackKey, StringComparison.Ordinal))
        {
            ApplyWindowsTheme();
            return;
        }

        _currentTrackKey = trackKey;
        _currentTrackTitle = title;
        _currentTrackArtist = safeArtist;
        ClearLyrics(resetTrackKey: false);
        ApplyWindowsTheme();

        double safeInitialPos = initialPositionSeconds > 0 ? initialPositionSeconds : 0;
        _playbackPosSeconds = safeInitialPos;
        _lastRawSmtcPosSeconds = -1;
        _lastSmtcUpdatedAt = default;
        _pendingSeekUntilTimestamp = 0;
        _seekRequestVersion++;
        _hasInitialSmtcSync = false;
        _anchorTimestamp = Stopwatch.GetTimestamp();
        _trackDurationSeconds = durationSeconds > 0 ? durationSeconds : 0;
        _isPlaying = isPlaying;

        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        double fetchDuration = durationSeconds > 0 ? durationSeconds : -1;

        _ = FetchLyricsForTrackAsync(trackKey, title, safeArtist, fetchDuration, cts);
    }

    private async Task FetchLyricsForTrackAsync(
        string trackKey,
        string title,
        string artist,
        double durationSeconds,
        CancellationTokenSource cts)
    {
        try
        {
            var result = await _lyricsService
                .FetchSyncedLyricsAsync(title, artist, durationSeconds, cts.Token)
                .ConfigureAwait(false);

            if (cts.IsCancellationRequested)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (cts.IsCancellationRequested || !string.Equals(_currentTrackKey, trackKey, StringComparison.Ordinal))
                    return;

                if (result is { IsSynced: true, Lines.Count: > 2 } && SettingsManager.Current.TaskbarLyricsEnabled)
                {
                    _lyrics = result;
                    _lastActiveIndex = -1;
                    _wheelCommitTimer.Stop();
                    _wheelPreviewIndex = -1;
                    SetHasVisibleLyrics(true);

                    if (_isPlaying)
                    {
                        StartSyncLoop();
                    }

                    RefreshCurrentLyric();
                    _popupWindow?.UpdateContent(_currentTrackTitle, _currentTrackArtist, _lyrics.Lines, _lastActiveIndex, GetEffectiveDurationSeconds(), _sungBrush);
                    SkipProgressContainer.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _lyrics = null;
                    _lastActiveIndex = -1;
                    _wheelCommitTimer.Stop();
                    _wheelPreviewIndex = -1;
                    SkipProgressContainer.Visibility = Visibility.Collapsed;
                    ClosePopup();
                    SetHasVisibleLyrics(false);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Track changed or control stopped.
        }
        finally
        {
            if (ReferenceEquals(_fetchCts, cts))
                _fetchCts = null;
            cts.Dispose();
        }
    }

    public void UpdatePlaybackProgress(TimeSpan position, TimeSpan duration, DateTimeOffset lastUpdatedAt, bool isPlaying)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdatePlaybackProgress(position, duration, lastUpdatedAt, isPlaying));
            return;
        }

        double rawPos = Math.Max(0, position.TotalSeconds);
        double dur = Math.Max(0, duration.TotalSeconds);
        if (dur > 0)
            _trackDurationSeconds = dur;

        DateTimeOffset updatedUtc = lastUpdatedAt != default ? lastUpdatedAt.ToUniversalTime() : default;
        double currentLocalPos = GetCurrentPlaybackPositionSeconds();

        if (!_hasInitialSmtcSync)
        {
            _hasInitialSmtcSync = true;
            double projected = rawPos;
            if (isPlaying && updatedUtc != default && (rawPos > 0 || dur > 0))
            {
                double snapshotAge = (DateTimeOffset.UtcNow - updatedUtc).TotalSeconds;
                if (snapshotAge is >= 0 and <= 86400)
                    projected = rawPos + snapshotAge;
            }

            _playbackPosSeconds = dur > 0 ? Math.Min(dur, projected) : projected;
            _anchorTimestamp = Stopwatch.GetTimestamp();
            _lastRawSmtcPosSeconds = rawPos;
            _lastSmtcUpdatedAt = updatedUtc;
        }
        else
        {
            bool sameSnapshot = Math.Abs(rawPos - _lastRawSmtcPosSeconds) <= 0.05 && updatedUtc == _lastSmtcUpdatedAt;
            if (!sameSnapshot)
            {
                double projected = rawPos;
                if (isPlaying && updatedUtc != default && updatedUtc != _lastSmtcUpdatedAt)
                {
                    double snapshotAge = (DateTimeOffset.UtcNow - updatedUtc).TotalSeconds;
                    if (snapshotAge is >= 0 and <= 15.0)
                        projected = rawPos + snapshotAge;
                }
                if (dur > 0)
                    projected = Math.Min(dur, projected);

                bool ignoreSnapshot = false;
                if (_pendingSeekUntilTimestamp != 0)
                {
                    if (Stopwatch.GetTimestamp() < _pendingSeekUntilTimestamp)
                    {
                        if (updatedUtc != default && updatedUtc < _pendingSeekIssuedUtc - TimeSpan.FromMilliseconds(250))
                        {
                            ignoreSnapshot = true;
                        }
                        else if (Math.Abs(projected - _pendingSeekTargetSeconds) <= 3.0)
                        {
                            _pendingSeekUntilTimestamp = 0;
                            _playbackPosSeconds = projected;
                            _anchorTimestamp = Stopwatch.GetTimestamp();
                            _lastRawSmtcPosSeconds = rawPos;
                            _lastSmtcUpdatedAt = updatedUtc;
                            ignoreSnapshot = true;
                        }
                        else
                        {
                            ignoreSnapshot = true;
                        }
                    }
                    else
                    {
                        _pendingSeekUntilTimestamp = 0;
                    }
                }

                if (!ignoreSnapshot)
                {
                    bool rawPosChanged = _lastRawSmtcPosSeconds < 0 || Math.Abs(rawPos - _lastRawSmtcPosSeconds) > 0.25;
                    bool updatedAtAdvanced = updatedUtc != default && (_lastSmtcUpdatedAt == default || (updatedUtc - _lastSmtcUpdatedAt).TotalSeconds > 0.25);
                    bool isStaleZeroRefresh = rawPos <= 0.01 && _lastRawSmtcPosSeconds <= 0.01 && currentLocalPos > 1.0;
                    bool driftSignificant = Math.Abs(projected - currentLocalPos) > 0.45;

                    if (!isStaleZeroRefresh && (rawPosChanged || (updatedAtAdvanced && rawPos > 0.01)))
                    {
                        _lastRawSmtcPosSeconds = rawPos;
                        _lastSmtcUpdatedAt = updatedUtc;

                        if (driftSignificant)
                        {
                            _playbackPosSeconds = projected;
                            _anchorTimestamp = Stopwatch.GetTimestamp();
                        }
                    }
                    else if (isPlaying != _isPlaying)
                    {
                        _playbackPosSeconds = currentLocalPos;
                        _anchorTimestamp = Stopwatch.GetTimestamp();
                    }
                }
            }
            else if (isPlaying != _isPlaying)
            {
                _playbackPosSeconds = currentLocalPos;
                _anchorTimestamp = Stopwatch.GetTimestamp();
            }
        }

        _isPlaying = isPlaying;

        if (_lyrics != null && _isPlaying && SettingsManager.Current.TaskbarLyricsEnabled)
        {
            StartSyncLoop();
        }
        else
        {
            StopSyncLoop();
        }

        RefreshCurrentLyric();
    }

    public void RefreshCurrentLyric()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshCurrentLyric);
            return;
        }

        if (_lyrics == null || _lyrics.Lines.Count == 0 || _wheelCommitTimer.IsEnabled)
            return;

        double searchTime = GetCurrentPlaybackPositionSeconds() + (SettingsManager.Current.TaskbarLyricsOffsetMs / 1000.0) + 0.05;
        var lines = _lyrics.Lines;

        int activeIndex = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].TimeSeconds <= searchTime)
                activeIndex = i;
            else
                break;
        }

        if (activeIndex == _lastActiveIndex)
        {
            if (_isKaraokeLineActive)
            {
                if (_activeLinePages is { Count: > 1 })
                {
                    int pageIndex = FindActivePageIndex(_activeLinePages, searchTime);
                    if (pageIndex != _lastActivePageIndex)
                    {
                        bool forward = pageIndex >= _lastActivePageIndex;
                        RenderKaraokePage(pageIndex, animate: true, forward: forward, searchTime);
                        return;
                    }
                }

                UpdateKaraokeWordProgress(searchTime);
            }
            return;
        }

        int previousIndex = _lastActiveIndex;
        string previousCurrentText = _displayedCurrentText;
        string previousNextText = _displayedNextText;
        _lastActiveIndex = activeIndex;
        _popupWindow?.UpdateActiveLine(activeIndex, _sungBrush);

        LyricLine? activeLine = activeIndex >= 0 ? lines[activeIndex] : null;
        string currentText = activeLine != null ? activeLine.Text.Trim() : string.Empty;
        LyricLine? nextLine = null;
        string nextText = string.Empty;
        double nextLineStart = activeLine != null ? activeLine.TimeSeconds + 5.0 : 0;

        for (int j = Math.Max(activeIndex + 1, 0); j < lines.Count; j++)
        {
            if (lines[j].TimeSeconds >= 9000)
                break;

            string candidate = lines[j].Text.Trim();
            if (!string.IsNullOrEmpty(candidate))
            {
                nextLine = lines[j];
                nextText = candidate;
                nextLineStart = lines[j].TimeSeconds;
                break;
            }
        }

        // Preview the first DP-split karaoke page of the upcoming line so it matches what slides up.
        if (SettingsManager.Current.TaskbarLyricsKaraokeEnabled && nextLine?.Words is { Count: > 0 } && !LyricsService.IsInstrumentalNotice(nextText))
        {
            var nextPages = BuildKaraokePages(nextLine.Words, nextLine.TimeSeconds + 5.0);
            if (nextPages.Count > 0)
                nextText = nextPages[0].DisplayText;
        }

        bool isInstrumentalCurrent = LyricsService.IsInstrumentalNotice(currentText);
        currentText = ResolveDisplayText(currentText);
        nextText = ResolveDisplayText(nextText);

        // During intro (before first real lyric line), show a music note and preview the first line.
        bool isIntroNote = false;
        if (string.IsNullOrEmpty(currentText) && !string.IsNullOrEmpty(nextText))
        {
            currentText = "♪";
            isIntroNote = true;
        }

        _upcomingLyricLineText = nextText;

        bool suppressAnim = _suppressNextAnimation;
        _suppressNextAnimation = false;

        bool useKaraoke = !isIntroNote
            && !isInstrumentalCurrent
            && SettingsManager.Current.TaskbarLyricsKaraokeEnabled
            && activeLine?.Words is { Count: > 0 };

        if (useKaraoke && activeLine?.Words != null)
        {
            _isKaraokeLineActive = true;
            _activeLineEndSeconds = Math.Max(activeLine.TimeSeconds + 0.5, nextLineStart);
            _activeLinePages = BuildKaraokePages(activeLine.Words, _activeLineEndSeconds);

            int pageIndex = FindActivePageIndex(_activeLinePages, searchTime);
            string targetText = _activeLinePages[pageIndex].DisplayText;
            bool shouldAnimate = !suppressAnim
                && SettingsManager.Current.TaskbarWidgetAnimated
                && previousIndex >= 0
                && (!string.IsNullOrEmpty(previousCurrentText) || !string.IsNullOrEmpty(targetText))
                && !string.Equals(previousCurrentText, targetText, StringComparison.Ordinal);

            RenderKaraokePage(pageIndex, animate: shouldAnimate, forward: activeIndex >= previousIndex, searchTime);
            return;
        }

        _isKaraokeLineActive = false;
        _activeWords = null;
        _activeWordRuns = null;
        _activeLinePages = null;
        _lastActivePageIndex = -1;
        CurrentLyricText.Foreground = _sungBrush;

        _displayedCurrentText = currentText;
        _displayedNextText = nextText;

        UpdateCurrentLineDisplay(currentText);
        NextLyricText.Text = nextText;
        NextLyricText.Width = Math.Max(_textContainerWidth, 0);

        bool shouldAnimateLine = !suppressAnim
            && SettingsManager.Current.TaskbarWidgetAnimated
            && previousIndex >= 0
            && (!string.IsNullOrEmpty(previousCurrentText) || !string.IsNullOrEmpty(currentText))
            && !string.Equals(previousCurrentText, currentText, StringComparison.Ordinal);

        if (shouldAnimateLine)
        {
            bool forward = activeIndex >= previousIndex;
            bool nextChanged = !string.Equals(previousNextText, nextText, StringComparison.Ordinal);
            AnimateLineTransition(previousCurrentText, forward, nextChanged);
        }
        else
        {
            ResetTransitionTransforms();
        }
    }

    private static string GetLocalizedInstrumentalText() =>
        Application.Current?.TryFindResource("TaskbarLyricsInstrumentalText") as string ?? "♪ Instrumental";

    private static string ResolveDisplayText(string text) =>
        LyricsService.IsInstrumentalNotice(text) ? GetLocalizedInstrumentalText() : text;

    private static int FindActivePageIndex(List<KaraokePage> pages, double searchTime)
    {
        int pageIndex = 0;
        for (int i = 0; i < pages.Count; i++)
        {
            if (pages[i].StartTimeSeconds <= searchTime)
                pageIndex = i;
            else
                break;
        }
        return pageIndex;
    }

    private static readonly HashSet<string> TrailingFunctionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "to", "in", "on", "at", "for", "with",
        "my", "your", "our", "his", "her", "and", "or", "but", "i", "you", "we"
    };

    private static bool IsAsciiWordChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c == '\'' || c == '’';

    private static double EvaluateBreakCost(LyricWord prev, LyricWord next)
    {
        string prevRaw = prev.Text;
        string nextRaw = next.Text;

        // Avoid breaking inside the same word (syllable-level tokens without whitespace between them).
        if (prevRaw.Length > 0 && nextRaw.Length > 0 &&
            IsAsciiWordChar(prevRaw[^1]) && IsAsciiWordChar(nextRaw[0]))
        {
            return 500.0;
        }

        double cost = 0;

        // Prefer breaking after punctuation / clause boundaries.
        string prevTrimmed = prevRaw.TrimEnd();
        if (prevTrimmed.Length > 0 && ",;:.!?—，。、！？；".Contains(prevTrimmed[^1]))
        {
            cost -= 45.0;
        }

        // Factor in vocal rhythm and pause duration between consecutive words.
        double prevEnd = prev.EndTimeSeconds > prev.TimeSeconds ? prev.EndTimeSeconds : prev.TimeSeconds;
        double gap = next.TimeSeconds - prevEnd;
        double ioi = next.TimeSeconds - prev.TimeSeconds;

        if (gap >= 0.20)
            cost -= 55.0;
        else if (gap >= 0.08)
            cost -= 25.0;
        else if (gap < 0.03 && ioi < 0.22)
            cost += 65.0;
        else if (gap < 0.03 && ioi < 0.32)
            cost += 25.0;

        // Avoid leaving a short function word hanging at the end of a page unless it's a clear pause/clause break.
        if (cost > -20.0 && prevTrimmed.Length > 0 && TrailingFunctionWords.Contains(prevTrimmed.TrimStart()))
        {
            cost += 18.0;
        }

        return cost;
    }

    private List<KaraokePage> BuildKaraokePages(List<LyricWord> words, double lineEndSeconds)
    {
        int n = words.Count;
        double maxPageWidth = Math.Max(40, _textContainerWidth - 6);
        var prefixW = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            prefixW[i + 1] = prefixW[i] + MeasureTextWidth(words[i].Text);
        }

        double totalWidth = prefixW[n];

        static KaraokePage CreatePage(List<LyricWord> rawWords, double endSec)
        {
            var pageWords = new List<LyricWord>(rawWords.Count);
            for (int i = 0; i < rawWords.Count; i++)
            {
                var word = rawWords[i];
                if (i == 0)
                {
                    string trimmedStart = word.Text.TrimStart();
                    if (trimmedStart.Length > 0 && trimmedStart.Length != word.Text.Length)
                        word = word with { Text = trimmedStart };
                }
                pageWords.Add(word);
            }

            string displayText = string.Concat(pageWords.Select(pw => pw.Text)).Trim();
            return new KaraokePage(pageWords, displayText, pageWords[0].TimeSeconds, endSec);
        }

        if (totalWidth <= maxPageWidth || n <= 1)
        {
            return [CreatePage(words, lineEndSeconds)];
        }

        int minPages = Math.Max(2, (int)Math.Ceiling(totalWidth / maxPageWidth));
        double idealWidth = totalWidth / minPages;

        var dp = new double[n + 1];
        var parent = new int[n + 1];
        Array.Fill(dp, double.PositiveInfinity);
        dp[0] = 0;

        for (int i = 1; i <= n; i++)
        {
            for (int s = i - 1; s >= 0; s--)
            {
                double pageW = prefixW[i] - prefixW[s];
                if (s < i - 1 && pageW > maxPageWidth)
                    break;

                double fillRatio = pageW / maxPageWidth;
                double diff = (pageW - idealWidth) / maxPageWidth;
                double pageCost = 60.0 + (diff * diff * 80.0) + (fillRatio < 0.22 ? 45.0 : 0.0);
                double breakCost = s > 0 ? EvaluateBreakCost(words[s - 1], words[s]) : 0.0;
                double totalCost = dp[s] + pageCost + breakCost;

                if (totalCost < dp[i])
                {
                    dp[i] = totalCost;
                    parent[i] = s;
                }
            }
        }

        var slices = new List<(int Start, int End)>();
        for (int cur = n; cur > 0; cur = parent[cur])
        {
            slices.Add((parent[cur], cur));
        }
        slices.Reverse();

        var rawPages = new List<List<LyricWord>>(slices.Count);
        foreach (var (start, end) in slices)
        {
            rawPages.Add(words.GetRange(start, end - start));
        }

        var pages = new List<KaraokePage>(rawPages.Count);
        for (int p = 0; p < rawPages.Count; p++)
        {
            double pageEnd = p + 1 < rawPages.Count ? rawPages[p + 1][0].TimeSeconds : lineEndSeconds;
            pages.Add(CreatePage(rawPages[p], pageEnd));
        }

        return pages;
    }

    private void RenderKaraokePage(int pageIndex, bool animate, bool forward, double searchTime)
    {
        if (_activeLinePages == null || pageIndex < 0 || pageIndex >= _activeLinePages.Count)
            return;

        string previousCurrentText = _displayedCurrentText;
        string previousNextText = _displayedNextText;
        var page = _activeLinePages[pageIndex];

        _lastActivePageIndex = pageIndex;
        _activeWords = page.Words;
        _activeWordRuns = new List<Run>(page.Words.Count);
        _activeLineEndSeconds = Math.Max(page.StartTimeSeconds + 0.35, page.EndTimeSeconds);

        // Keep karaoke text completely stationary and crisp.
        CurrentLyricContainer.OpacityMask = null;
        CurrentLyricText.RenderTransform = Transform.Identity;
        CurrentLyricText.Width = Math.Max(_textContainerWidth, 0);
        CurrentLyricText.TextTrimming = TextTrimming.CharacterEllipsis;

        CurrentLyricText.Inlines.Clear();
        foreach (var word in page.Words)
        {
            var run = new Run(word.Text) { Foreground = _unsungBrush };
            CurrentLyricText.Inlines.Add(run);
            _activeWordRuns.Add(run);
        }

        string nextText = pageIndex + 1 < _activeLinePages.Count
            ? _activeLinePages[pageIndex + 1].DisplayText
            : _upcomingLyricLineText;

        _displayedCurrentText = page.DisplayText;
        _displayedNextText = nextText;

        NextLyricText.Text = nextText;
        NextLyricText.Width = Math.Max(_textContainerWidth, 0);

        UpdateKaraokeWordProgress(searchTime);

        if (animate && !string.Equals(previousCurrentText, page.DisplayText, StringComparison.Ordinal))
        {
            bool nextChanged = !string.Equals(previousNextText, nextText, StringComparison.Ordinal);
            AnimateLineTransition(previousCurrentText, forward, nextChanged);
        }
        else
        {
            ResetTransitionTransforms();
        }
    }

    private double MeasureTextWidth(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var typeface = new Typeface(
            CurrentLyricText.FontFamily,
            CurrentLyricText.FontStyle,
            CurrentLyricText.FontWeight,
            CurrentLyricText.FontStretch);

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection,
            typeface,
            CurrentLyricText.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        return formattedText.WidthIncludingTrailingWhitespace;
    }

    private void UpdateKaraokeWordProgress(double posSec)
    {
        if (_activeWords == null || _activeWordRuns == null || _activeWords.Count != _activeWordRuns.Count)
            return;

        int wordCount = _activeWords.Count;

        for (int i = 0; i < wordCount; i++)
        {
            var word = _activeWords[i];
            var run = _activeWordRuns[i];

            double wStart = word.TimeSeconds;
            double wEnd;
            if (word.EndTimeSeconds > wStart + 0.02)
            {
                wEnd = word.EndTimeSeconds;
            }
            else if (i + 1 < wordCount && _activeWords[i + 1].TimeSeconds > wStart)
            {
                wEnd = _activeWords[i + 1].TimeSeconds;
            }
            else
            {
                wEnd = Math.Max(wStart + 0.35, _activeLineEndSeconds);
            }

            if (posSec >= wEnd)
            {
                if (!ReferenceEquals(run.Foreground, _sungBrush))
                    run.Foreground = _sungBrush;
            }
            else if (posSec <= wStart)
            {
                if (!ReferenceEquals(run.Foreground, _unsungBrush))
                    run.Foreground = _unsungBrush;
            }
            else
            {
                double progress = Math.Clamp((posSec - wStart) / Math.Max(0.05, wEnd - wStart), 0.0, 1.0);
                _activeWordBrush.GradientStops[1].Offset = progress;
                _activeWordBrush.GradientStops[2].Offset = Math.Min(1.0, progress + 0.08);
                if (!ReferenceEquals(run.Foreground, _activeWordBrush))
                    run.Foreground = _activeWordBrush;
            }
        }
    }

    public void RefreshKaraokeMode()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshKaraokeMode);
            return;
        }

        if (_lyrics == null)
            return;

        _suppressNextAnimation = true;
        _lastActiveIndex = -1;
        RefreshCurrentLyric();
    }

    private void AnimateLineTransition(string previousCurrentText, bool forward, bool nextChanged)
    {
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        if (!string.IsNullOrEmpty(previousCurrentText))
        {
            OutgoingLyricText.Text = previousCurrentText;
            OutgoingLyricText.Width = Math.Max(_textContainerWidth, 0);

            OutgoingLyricTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
            {
                From = 0,
                To = forward ? -14 : 14,
                Duration = TimeSpan.FromMilliseconds(220),
                EasingFunction = easeOut
            });
            OutgoingLyricContainer.BeginAnimation(OpacityProperty, new DoubleAnimation
            {
                From = 1.0,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = easeOut
            });
        }
        else
        {
            OutgoingLyricTransform.BeginAnimation(TranslateTransform.YProperty, null);
            OutgoingLyricContainer.BeginAnimation(OpacityProperty, null);
            OutgoingLyricTransform.Y = 0;
            OutgoingLyricContainer.Opacity = 0;
        }

        CurrentLyricTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
        {
            From = forward ? 14 : -14,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(260),
            EasingFunction = easeOut
        });
        CurrentLyricContainer.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = forward ? 0.45 : 0.0,
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = easeOut
        });

        if (!_isSmallTaskbar && nextChanged)
        {
            NextLyricTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
            {
                From = forward ? 10 : -10,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = easeOut
            });
            NextLyricContainer.BeginAnimation(OpacityProperty, new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(240),
                EasingFunction = easeOut
            });
        }
    }

    private void ResetTransitionTransforms()
    {
        OutgoingLyricTransform.BeginAnimation(TranslateTransform.YProperty, null);
        OutgoingLyricContainer.BeginAnimation(OpacityProperty, null);
        OutgoingLyricTransform.Y = 0;
        OutgoingLyricContainer.Opacity = 0;

        CurrentLyricTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CurrentLyricContainer.BeginAnimation(OpacityProperty, null);
        CurrentLyricTransform.Y = 0;
        CurrentLyricContainer.Opacity = 1;

        NextLyricTransform.BeginAnimation(TranslateTransform.YProperty, null);
        NextLyricContainer.BeginAnimation(OpacityProperty, null);
        NextLyricTransform.Y = 0;
        NextLyricContainer.Opacity = 1;
    }

    private void UpdateCurrentLineDisplay(string text)
    {
        bool isEnabled = SettingsManager.Current.TaskbarWidgetScrollingEnabled;
        int speed = SettingsManager.Current.TaskbarWidgetScrollingTextSpeed;
        bool loopForever = SettingsManager.Current.TaskbarWidgetScrollingTextLoopForever;

        _currentLineMarquee.Update(text, Math.Max(_textContainerWidth, 0), isEnabled, speed, loopForever);
    }

    public void SetSmallTaskbarMode(bool isSmallTaskbar)
    {
        _isSmallTaskbar = isSmallTaskbar;
        Height = isSmallTaskbar ? SmallHeight : DefaultHeight;
        NextLyricContainer.Visibility = isSmallTaskbar ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetLogicalWidth(double logicalWidth)
    {
        double clamped = Math.Clamp(logicalWidth, 150, 600);
        Width = clamped;

        double newTextWidth = Math.Max((clamped - HorizontalPadding) / ContentScale, 0);
        if (Math.Abs(newTextWidth - _textContainerWidth) > 0.5)
        {
            _textContainerWidth = newTextWidth;
            OutgoingLyricContainer.Width = newTextWidth;
            OutgoingLyricText.Width = newTextWidth;
            CurrentLyricContainer.Width = newTextWidth;
            NextLyricContainer.Width = newTextWidth;
            NextLyricText.Width = newTextWidth;

            if (_lyrics != null)
            {
                if (_isKaraokeLineActive)
                {
                    _suppressNextAnimation = true;
                    _lastActiveIndex = -1;
                    RefreshCurrentLyric();
                }
                else
                {
                    UpdateCurrentLineDisplay(_displayedCurrentText);
                }
            }
        }
    }

    public void UpdateCoverColor() => ApplyWindowsTheme();

    public void ApplyWindowsTheme()
    {
        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        Color baseForegroundColor = isDark
            ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xE4, 0x1C, 0x1C, 0x1C);
        Color unsungColor = isDark
            ? Color.FromArgb(0x6B, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x66, 0x1C, 0x1C, 0x1C);

        Color coverBaseColor = baseForegroundColor;
        if (BitmapHelper.SavedDominantColors.Count > 0)
        {
            coverBaseColor = BitmapHelper.SavedDominantColors.Last().Color;
        }
        else if (Application.Current?.TryFindResource("MicaWPF.Brushes.SystemAccentColorTertiary") is SolidColorBrush accentBrush)
        {
            coverBaseColor = accentBrush.Color;
        }

        Color sungColor = EnsureReadableCoverColor(coverBaseColor, isDark);

        var sungBrush = new SolidColorBrush(sungColor);
        sungBrush.Freeze();
        var unsungBrush = new SolidColorBrush(unsungColor);
        unsungBrush.Freeze();
        var nextBrush = new SolidColorBrush(baseForegroundColor);
        nextBrush.Freeze();

        _sungBrush = sungBrush;
        _unsungBrush = unsungBrush;

        _activeWordBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        _activeWordBrush.GradientStops.Add(new GradientStop(sungColor, 0));
        _activeWordBrush.GradientStops.Add(new GradientStop(sungColor, 0));
        _activeWordBrush.GradientStops.Add(new GradientStop(unsungColor, 0.08));
        _activeWordBrush.GradientStops.Add(new GradientStop(unsungColor, 1));

        OutgoingLyricText.Foreground = sungBrush;
        CurrentLyricText.Foreground = sungBrush;
        NextLyricText.Foreground = nextBrush;

        var skipTrackBrush = new SolidColorBrush(isDark ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0x00, 0x00, 0x00));
        skipTrackBrush.Freeze();
        SkipProgressTrack.Background = skipTrackBrush;
        SkipProgressFill.Background = sungBrush;

        if (_isKaraokeLineActive)
        {
            UpdateKaraokeWordProgress(GetCurrentPlaybackPositionSeconds() + (SettingsManager.Current.TaskbarLyricsOffsetMs / 1000.0) + 0.05);
        }

        _popupWindow?.UpdateActiveLine(_lastActiveIndex, _sungBrush);
    }

    private static Color EnsureReadableCoverColor(Color color, bool isDark)
    {
        double luminance = ((0.299 * color.R) + (0.587 * color.G) + (0.114 * color.B)) / 255.0;
        if (isDark && luminance < 0.55)
        {
            double mix = Math.Clamp((0.68 - luminance) / 0.68, 0.25, 0.72);
            return Color.FromArgb(
                0xFF,
                (byte)Math.Round(color.R + ((255 - color.R) * mix)),
                (byte)Math.Round(color.G + ((255 - color.G) * mix)),
                (byte)Math.Round(color.B + ((255 - color.B) * mix)));
        }

        if (!isDark && luminance > 0.45)
        {
            double mix = Math.Clamp((luminance - 0.35) / 0.65, 0.25, 0.72);
            return Color.FromArgb(
                0xE4,
                (byte)Math.Round(color.R + ((0x1C - color.R) * mix)),
                (byte)Math.Round(color.G + ((0x1C - color.G) * mix)),
                (byte)Math.Round(color.B + ((0x1C - color.B) * mix)));
        }

        return Color.FromArgb(isDark ? (byte)0xFF : (byte)0xE4, color.R, color.G, color.B);
    }

    public void Stop()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(Stop);
            return;
        }

        StopSyncLoop();
        _wheelCommitTimer.Stop();
        _wheelPreviewIndex = -1;
        SkipProgressContainer.Visibility = Visibility.Collapsed;
        ClosePopup();
        CancelActiveFetch();
        _lyrics = null;
        _lastActiveIndex = -1;
        _lastSmtcUpdatedAt = default;
        _pendingSeekUntilTimestamp = 0;
        _seekRequestVersion++;
        _isKaraokeLineActive = false;
        _activeWords = null;
        _activeWordRuns = null;
        _activeLinePages = null;
        _lastActivePageIndex = -1;
        _upcomingLyricLineText = string.Empty;
        _displayedCurrentText = string.Empty;
        _displayedNextText = string.Empty;
        OutgoingLyricText.Text = string.Empty;
        CurrentLyricText.Text = string.Empty;
        NextLyricText.Text = string.Empty;
        ResetTransitionTransforms();
        SetHasVisibleLyrics(false);
    }

    private void ClearLyrics(bool resetTrackKey)
    {
        StopSyncLoop();
        _wheelCommitTimer.Stop();
        _wheelPreviewIndex = -1;
        SkipProgressContainer.Visibility = Visibility.Collapsed;
        ClosePopup();
        CancelActiveFetch();
        if (resetTrackKey)
        {
            _currentTrackKey = string.Empty;
            _currentTrackTitle = string.Empty;
            _currentTrackArtist = string.Empty;
        }

        _lyrics = null;
        _lastActiveIndex = -1;
        _lastSmtcUpdatedAt = default;
        _pendingSeekUntilTimestamp = 0;
        _seekRequestVersion++;
        _isKaraokeLineActive = false;
        _activeWords = null;
        _activeWordRuns = null;
        _activeLinePages = null;
        _lastActivePageIndex = -1;
        _upcomingLyricLineText = string.Empty;
        _displayedCurrentText = string.Empty;
        _displayedNextText = string.Empty;
        OutgoingLyricText.Text = string.Empty;
        CurrentLyricText.Text = string.Empty;
        NextLyricText.Text = string.Empty;
        ResetTransitionTransforms();
        SetHasVisibleLyrics(false);
    }

    private void CancelActiveFetch()
    {
        if (_fetchCts == null)
            return;

        try
        {
            _fetchCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        _fetchCts = null;
    }

    private void SetHasVisibleLyrics(bool visible)
    {
        if (HasVisibleLyrics == visible)
            return;

        HasVisibleLyrics = visible;
        LayoutInvalidated?.Invoke();
    }

    private void MainBorder_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!HasVisibleLyrics)
            return;

        WindowsThemeDetector.GetWindowsTheme(out _, out var systemTheme);
        bool isDark = systemTheme == WindowsThemeDetector.ThemeMode.Dark;

        SolidColorBrush targetBackgroundBrush;
        if (isDark)
        {
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(197, 255, 255, 255)) { Opacity = 0.075 };
            TopBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(93, 255, 255, 255)) { Opacity = 0.25 };
        }
        else
        {
            targetBackgroundBrush = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)) { Opacity = 0.6 };
            TopBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(93, 255, 255, 255)) { Opacity = 1 };
        }

        if (MainBorder.Background is not SolidColorBrush)
        {
            MainBorder.Background = new SolidColorBrush(Colors.Transparent);
            MainBorder.Background.Opacity = 0;
        }

        MainBorder.Background.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation
        {
            To = targetBackgroundBrush.Color,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });

        MainBorder.Background.BeginAnimation(SolidColorBrush.OpacityProperty, new DoubleAnimation
        {
            To = targetBackgroundBrush.Opacity,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void MainBorder_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!HasVisibleLyrics)
            return;

        MainBorder.Background?.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation
        {
            To = Colors.Transparent,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });

        MainBorder.Background?.BeginAnimation(SolidColorBrush.OpacityProperty, new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        });

        TopBorder.BorderBrush = Brushes.Transparent;
    }

    private void ContextMenuOffsetEarlier_Click(object sender, RoutedEventArgs e)
    {
        SettingsManager.Current.TaskbarLyricsOffsetMs = Math.Clamp(SettingsManager.Current.TaskbarLyricsOffsetMs - 250, -2000, 2000);
        SettingsManager.SaveSettings();
    }

    private void ContextMenuOffsetLater_Click(object sender, RoutedEventArgs e)
    {
        SettingsManager.Current.TaskbarLyricsOffsetMs = Math.Clamp(SettingsManager.Current.TaskbarLyricsOffsetMs + 250, -2000, 2000);
        SettingsManager.SaveSettings();
    }

    private void ContextMenuOffsetReset_Click(object sender, RoutedEventArgs e)
    {
        SettingsManager.Current.TaskbarLyricsOffsetMs = 0;
        SettingsManager.SaveSettings();
    }

    private void ContextMenuSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsWindow.ShowInstance("TaskbarLyricsPage");
    }

    private void MainBorder_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_lyrics == null || _lyrics.Lines.Count == 0 || !HasVisibleLyrics)
            return;

        e.Handled = true;
        int step = e.Delta < 0 ? 1 : -1;
        int baseIndex = _wheelPreviewIndex >= 0 ? _wheelPreviewIndex : _lastActiveIndex;
        int targetIndex = FindAdjacentSeekableLineIndex(baseIndex, step);
        if (targetIndex < 0)
            return;

        _wheelPreviewIndex = targetIndex;
        ShowWheelPreview(targetIndex, forward: step > 0);

        _wheelCommitTimer.Stop();
        _wheelCommitTimer.Start();
    }

    private void MainBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_lyrics == null || _lyrics.Lines.Count == 0 || !HasVisibleLyrics)
            return;

        // Clicking while scrubbing commits the previewed line immediately without opening the popup.
        if (_wheelCommitTimer.IsEnabled && _wheelPreviewIndex >= 0)
        {
            SeekToLineIndex(_wheelPreviewIndex);
            e.Handled = true;
            return;
        }

        if (_popupWindow != null)
        {
            ClosePopup();
            e.Handled = true;
            return;
        }

        // Prevent a click on the lyrics box that just dismissed the popup via Deactivated from reopening it.
        if ((DateTime.UtcNow - _lastPopupClosedUtc).TotalMilliseconds < 250)
            return;

        var popup = new TaskbarLyricsPopupWindow(
            _currentTrackTitle,
            _currentTrackArtist,
            _lyrics.Lines,
            _lastActiveIndex,
            GetEffectiveDurationSeconds(),
            _sungBrush,
            SeekToLineIndex);

        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_popupWindow, popup))
            {
                _popupWindow = null;
                _lastPopupClosedUtc = DateTime.UtcNow;
            }
        };

        Point topLeft = MainBorder.PointToScreen(new Point(0, 0));
        Point bottomRight = MainBorder.PointToScreen(new Point(MainBorder.ActualWidth, MainBorder.ActualHeight));
        Rect anchorRect = new(topLeft, bottomRight);
        popup.PositionRelativeTo(anchorRect, Width);

        _popupWindow = popup;
        popup.Show();
        popup.Activate();
        e.Handled = true;
    }

    private int FindAdjacentSeekableLineIndex(int baseIndex, int step)
    {
        if (_lyrics == null || _lyrics.Lines.Count == 0)
            return -1;

        var lines = _lyrics.Lines;
        int start = baseIndex < 0 ? (step > 0 ? 0 : lines.Count - 1) : baseIndex + step;

        for (int i = start; i >= 0 && i < lines.Count; i += step)
        {
            if (IsSeekableLine(lines[i]))
                return i;
        }

        // Clamp to the boundary seekable line if already at start/end.
        if (baseIndex >= 0 && baseIndex < lines.Count && IsSeekableLine(lines[baseIndex]))
            return baseIndex;

        if (step > 0)
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                if (IsSeekableLine(lines[i]))
                    return i;
            }
        }
        else
        {
            for (int i = 0; i < lines.Count; i++)
            {
                if (IsSeekableLine(lines[i]))
                    return i;
            }
        }

        return -1;
    }

    private static bool IsSeekableLine(LyricLine line) =>
        line.TimeSeconds < 9000 &&
        !string.IsNullOrWhiteSpace(line.Text) &&
        !LyricsService.IsInstrumentalNotice(line.Text.Trim());

    private void ShowWheelPreview(int targetIndex, bool forward)
    {
        if (_lyrics == null || targetIndex < 0 || targetIndex >= _lyrics.Lines.Count)
            return;

        string previousCurrentText = _displayedCurrentText;
        string previousNextText = _displayedNextText;
        var lines = _lyrics.Lines;
        var targetLine = lines[targetIndex];
        string currentText = targetLine.Text.Trim();

        string nextPreview = string.Empty;
        for (int j = targetIndex + 1; j < lines.Count; j++)
        {
            if (IsSeekableLine(lines[j]))
            {
                nextPreview = lines[j].Text.Trim();
                break;
            }
        }

        double duration = GetEffectiveDurationSeconds();
        string timestamp = duration > 0
            ? $"{FormatTimestamp(targetLine.TimeSeconds)} / {FormatTimestamp(duration)}"
            : FormatTimestamp(targetLine.TimeSeconds);
        string nextText = string.IsNullOrEmpty(nextPreview) ? timestamp : $"{timestamp}  ·  {nextPreview}";

        if (duration > 0)
        {
            double barWidth = ActualWidth > 0 ? ActualWidth : Width;
            SkipProgressFill.Width = Math.Max(0, barWidth * Math.Clamp(targetLine.TimeSeconds / duration, 0.0, 1.0));
            SkipProgressContainer.Visibility = Visibility.Visible;
        }
        else
        {
            SkipProgressContainer.Visibility = Visibility.Collapsed;
        }

        _isKaraokeLineActive = false;
        _activeWords = null;
        _activeWordRuns = null;
        _activeLinePages = null;
        _lastActivePageIndex = -1;

        CurrentLyricContainer.OpacityMask = null;
        CurrentLyricText.RenderTransform = Transform.Identity;
        CurrentLyricText.Inlines.Clear();
        CurrentLyricText.Text = currentText;
        CurrentLyricText.Foreground = _sungBrush;
        CurrentLyricText.Width = Math.Max(_textContainerWidth, 0);
        CurrentLyricText.TextTrimming = TextTrimming.CharacterEllipsis;

        NextLyricText.Text = nextText;
        NextLyricText.Width = Math.Max(_textContainerWidth, 0);

        _displayedCurrentText = currentText;
        _displayedNextText = nextText;

        if (SettingsManager.Current.TaskbarWidgetAnimated && !string.Equals(previousCurrentText, currentText, StringComparison.Ordinal))
        {
            AnimateLineTransition(previousCurrentText, forward, !string.Equals(previousNextText, nextText, StringComparison.Ordinal));
        }
        else
        {
            ResetTransitionTransforms();
        }
    }

    private void SeekToLineIndex(int lineIndex)
    {
        if (_lyrics == null || lineIndex < 0 || lineIndex >= _lyrics.Lines.Count)
            return;

        _wheelCommitTimer.Stop();
        _wheelPreviewIndex = -1;
        SkipProgressContainer.Visibility = Visibility.Collapsed;

        double targetSeconds = Math.Max(0, _lyrics.Lines[lineIndex].TimeSeconds - (SettingsManager.Current.TaskbarLyricsOffsetMs / 1000.0));
        int seekVersion = ++_seekRequestVersion;
        _pendingSeekTargetSeconds = targetSeconds;
        _pendingSeekIssuedUtc = DateTimeOffset.UtcNow;
        _pendingSeekUntilTimestamp = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 1.8);

        _playbackPosSeconds = targetSeconds;
        _anchorTimestamp = Stopwatch.GetTimestamp();
        _hasInitialSmtcSync = true;
        _lastActiveIndex = -1;

        RefreshCurrentLyric();
        _popupWindow?.UpdateActiveLine(lineIndex, _sungBrush, forceScroll: true);
        _ = ConfirmSeekAsync(targetSeconds, seekVersion);
    }

    private async Task ConfirmSeekAsync(double targetSeconds, int seekVersion)
    {
        bool ok = _mainWindow != null && await _mainWindow.SeekActiveMediaAsync(targetSeconds);
        if (seekVersion != _seekRequestVersion)
            return;

        if (!ok)
        {
            _pendingSeekUntilTimestamp = 0;
            _hasInitialSmtcSync = false;
            _mainWindow?.RefreshTaskbarPlaybackProgress();
            return;
        }

        await Task.Delay(200);
        if (seekVersion == _seekRequestVersion)
            _mainWindow?.RefreshTaskbarPlaybackProgress();
    }

    private double GetEffectiveDurationSeconds()
    {
        if (_trackDurationSeconds > 0)
            return _trackDurationSeconds;

        if (_lyrics?.Lines is { Count: > 0 } lines)
        {
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                if (IsSeekableLine(lines[i]))
                    return lines[i].TimeSeconds;
            }
        }

        return 0;
    }

    private static string FormatTimestamp(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.Hours > 0 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }
}