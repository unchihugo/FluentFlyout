// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

namespace FluentFlyoutWPF.Models;

public sealed record LyricWord(string Text, double TimeSeconds, double EndTimeSeconds = 0, bool IsBackground = false);

public sealed record LyricLine(double TimeSeconds, string Text, List<LyricWord>? Words = null)
{
    public bool HasWordTimings => Words is { Count: > 0 };
}

public sealed class LyricsResult
{
    public List<LyricLine> Lines { get; init; } = [];
    public bool IsSynced { get; init; }
    public string Provider { get; set; } = string.Empty;
    public double OriginalDurationSeconds { get; set; }
}
