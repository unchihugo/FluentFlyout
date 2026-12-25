// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyoutWPF.Models;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FluentFlyoutWPF.Classes.Services;

/// <summary>
/// Multi-provider synced lyrics fetcher ported from the user's terminal lyrics engine.
/// Waterfall order: Lyrics Plus -> Better Lyrics -> SimpMusic -> LRCLIB Exact -> LRCLIB Search -> KuGou.
/// </summary>
public sealed partial class LyricsService
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private const int MaxCacheEntries = 64;
    private const double KugouDurationToleranceSeconds = 8.0;
    private static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MirrorTimeout = TimeSpan.FromSeconds(3);

    private static readonly string[] LyricsPlusEndpoints =
    [
        "https://lyricsplus.atomix.one",
        "https://lyricsplus.binimum.org",
        "https://lyricsplus-seven.vercel.app",
        "https://lyrics-plus-backend.vercel.app",
        "https://lyricsplus.prjktla.workers.dev",
        "https://lyricsplus.prjktla.my.id"
    ];

    private static readonly byte[] KrcXorKey =
    [
        64, 71, 97, 119, 94, 50, 116, 71,
        81, 54, 49, 45, 206, 210, 110, 105
    ];

    private static int _preferredLyricsPlusIndex;

    private static readonly HttpClient HttpClient = CreateHttpClient();

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LyricsResult?> _cache = new(StringComparer.Ordinal);
    private readonly Queue<string> _cacheOrder = new();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FluentFlyout/1.0");
        return client;
    }

    public readonly record struct ParsedSongTitle(
        string BaseTitle,
        string VariationTag,
        string? VariationType,
        bool IsVariation);

    public async Task<LyricsResult?> FetchSyncedLyricsAsync(
        string title,
        string artist,
        double durationSeconds,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title) || title == "-")
            return null;

        string safeArtist = artist ?? string.Empty;
        int roundedDuration = durationSeconds > 0 ? (int)Math.Round(durationSeconds) : -1;
        string cacheKey = $"{title.Trim().ToLowerInvariant()}|{safeArtist.Trim().ToLowerInvariant()}|{roundedDuration}";

        lock (_cacheLock)
        {
            if (_cache.TryGetValue(cacheKey, out var cached))
            {
                Logger.Debug($"[Lyrics] Cache hit for '{title}' - '{safeArtist}'");
                return cached;
            }
        }

        var parsed = ParseSongTitle(title);
        string cleanedArtist = CleanArtist(safeArtist);
        bool hasDuration = durationSeconds > 0;

        Logger.Info($"[Lyrics] Requesting sync for: {title} [{(parsed.IsVariation ? parsed.VariationTag : "Standard")}]");

        LyricsResult? result = null;

        // 1. If it's a variation, attempt to find lyrics specifically for this variation first.
        if (parsed.IsVariation)
        {
            var varQueries = new List<(string Title, string Artist)>
            {
                (title, safeArtist),
                ($"{parsed.BaseTitle} ({parsed.VariationTag})", safeArtist),
                ($"{parsed.BaseTitle} - {parsed.VariationTag}", safeArtist),
                ($"{parsed.BaseTitle} ({parsed.VariationTag})", cleanedArtist),
                ($"{parsed.BaseTitle} - {parsed.VariationTag}", cleanedArtist)
            };

            if (parsed.VariationType == "sped up" &&
                !parsed.VariationTag.Contains("version", StringComparison.OrdinalIgnoreCase))
            {
                varQueries.Add(($"{parsed.BaseTitle} ({parsed.VariationTag} Version)", safeArtist));
            }

            result = await QueryProvidersAsync(
                DeduplicateQueries(varQueries),
                durationSeconds,
                isVarPhase: true,
                varType: parsed.VariationType,
                ct).ConfigureAwait(false);
        }

        // 2. If no variation match was found OR if it's a standard track, search for base song.
        if (result == null && !ct.IsCancellationRequested)
        {
            var baseQueries = new List<(string Title, string Artist)>
            {
                (parsed.BaseTitle, safeArtist),
                (parsed.BaseTitle, cleanedArtist)
            };

            if (!parsed.IsVariation && !string.Equals(title, parsed.BaseTitle, StringComparison.Ordinal))
            {
                baseQueries.Insert(0, (title, safeArtist));
            }

            result = await QueryProvidersAsync(
                DeduplicateQueries(baseQueries),
                durationSeconds,
                isVarPhase: false,
                varType: null,
                ct).ConfigureAwait(false);

            // Auto-scale timestamps if we fell back to base song for a sped up / slowed variation.
            if (result != null &&
                parsed.IsVariation &&
                parsed.VariationType is "sped up" or "slowed" &&
                hasDuration)
            {
                double origDur = result.OriginalDurationSeconds;
                if (origDur <= 0)
                {
                    var lastLine = result.Lines.LastOrDefault(l => l.TimeSeconds < 9000 && l.TimeSeconds > 10);
                    if (lastLine != null)
                        origDur = lastLine.TimeSeconds / 0.88;
                }

                if (origDur > 10)
                {
                    double factor = durationSeconds / origDur;
                    if (factor is >= 0.4 and <= 2.2 && (factor <= 0.95 || factor >= 1.05))
                    {
                        var scaledLines = ScaleLyrics(result.Lines, factor);
                        double speedRatio = 1.0 / factor;
                        string label = factor < 1
                            ? $"Sped Up {speedRatio:F2}x"
                            : $"Slowed {speedRatio:F2}x";
                        result = new LyricsResult
                        {
                            Lines = scaledLines,
                            IsSynced = result.IsSynced,
                            Provider = $"{result.Provider} (Auto-scaled {label})",
                            OriginalDurationSeconds = origDur
                        };
                        Logger.Debug($"[Lyrics] Scaled timestamps to fit: {label}");
                    }
                }
            }
        }

        if (ct.IsCancellationRequested)
            return null;

        if (result != null)
        {
            Logger.Info($"[Lyrics] Success via {result.Provider} ({result.Lines.Count} lines)");
        }
        else
        {
            Logger.Info($"[Lyrics] No synced lyrics found for '{title}' - '{safeArtist}'");
        }

        StoreInCache(cacheKey, result);
        return result;
    }

    private void StoreInCache(string key, LyricsResult? value)
    {
        lock (_cacheLock)
        {
            if (_cache.ContainsKey(key))
            {
                _cache[key] = value;
                return;
            }

            while (_cache.Count >= MaxCacheEntries && _cacheOrder.Count > 0)
            {
                string oldest = _cacheOrder.Dequeue();
                _cache.Remove(oldest);
            }

            _cache[key] = value;
            _cacheOrder.Enqueue(key);
        }
    }

    private static List<(string Title, string Artist)> DeduplicateQueries(List<(string Title, string Artist)> queries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<(string Title, string Artist)>();
        foreach (var q in queries)
        {
            if (string.IsNullOrWhiteSpace(q.Title))
                continue;

            string key = $"{q.Title}|{q.Artist}";
            if (seen.Add(key))
                unique.Add(q);
        }
        return unique;
    }

    private static async Task<LyricsResult?> QueryProvidersAsync(
        List<(string Title, string Artist)> queries,
        double durationSeconds,
        bool isVarPhase,
        string? varType,
        CancellationToken ct)
    {
        // 1. Lyrics Plus
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying Lyrics Plus ({qTitle})");
                var lpResult = await FetchWithTimeoutAsync(
                    token => FetchLyricsPlusAsync(qTitle, qArtist, durationSeconds, token),
                    "Lyrics Plus",
                    ct).ConfigureAwait(false);
                if (lpResult is { IsSynced: true, Lines.Count: > 2 })
                    return lpResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Lyrics Plus] Bypassed: {ex.Message}");
                if (ShouldStopProviderLoop(ex))
                    break;
            }
        }

        // 2. Better Lyrics
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying Better Lyrics ({qTitle})");
                var blResult = await FetchWithTimeoutAsync(
                    token => FetchBetterLyricsAsync(qTitle, qArtist, durationSeconds, token),
                    "Better Lyrics",
                    ct).ConfigureAwait(false);
                if (blResult is { IsSynced: true, Lines.Count: > 2 })
                    return blResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Better Lyrics] Bypassed: {ex.Message}");
                if (ShouldStopProviderLoop(ex))
                    break;
            }
        }

        // 3. NetEase Cloud Music YRC (word-synced)
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying NetEase YRC ({qTitle})");
                var neResult = await FetchWithTimeoutAsync(
                    token => FetchNetEaseYrcAsync(qTitle, qArtist, durationSeconds, token),
                    "NetEase YRC",
                    ct).ConfigureAwait(false);
                if (neResult is { IsSynced: true, Lines.Count: > 2 })
                    return neResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[NetEase YRC] Bypassed: {ex.Message}");
                if (ex is TimeoutException)
                    break;
            }
        }

        // 4. SimpMusic
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying SimpMusic ({qTitle})");
                var smResult = await FetchWithTimeoutAsync(
                    token => FetchSimpMusicAsync(qTitle, qArtist, token),
                    "SimpMusic",
                    ct).ConfigureAwait(false);
                if (smResult is { IsSynced: true, Lines.Count: > 2 })
                    return smResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[SimpMusic] Bypassed: {ex.Message}");
                if (ex is TimeoutException)
                    break;
            }
        }

        // 4. LRCLIB Exact
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying LRCLIB Exact ({qTitle})");
                var lrclibExact = await FetchWithTimeoutAsync(
                    token => FetchLrclibExactAsync(qTitle, qArtist, token),
                    "LRCLIB Exact",
                    ct).ConfigureAwait(false);
                if (lrclibExact is { IsSynced: true, Lines.Count: > 2 })
                    return lrclibExact;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[LRCLIB Exact] Bypassed: {ex.Message}");
                break;
            }
        }

        // 5. LRCLIB Search
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying LRCLIB Search ({qTitle})");
                var lrclibSearch = await FetchWithTimeoutAsync(
                    token => FetchLrclibSearchAsync(qTitle, qArtist, durationSeconds, isVarPhase, varType, token),
                    "LRCLIB Search",
                    ct).ConfigureAwait(false);
                if (lrclibSearch is { IsSynced: true, Lines.Count: > 2 })
                    return lrclibSearch;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[LRCLIB Search] Bypassed: {ex.Message}");
                break;
            }
        }

        // 6. KuGou
        foreach (var (qTitle, qArtist) in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Logger.Debug($"[Lyrics] Trying KuGou ({qTitle})");
                var kgResult = await FetchWithTimeoutAsync(
                    token => FetchKugouAsync(qTitle, qArtist, durationSeconds, token),
                    "KuGou",
                    ct).ConfigureAwait(false);
                if (kgResult is { IsSynced: true, Lines.Count: > 2 })
                    return kgResult;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[KuGou] Bypassed: {ex.Message}");
                break;
            }
        }

        return null;
    }

    private static bool ShouldStopProviderLoop(Exception ex)
    {
        if (ex is TimeoutException)
            return true;

        string msg = ex.Message;
        return msg.Contains("401", StringComparison.Ordinal) ||
               msg.Contains("403", StringComparison.Ordinal) ||
               msg.Contains("429", StringComparison.Ordinal) ||
               msg.Contains("50", StringComparison.Ordinal);
    }

    private static async Task<T?> FetchWithTimeoutAsync<T>(
        Func<CancellationToken, Task<T?>> action,
        string label,
        CancellationToken outerCt)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        timeoutCts.CancelAfter(ProviderTimeout);
        try
        {
            return await action(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            throw new TimeoutException($"{label} timed out after {ProviderTimeout.TotalSeconds:0.#}s");
        }
    }

    // -------------------------------------------------------------------------
    // Provider 1: Lyrics Plus (rotating mirrors)
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchLyricsPlusAsync(
        string title,
        string artist,
        double durationSeconds,
        CancellationToken ct)
    {
        var queryBuilder = new StringBuilder();
        queryBuilder.Append("title=").Append(Uri.EscapeDataString(title));
        queryBuilder.Append("&artist=").Append(Uri.EscapeDataString(artist));
        queryBuilder.Append("&source=").Append(Uri.EscapeDataString("apple,lyricsplus,musixmatch,spotify,musixmatch-word"));
        if (durationSeconds > 0)
            queryBuilder.Append("&duration=").Append((int)Math.Floor(durationSeconds));

        string queryStr = queryBuilder.ToString();
        int startIndex = Volatile.Read(ref _preferredLyricsPlusIndex);

        for (int attempt = 0; attempt < LyricsPlusEndpoints.Length; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            int index = (startIndex + attempt) % LyricsPlusEndpoints.Length;
            string endpoint = LyricsPlusEndpoints[index];
            string url = $"{endpoint}/v2/lyrics/get?{queryStr}";

            try
            {
                using var mirrorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                mirrorCts.CancelAfter(MirrorTimeout);

                using var response = await HttpClient.GetAsync(url, mirrorCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    Logger.Debug($"[Lyrics Plus] {endpoint} returned HTTP {(int)response.StatusCode}");
                    continue;
                }

                string json = await response.Content.ReadAsStringAsync(mirrorCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("lyrics", out var lyricsArray) || lyricsArray.ValueKind != JsonValueKind.Array || lyricsArray.GetArrayLength() == 0)
                    continue;

                string type = GetString(root, "type");
                bool isSynced = string.Equals(type, "Word", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(type, "Line", StringComparison.OrdinalIgnoreCase);
                if (!isSynced)
                    continue;

                var lines = new List<LyricLine> { new(0, " ") };
                foreach (var item in lyricsArray.EnumerateArray())
                {
                    string text = GetString(item, "text");
                    if (string.IsNullOrWhiteSpace(text))
                        continue;

                    double lineTimeSec = GetDouble(item, "time") / 1000.0;
                    List<LyricWord>? words = null;

                    if (item.TryGetProperty("syllabus", out var syllabus) && syllabus.ValueKind == JsonValueKind.Array)
                    {
                        words = [];
                        foreach (var syl in syllabus.EnumerateArray())
                        {
                            double wStart = GetDouble(syl, "time") / 1000.0;
                            double wDur = GetDouble(syl, "duration") / 1000.0;
                            double wEnd = wDur > 0 ? wStart + wDur : 0;
                            words.Add(new LyricWord(GetString(syl, "text"), wStart, wEnd));
                        }
                    }

                    lines.Add(new LyricLine(lineTimeSec, text, words));
                }

                if (lines.Count <= 1)
                    continue;

                lines.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
                lines.Add(new LyricLine(9999, " "));

                double origDuration = GetDouble(root, "duration");
                if (origDuration > 1000)
                    origDuration /= 1000.0;

                Volatile.Write(ref _preferredLyricsPlusIndex, index);
                return new LyricsResult
                {
                    Lines = lines,
                    IsSynced = true,
                    Provider = $"Lyrics Plus ({new Uri(endpoint).Host})",
                    OriginalDurationSeconds = origDuration
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Lyrics Plus] Mirror {endpoint} failed: {ex.Message}");
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Provider 2: Better Lyrics
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchBetterLyricsAsync(
        string title,
        string artist,
        double durationSeconds,
        CancellationToken ct)
    {
        var query = new StringBuilder("https://lyrics-api.boidu.dev/getLyrics?");
        query.Append("s=").Append(Uri.EscapeDataString(title));
        query.Append("&a=").Append(Uri.EscapeDataString(artist));
        if (durationSeconds > 0)
            query.Append("&d=").Append((int)Math.Floor(durationSeconds));

        using var response = await HttpClient.GetAsync(query.ToString(), ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        double origDuration = GetDouble(root, "duration");

        string ttml = GetString(root, "ttml");
        if (!string.IsNullOrWhiteSpace(ttml))
        {
            var lines = ParseTtml(ttml);
            if (lines.Count > 2)
            {
                return new LyricsResult
                {
                    Lines = lines,
                    IsSynced = true,
                    Provider = "Better Lyrics",
                    OriginalDurationSeconds = origDuration
                };
            }
        }

        string lrc = GetString(root, "lyrics");
        if (!string.IsNullOrWhiteSpace(lrc))
        {
            var lines = ParseLrc(lrc);
            if (lines.Count > 2)
            {
                return new LyricsResult
                {
                    Lines = lines,
                    IsSynced = true,
                    Provider = "Better Lyrics",
                    OriginalDurationSeconds = origDuration
                };
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Provider 3: SimpMusic
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchSimpMusicAsync(
        string title,
        string artist,
        CancellationToken ct)
    {
        string query = $"{title} {artist}".Trim();
        string searchUrl = $"https://api-lyrics.simpmusic.org/v1/search?q={Uri.EscapeDataString(query)}&limit=5";

        using var response = await HttpClient.GetAsync(searchUrl, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");

        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("success", out var successProp) || !successProp.GetBoolean())
            return null;

        if (!root.TryGetProperty("data", out var dataArray) || dataArray.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var candidate in dataArray.EnumerateArray())
        {
            string candidateArtist = GetString(candidate, "artistName");
            if (string.IsNullOrWhiteSpace(candidateArtist) || !IsArtistMatch(candidateArtist, artist))
                continue;

            double candidateDuration = GetDouble(candidate, "durationSeconds");
            string syncedLyrics = GetString(candidate, "syncedLyrics");
            if (!string.IsNullOrWhiteSpace(syncedLyrics))
            {
                var lines = ParseLrc(syncedLyrics);
                if (lines.Count > 2)
                {
                    return new LyricsResult
                    {
                        Lines = lines,
                        IsSynced = true,
                        Provider = "SimpMusic",
                        OriginalDurationSeconds = candidateDuration
                    };
                }
            }

            string videoId = GetString(candidate, "videoId");
            if (string.IsNullOrWhiteSpace(videoId))
                videoId = GetString(candidate, "id");
            if (string.IsNullOrWhiteSpace(videoId))
                continue;

            try
            {
                string detailUrl = $"https://api-lyrics.simpmusic.org/v1/{Uri.EscapeDataString(videoId)}";
                using var detailRes = await HttpClient.GetAsync(detailUrl, ct).ConfigureAwait(false);
                if (!detailRes.IsSuccessStatusCode)
                    continue;

                string detailJson = await detailRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var detailDoc = JsonDocument.Parse(detailJson);
                var detailRoot = detailDoc.RootElement;
                if (!detailRoot.TryGetProperty("success", out var dSuccess) || !dSuccess.GetBoolean())
                    continue;

                if (!detailRoot.TryGetProperty("data", out var dData))
                    continue;

                JsonElement detailItem;
                if (dData.ValueKind == JsonValueKind.Array)
                {
                    if (dData.GetArrayLength() == 0)
                        continue;
                    detailItem = dData[0];
                }
                else if (dData.ValueKind == JsonValueKind.Object)
                {
                    detailItem = dData;
                }
                else
                {
                    continue;
                }

                string detailSynced = GetString(detailItem, "syncedLyrics");
                if (!string.IsNullOrWhiteSpace(detailSynced))
                {
                    var lines = ParseLrc(detailSynced);
                    if (lines.Count > 2)
                    {
                        double dDuration = GetDouble(detailItem, "durationSeconds");
                        return new LyricsResult
                        {
                            Lines = lines,
                            IsSynced = true,
                            Provider = "SimpMusic",
                            OriginalDurationSeconds = dDuration > 0 ? dDuration : candidateDuration
                        };
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[SimpMusic] Failed detail fetch for {videoId}: {ex.Message}");
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Provider 3: NetEase Cloud Music YRC (word-synced)
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchNetEaseYrcAsync(
        string title,
        string artist,
        double durationSeconds,
        CancellationToken ct)
    {
        string query = $"{title} {artist}".Trim();
        string searchUrl = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&limit=5";

        using var searchReq = new HttpRequestMessage(HttpMethod.Get, searchUrl);
        searchReq.Headers.Referrer = new Uri("https://music.163.com/");

        using var searchRes = await HttpClient.SendAsync(searchReq, ct).ConfigureAwait(false);
        if (!searchRes.IsSuccessStatusCode)
            return null;

        string searchJson = await searchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var searchDoc = JsonDocument.Parse(searchJson);
        if (!searchDoc.RootElement.TryGetProperty("result", out var resultElem) ||
            !resultElem.TryGetProperty("songs", out var songsArray) ||
            songsArray.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        long matchedId = 0;
        double matchedDurationSec = 0;

        foreach (var song in songsArray.EnumerateArray())
        {
            string songArtist = string.Empty;
            if (song.TryGetProperty("artists", out var artistsArray) && artistsArray.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in artistsArray.EnumerateArray())
                {
                    string name = GetString(a, "name");
                    if (!string.IsNullOrWhiteSpace(name))
                        names.Add(name);
                }
                songArtist = string.Join(", ", names);
            }

            if (!string.IsNullOrWhiteSpace(artist) && !IsArtistMatch(songArtist, artist))
                continue;

            double songDurSec = GetDouble(song, "duration") / 1000.0;
            if (durationSeconds > 0 && songDurSec > 0 && Math.Abs(songDurSec - durationSeconds) > 10)
                continue;

            if (song.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out long id))
            {
                matchedId = id;
                matchedDurationSec = songDurSec;
                break;
            }
        }

        if (matchedId <= 0)
            return null;

        string lyricUrl = $"https://music.163.com/api/song/lyric?id={matchedId}&lv=1&yv=1&tv=1";
        using var lyricReq = new HttpRequestMessage(HttpMethod.Get, lyricUrl);
        lyricReq.Headers.Referrer = new Uri("https://music.163.com/");

        using var lyricRes = await HttpClient.SendAsync(lyricReq, ct).ConfigureAwait(false);
        if (!lyricRes.IsSuccessStatusCode)
            return null;

        string lyricJson = await lyricRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var lyricDoc = JsonDocument.Parse(lyricJson);
        if (!lyricDoc.RootElement.TryGetProperty("yrc", out var yrcElem))
            return null;

        string yrcString = GetString(yrcElem, "lyric");
        if (string.IsNullOrWhiteSpace(yrcString))
            return null;

        var lines = ParseYrc(yrcString);
        if (lines.Count <= 2)
            return null;

        return new LyricsResult
        {
            Lines = lines,
            IsSynced = true,
            Provider = "NetEase YRC",
            OriginalDurationSeconds = matchedDurationSec
        };
    }

    // -------------------------------------------------------------------------
    // Provider 4: LRCLIB Exact
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchLrclibExactAsync(
        string title,
        string artist,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/get?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        using var response = await HttpClient.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string foundArtist = GetString(root, "artistName");
        if (!string.IsNullOrWhiteSpace(foundArtist) && !IsArtistMatch(foundArtist, artist))
            return null;

        string syncedLyrics = GetString(root, "syncedLyrics");
        if (string.IsNullOrWhiteSpace(syncedLyrics))
            return null;

        var lines = ParseLrc(syncedLyrics);
        if (lines.Count <= 2)
            return null;

        return new LyricsResult
        {
            Lines = lines,
            IsSynced = true,
            Provider = "LRCLIB",
            OriginalDurationSeconds = GetDouble(root, "duration")
        };
    }

    // -------------------------------------------------------------------------
    // Provider 5: LRCLIB Search
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchLrclibSearchAsync(
        string title,
        string artist,
        double durationSeconds,
        bool isVarPhase,
        string? varType,
        CancellationToken ct)
    {
        string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(title)}";
        using var response = await HttpClient.GetAsync(url, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        var bestMatch = PickBestLrclibMatch(doc.RootElement, title, artist, durationSeconds, isVarPhase, varType);
        if (bestMatch == null)
            return null;

        var match = bestMatch.Value;
        bool hasDuration = durationSeconds > 0;
        double matchDuration = GetDouble(match, "duration");

        if (isVarPhase)
        {
            string tName = GetString(match, "trackName").ToLowerInvariant();
            bool matchesVar = MatchesVariationType(tName, varType);
            bool matchesDur = hasDuration && matchDuration > 0 && Math.Abs(matchDuration - durationSeconds) <= 10;
            if (!matchesVar && !matchesDur)
                return null;
        }

        string syncedLyrics = GetString(match, "syncedLyrics");
        if (string.IsNullOrWhiteSpace(syncedLyrics))
            return null;

        var lines = ParseLrc(syncedLyrics);
        if (lines.Count <= 2)
            return null;

        return new LyricsResult
        {
            Lines = lines,
            IsSynced = true,
            Provider = "LRCLIB",
            OriginalDurationSeconds = matchDuration
        };
    }

    // -------------------------------------------------------------------------
    // Provider 6: KuGou
    // -------------------------------------------------------------------------
    private static async Task<LyricsResult?> FetchKugouAsync(
        string title,
        string artist,
        double durationSeconds,
        CancellationToken ct)
    {
        string normTitle = NormalizeKugouText(title);
        string normArtist = NormalizeKugouText(artist);
        string keyword = $"{normTitle} {normArtist}".Trim();

        string searchUrl = $"https://mobileservice.kugou.com/api/v3/search/song?version=9108&plat=0&pagesize=8&showtype=0&keyword={Uri.EscapeDataString(keyword)}";
        using var searchRes = await HttpClient.GetAsync(searchUrl, ct).ConfigureAwait(false);
        if (!searchRes.IsSuccessStatusCode)
            return null;

        string searchJson = await searchRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var searchDoc = JsonDocument.Parse(searchJson);

        string? targetHash = null;
        double matchedDuration = -1;

        if (searchDoc.RootElement.TryGetProperty("data", out var dataElem) &&
            dataElem.TryGetProperty("info", out var infoArray) &&
            infoArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var song in infoArray.EnumerateArray())
            {
                string singer = GetString(song, "singername");
                if (!string.IsNullOrWhiteSpace(singer) && !IsArtistMatch(singer, artist))
                    continue;

                double songDuration = GetDouble(song, "duration");
                if (durationSeconds <= 0 || Math.Abs(songDuration - durationSeconds) <= KugouDurationToleranceSeconds)
                {
                    targetHash = GetString(song, "hash");
                    matchedDuration = songDuration;
                    break;
                }
            }
        }

        string? candidateId = null;
        string? candidateAccessKey = null;
        double candidateDuration = -1;

        // Fetch lyrics candidate using hash
        if (!string.IsNullOrWhiteSpace(targetHash))
        {
            string hashUrl = $"https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&hash={Uri.EscapeDataString(targetHash)}";
            using var hashRes = await HttpClient.GetAsync(hashUrl, ct).ConfigureAwait(false);
            if (hashRes.IsSuccessStatusCode)
            {
                string hashJson = await hashRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var hashDoc = JsonDocument.Parse(hashJson);
                if (hashDoc.RootElement.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array &&
                    candidates.GetArrayLength() > 0)
                {
                    var c = candidates[0];
                    candidateId = GetString(c, "id");
                    candidateAccessKey = GetString(c, "accesskey");
                    candidateDuration = GetDouble(c, "duration");
                }
            }
        }

        // Fallback: Fetch lyrics candidate using keyword
        if (string.IsNullOrWhiteSpace(candidateId) || string.IsNullOrWhiteSpace(candidateAccessKey))
        {
            string fbUrl = $"https://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword={Uri.EscapeDataString(keyword)}";
            if (durationSeconds > 0)
                fbUrl += $"&duration={(int)Math.Floor(durationSeconds * 1000)}";

            using var fbRes = await HttpClient.GetAsync(fbUrl, ct).ConfigureAwait(false);
            if (fbRes.IsSuccessStatusCode)
            {
                string fbJson = await fbRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var fbDoc = JsonDocument.Parse(fbJson);
                if (fbDoc.RootElement.TryGetProperty("candidates", out var candidates) &&
                    candidates.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in candidates.EnumerateArray())
                    {
                        string singer = GetString(c, "singer");
                        if (IsArtistMatch(singer, artist))
                        {
                            candidateId = GetString(c, "id");
                            candidateAccessKey = GetString(c, "accesskey");
                            candidateDuration = GetDouble(c, "duration");
                            break;
                        }
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(candidateId) || string.IsNullOrWhiteSpace(candidateAccessKey))
            return null;

        double origDuration = matchedDuration > 0 ? matchedDuration : candidateDuration;
        if (origDuration > 1000)
            origDuration /= 1000.0;

        // Try word-synced KRC format first.
        try
        {
            string krcUrl = $"https://lyrics.kugou.com/download?fmt=krc&charset=utf8&client=pc&ver=1&id={Uri.EscapeDataString(candidateId)}&accesskey={Uri.EscapeDataString(candidateAccessKey)}";
            using var krcRes = await HttpClient.GetAsync(krcUrl, ct).ConfigureAwait(false);
            if (krcRes.IsSuccessStatusCode)
            {
                string krcJson = await krcRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var krcDoc = JsonDocument.Parse(krcJson);
                string krcBase64 = GetString(krcDoc.RootElement, "content");
                if (!string.IsNullOrWhiteSpace(krcBase64))
                {
                    string? rawKrc = DecodeKrc(krcBase64);
                    if (!string.IsNullOrWhiteSpace(rawKrc))
                    {
                        var krcLines = ParseKrc(rawKrc);
                        if (krcLines.Count > 2)
                        {
                            return new LyricsResult
                            {
                                Lines = krcLines,
                                IsSynced = true,
                                Provider = "KuGou KRC",
                                OriginalDurationSeconds = origDuration
                            };
                        }
                        if (IsInstrumentalNotice(rawKrc))
                        {
                            return CreateInstrumentalResult("KuGou", origDuration);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[KuGou KRC] Falling back to LRC: {ex.Message}");
        }

        // Fall back to line-synced LRC.
        string dlUrl = $"https://lyrics.kugou.com/download?fmt=lrc&charset=utf8&client=pc&ver=1&id={Uri.EscapeDataString(candidateId)}&accesskey={Uri.EscapeDataString(candidateAccessKey)}";
        using var dlRes = await HttpClient.GetAsync(dlUrl, ct).ConfigureAwait(false);
        if (!dlRes.IsSuccessStatusCode)
            return null;

        string dlJson = await dlRes.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var dlDoc = JsonDocument.Parse(dlJson);
        string contentBase64 = GetString(dlDoc.RootElement, "content");
        if (string.IsNullOrWhiteSpace(contentBase64))
            return null;

        string rawLrc = Encoding.UTF8.GetString(Convert.FromBase64String(contentBase64));
        string filtered = FilterKugouLrc(rawLrc);
        var lines = ParseLrc(filtered);
        if (lines.Count > 2)
        {
            return new LyricsResult
            {
                Lines = lines,
                IsSynced = true,
                Provider = "KuGou",
                OriginalDurationSeconds = origDuration
            };
        }

        if (IsInstrumentalNotice(rawLrc))
            return CreateInstrumentalResult("KuGou", origDuration);

        return null;
    }

    private static LyricsResult CreateInstrumentalResult(string provider, double origDuration) => new()
    {
        Lines =
        [
            new(0, " "),
            new(0.1, "纯音乐，请欣赏"),
            new(9999, " ")
        ],
        IsSynced = true,
        Provider = provider,
        OriginalDurationSeconds = origDuration
    };

    public static bool IsInstrumentalNotice(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        if (text.Contains("纯音乐", StringComparison.Ordinal) ||
            text.Contains("純音樂", StringComparison.Ordinal) ||
            text.Contains("请欣赏", StringComparison.Ordinal) ||
            text.Contains("請欣賞", StringComparison.Ordinal) ||
            text.Contains("没有填词", StringComparison.Ordinal) ||
            text.Contains("沒有填詞", StringComparison.Ordinal) ||
            text.Contains("暂无歌词", StringComparison.Ordinal) ||
            text.Contains("暫無歌詞", StringComparison.Ordinal))
        {
            return true;
        }

        string stripped = text.Trim().Trim('[', ']', '(', ')', '♪', ' ', '\t', '\r', '\n');
        return string.Equals(stripped, "instrumental", StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Parsing, matching & normalization helpers
    // -------------------------------------------------------------------------
    public static ParsedSongTitle ParseSongTitle(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return new ParsedSongTitle(string.Empty, string.Empty, null, false);

        string text = rawTitle.Trim();

        // Remove streaming & video metadata junk
        text = JunkBracketRegex().Replace(text, "").Trim();
        text = JunkHyphenRegex().Replace(text, "").Trim();

        // Remove remaster, deluxe, anniversary, and release edition tags
        text = RemasterBracketRegex().Replace(text, "").Trim();
        text = RemasterHyphenRegex().Replace(text, "").Trim();

        // Strip featured artists
        text = FeatBracketRegex().Replace(text, "").Trim();
        text = FeatHyphenRegex().Replace(text, "").Trim();

        string variationTag = string.Empty;
        string? variationType = null;
        bool isVariation = false;

        var bracketMatch = VariationBracketRegex().Match(text);
        var hyphenMatch = VariationHyphenRegex().Match(text);

        string matchedTagStr = string.Empty;
        if (bracketMatch.Success)
            matchedTagStr = bracketMatch.Groups[1].Value.Trim();
        else if (hyphenMatch.Success)
            matchedTagStr = hyphenMatch.Groups[1].Value.Trim();

        if (!string.IsNullOrEmpty(matchedTagStr))
        {
            isVariation = true;
            variationTag = matchedTagStr;
            if (SpeedUpRegex().IsMatch(matchedTagStr))
                variationType = "sped up";
            else if (SlowedRegex().IsMatch(matchedTagStr))
                variationType = "slowed";
            else if (OtherVariationRegex().IsMatch(matchedTagStr))
                variationType = "other";
        }

        string baseTitle = text;
        if (bracketMatch.Success)
            baseTitle = baseTitle.Replace(bracketMatch.Value, "", StringComparison.Ordinal);
        if (hyphenMatch.Success)
            baseTitle = baseTitle.Replace(hyphenMatch.Value, "", StringComparison.Ordinal);

        baseTitle = EmptyBracketsRegex().Replace(baseTitle, "");
        baseTitle = MultiSpaceRegex().Replace(baseTitle, " ").Trim();

        return new ParsedSongTitle(
            string.IsNullOrEmpty(baseTitle) ? text : baseTitle,
            variationTag,
            variationType,
            isVariation);
    }

    public static string CleanArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
            return string.Empty;

        string[] parts = ArtistSplitRegex().Split(artist);
        return parts.Length > 0 ? parts[0].Trim() : artist.Trim();
    }

    public static bool IsArtistMatch(string artist1, string artist2)
    {
        if (string.IsNullOrWhiteSpace(artist1) || string.IsNullOrWhiteSpace(artist2))
            return false;

        string a1 = NormalizeArtist(artist1);
        string a2 = NormalizeArtist(artist2);
        if (a1 == a2)
            return true;

        var parts1 = ArtistTokenSplitRegex().Split(a1).Select(s => s.Trim()).Where(s => s.Length >= 2).ToList();
        var parts2 = ArtistTokenSplitRegex().Split(a2).Select(s => s.Trim()).Where(s => s.Length >= 2).ToList();

        foreach (var p1 in parts1)
        {
            foreach (var p2 in parts2)
            {
                if (p1 == p2 || p1.Contains(p2, StringComparison.Ordinal) || p2.Contains(p1, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static string NormalizeArtist(string s)
    {
        string result = s.ToLowerInvariant()
            .Replace("'", "")
            .Replace("’", "")
            .Replace("`", "");
        result = ArtistPunctuationRegex().Replace(result, " ");
        return MultiSpaceRegex().Replace(result, " ").Trim();
    }

    private static string NormalizeKugouText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        string normalized = text
            .Replace(", ", "、", StringComparison.Ordinal)
            .Replace(" & ", "、", StringComparison.Ordinal)
            .Replace(" and ", "、", StringComparison.OrdinalIgnoreCase)
            .Replace(".", "", StringComparison.Ordinal)
            .Replace("和", "、", StringComparison.Ordinal);

        return MultiSpaceRegex().Replace(normalized, " ").Trim();
    }

    private static string FilterKugouLrc(string lrcString)
    {
        var accepted = KugouAcceptedLineRegex();
        var banned = KugouBannedLineRegex();

        var filtered = lrcString
            .Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(line => accepted.IsMatch(line) && !banned.IsMatch(line));

        return string.Join('\n', filtered);
    }

    private static JsonElement? PickBestLrclibMatch(
        JsonElement results,
        string queryTitle,
        string queryArtist,
        double actualDuration,
        bool isVariation,
        string? variationType)
    {
        string qT = queryTitle.Trim().ToLowerInvariant();
        string qA = queryArtist.Trim().ToLowerInvariant();

        JsonElement? bestTrack = null;
        int bestScore = int.MinValue;

        foreach (var track in results.EnumerateArray())
        {
            string artistName = GetString(track, "artistName");
            if (string.IsNullOrWhiteSpace(artistName) || !IsArtistMatch(artistName, qA))
                continue;

            int score = 0;
            string tName = GetString(track, "trackName").Trim().ToLowerInvariant();
            string aName = artistName.Trim().ToLowerInvariant();

            string syncedLyrics = GetString(track, "syncedLyrics");
            string plainLyrics = GetString(track, "plainLyrics");

            if (!string.IsNullOrWhiteSpace(syncedLyrics))
                score += 100;
            else if (!string.IsNullOrWhiteSpace(plainLyrics))
                score += 10;
            else
                continue;

            if (aName == qA)
                score += 40;
            else if (aName.Contains(qA, StringComparison.Ordinal) || qA.Contains(aName, StringComparison.Ordinal))
                score += 25;

            if (isVariation)
            {
                if (MatchesVariationType(tName, variationType))
                    score += 160;
                else
                    score -= 60;
            }

            double trackDuration = GetDouble(track, "duration");
            if (actualDuration > 0 && trackDuration > 0)
            {
                double diff = Math.Abs(trackDuration - actualDuration);
                if (diff <= 3) score += 120;
                else if (diff <= 6) score += 80;
                else if (diff <= 10) score += 40;
                else if (diff <= 20) score += 10;
                else if (diff > 30) score -= isVariation ? 90 : 30;
            }

            if (tName == qT)
                score += 50;
            else if (tName.Contains(qT, StringComparison.Ordinal) || qT.Contains(tName, StringComparison.Ordinal))
                score += 25;

            if (score > bestScore)
            {
                bestScore = score;
                bestTrack = track;
            }
        }

        return bestTrack;
    }

    private static bool MatchesVariationType(string lowerTrackName, string? variationType)
    {
        if (string.IsNullOrEmpty(variationType))
            return false;

        if (lowerTrackName.Contains(variationType, StringComparison.Ordinal))
            return true;

        if (variationType == "sped up")
        {
            return lowerTrackName.Contains("speed up", StringComparison.Ordinal) ||
                   lowerTrackName.Contains("speedup", StringComparison.Ordinal) ||
                   lowerTrackName.Contains("nightcore", StringComparison.Ordinal) ||
                   lowerTrackName.Contains("fast", StringComparison.Ordinal);
        }

        if (variationType == "slowed")
        {
            return lowerTrackName.Contains("reverb", StringComparison.Ordinal) ||
                   lowerTrackName.Contains("daycore", StringComparison.Ordinal) ||
                   lowerTrackName.Contains("slow", StringComparison.Ordinal);
        }

        return false;
    }

    public static List<LyricLine> ParseLrc(string lrcString)
    {
        var result = new List<LyricLine> { new(0, " ") };
        var timeRegex = LrcTimeRegex();

        foreach (string rawLine in lrcString.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            var matches = timeRegex.Matches(line);
            if (matches.Count == 0)
                continue;

            string text = timeRegex.Replace(line, "").Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            foreach (Match match in matches)
            {
                if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) &&
                    double.TryParse(match.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                {
                    result.Add(new LyricLine((min * 60) + sec, text));
                }
            }
        }

        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        result.Add(new LyricLine(9999, " "));
        return result;
    }

    private static List<LyricLine> ParseTtml(string ttmlString)
    {
        var result = new List<LyricLine> { new(0, " ") };
        var doc = XDocument.Parse(ttmlString, LoadOptions.PreserveWhitespace);
        XNamespace ttm = "http://www.w3.org/ns/ttml#metadata";

        foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            string fullLineText = p.Value;
            string? lineBegin = p.Attribute("begin")?.Value;
            if (string.IsNullOrWhiteSpace(lineBegin) || string.IsNullOrWhiteSpace(fullLineText))
                continue;

            var words = new List<LyricWord>();
            void CollectSpans(XElement element, bool isBackground)
            {
                foreach (var node in element.Nodes())
                {
                    if (node is XElement child && child.Name.LocalName == "span")
                    {
                        string? role = child.Attribute(ttm + "role")?.Value ?? child.Attribute("role")?.Value;
                        bool isBg = isBackground || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase);
                        string? begin = child.Attribute("begin")?.Value;

                        if (!string.IsNullOrWhiteSpace(begin))
                        {
                            string? end = child.Attribute("end")?.Value;
                            double endSec = !string.IsNullOrWhiteSpace(end) ? ParseTtmlTimeToSeconds(end) : 0;
                            words.Add(new LyricWord(child.Value, ParseTtmlTimeToSeconds(begin), endSec, isBg));
                        }
                        else
                        {
                            CollectSpans(child, isBg);
                        }
                    }
                    else if (node is XText textNode && words.Count > 0)
                    {
                        string rawText = textNode.Value;
                        string normalized = rawText.Contains('\n') || rawText.Contains('\r') || rawText.Contains('\t')
                            ? (string.IsNullOrWhiteSpace(rawText) ? " " : MultiSpaceRegex().Replace(rawText, " "))
                            : rawText;

                        var last = words[^1];
                        words[^1] = last with { Text = last.Text + normalized };
                    }
                }
            }

            CollectSpans(p, false);
            if (words.Count > 0)
            {
                var last = words[^1];
                words[^1] = last with { Text = last.Text.TrimEnd() };
            }

            result.Add(new LyricLine(ParseTtmlTimeToSeconds(lineBegin), fullLineText.Trim(), words));
        }

        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        result.Add(new LyricLine(9999, " "));
        return result;
    }

    private static List<LyricLine> ParseYrc(string yrcString)
    {
        var result = new List<LyricLine> { new(0, " ") };
        var lineRegex = BracketMsLineRegex();
        var wordRegex = YrcWordRegex();

        foreach (string rawLine in yrcString.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            if (line.StartsWith('{'))
                continue;

            var lineMatch = lineRegex.Match(line);
            if (!lineMatch.Success)
                continue;

            if (!double.TryParse(lineMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double lineStartMs))
                continue;

            string body = lineMatch.Groups[3].Value;
            var words = new List<LyricWord>();
            var lineText = new StringBuilder();

            foreach (Match wm in wordRegex.Matches(body))
            {
                if (!double.TryParse(wm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double wordStartMs) ||
                    !double.TryParse(wm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double wordDurMs))
                    continue;

                string text = wm.Groups[3].Value;
                if (text.Length == 0)
                    continue;

                double startSec = wordStartMs / 1000.0;
                double endSec = (wordStartMs + wordDurMs) / 1000.0;
                words.Add(new LyricWord(text, startSec, endSec));
                lineText.Append(text);
            }

            string fullText = lineText.ToString().Trim();
            if (string.IsNullOrWhiteSpace(fullText))
                continue;

            result.Add(new LyricLine(lineStartMs / 1000.0, fullText, words.Count > 0 ? words : null));
        }

        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        result.Add(new LyricLine(9999, " "));
        return result;
    }

    private static string? DecodeKrc(string base64Content)
    {
        byte[] raw = Convert.FromBase64String(base64Content);
        if (raw.Length <= 4 || raw[0] != 'k' || raw[1] != 'r' || raw[2] != 'c' || raw[3] != '1')
            return null;

        byte[] payload = new byte[raw.Length - 4];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(raw[i + 4] ^ KrcXorKey[i % KrcXorKey.Length]);
        }

        using var input = new MemoryStream(payload);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static List<LyricLine> ParseKrc(string krcString)
    {
        var result = new List<LyricLine> { new(0, " ") };
        var lineRegex = BracketMsLineRegex();
        var wordRegex = KrcWordRegex();

        foreach (string rawLine in krcString.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r').Trim();
            var lineMatch = lineRegex.Match(line);
            if (!lineMatch.Success)
                continue;

            if (!double.TryParse(lineMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double lineStartMs))
                continue;

            string body = lineMatch.Groups[3].Value;
            var words = new List<LyricWord>();
            var lineText = new StringBuilder();

            foreach (Match wm in wordRegex.Matches(body))
            {
                if (!double.TryParse(wm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double offsetMs) ||
                    !double.TryParse(wm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double wordDurMs))
                    continue;

                string text = wm.Groups[3].Value;
                if (text.Length == 0)
                    continue;

                double startSec = (lineStartMs + offsetMs) / 1000.0;
                double endSec = startSec + (wordDurMs / 1000.0);
                words.Add(new LyricWord(text, startSec, endSec));
                lineText.Append(text);
            }

            string fullText = lineText.ToString().Trim();
            if (string.IsNullOrWhiteSpace(fullText))
                continue;

            result.Add(new LyricLine(lineStartMs / 1000.0, fullText, words.Count > 0 ? words : null));
        }

        result.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        result.Add(new LyricLine(9999, " "));
        return result;
    }

    private static double ParseTtmlTimeToSeconds(string timeStr)
    {
        if (string.IsNullOrWhiteSpace(timeStr))
            return 0;

        string[] parts = timeStr.Split(':');
        if (parts.Length == 3)
        {
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double h);
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m);
            double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s);
            return (h * 3600) + (m * 60) + s;
        }
        if (parts.Length == 2)
        {
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double m);
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double s);
            return (m * 60) + s;
        }

        double.TryParse(timeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec);
        return sec;
    }

    private static List<LyricLine> ScaleLyrics(List<LyricLine> lines, double factor)
    {
        if (factor <= 0 || Math.Abs(factor - 1.0) < 0.03)
            return lines;

        var scaled = new List<LyricLine>(lines.Count);
        foreach (var line in lines)
        {
            if (line.TimeSeconds <= 0 || line.TimeSeconds >= 9000)
            {
                scaled.Add(line);
                continue;
            }

            double newTime = Math.Round(line.TimeSeconds * factor, 2);
            List<LyricWord>? newWords = null;
            if (line.Words is { Count: > 0 })
            {
                newWords = line.Words.Select(w =>
                    w.TimeSeconds > 0 && w.TimeSeconds < 9000
                        ? w with
                        {
                            TimeSeconds = Math.Round(w.TimeSeconds * factor, 2),
                            EndTimeSeconds = w.EndTimeSeconds > 0 && w.EndTimeSeconds < 9000
                                ? Math.Round(w.EndTimeSeconds * factor, 2)
                                : w.EndTimeSeconds
                        }
                        : w).ToList();
            }

            scaled.Add(new LyricLine(newTime, line.Text, newWords));
        }

        return scaled;
    }

    private static string GetString(JsonElement elem, string propertyName)
    {
        if (elem.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static double GetDouble(JsonElement elem, string propertyName)
    {
        if (!elem.TryGetProperty(propertyName, out var prop))
            return 0;

        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.GetDouble(),
            JsonValueKind.String when double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) => val,
            _ => 0
        };
    }

    [GeneratedRegex(@"\[(\d{2,}):(\d{2}(?:\.\d+)?)\]")]
    private static partial Regex LrcTimeRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex BracketMsLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+),\d+\)([^\(]*)")]
    private static partial Regex YrcWordRegex();

    [GeneratedRegex(@"<(\d+),(\d+),\d+>([^<]*)")]
    private static partial Regex KrcWordRegex();

    [GeneratedRegex(@"^\[(\d{2}):(\d{2})\.(\d{2,3})\].*")]
    private static partial Regex KugouAcceptedLineRegex();

    [GeneratedRegex(@".+].+[:：].+")]
    private static partial Regex KugouBannedLineRegex();

    [GeneratedRegex(@"[\(\[]\s*(official\s+(music\s+)?(video|audio)|lyric\s+video|audio|video|mv|visualizer|hd|4k|1080p|explicit|clean)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex JunkBracketRegex();

    [GeneratedRegex(@"\s*-\s*(official\s+(music\s+)?(video|audio)|lyric\s+video|audio|video|visualizer).*$", RegexOptions.IgnoreCase)]
    private static partial Regex JunkHyphenRegex();

    [GeneratedRegex(@"[\(\[]\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|digitally\s*remastered|remastered\s*version|deluxe\s*(?:edition|version)|anniversary\s*edition|special\s*edition|expanded\s*edition|bonus\s*track|original\s*mix|single\s*version|album\s*version|mono|stereo)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex RemasterBracketRegex();

    [GeneratedRegex(@"\s*-\s*(?:(?:\d{4}\s*)?remaster(?:ed)?(?:\s*\d{4})?|digitally\s*remastered|deluxe\s*(?:edition|version)|anniversary\s*edition|original\s*mix|album\s*version).*$", RegexOptions.IgnoreCase)]
    private static partial Regex RemasterHyphenRegex();

    [GeneratedRegex(@"[\(\[]\s*(feat\.|ft\.|featuring|with)\s+[^()\[\]]+[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex FeatBracketRegex();

    [GeneratedRegex(@"\s*-\s+(feat\.|ft\.|featuring|with)\s+.*$", RegexOptions.IgnoreCase)]
    private static partial Regex FeatHyphenRegex();

    [GeneratedRegex(@"[\(\[]\s*([^()\[\]]*?(?:sped\s*up|speed\s*up|speedup|nightcore|slowed|daycore|reverb|remix|acoustic|live|instrumental|cover)[^()\[\]]*?)\s*[\)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex VariationBracketRegex();

    [GeneratedRegex(@"\s*-\s*([^-\(\)\[\]]*?(?:sped\s*up|speed\s*up|speedup|nightcore|slowed|daycore|reverb|remix|acoustic|live|instrumental|cover)[^-\(\)\[\]]*?)$", RegexOptions.IgnoreCase)]
    private static partial Regex VariationHyphenRegex();

    [GeneratedRegex(@"(?:sped\s*up|speed\s*up|speedup|nightcore|fast\s*version|pitch\s*up)", RegexOptions.IgnoreCase)]
    private static partial Regex SpeedUpRegex();

    [GeneratedRegex(@"(?:slowed(?:\s*(?:\+|&|and)\s*reverb)?|slowed\s*down|daycore|pitch\s*down|reverb)", RegexOptions.IgnoreCase)]
    private static partial Regex SlowedRegex();

    [GeneratedRegex(@"(?:remix|vip|acoustic|live|instrumental|cover|radio\s*edit|extended\s*mix)", RegexOptions.IgnoreCase)]
    private static partial Regex OtherVariationRegex();

    [GeneratedRegex(@"[\(\[]\s*[\)\]]")]
    private static partial Regex EmptyBracketsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@",|&|\+| and | ft\.? | feat\.? | featuring ", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSplitRegex();

    [GeneratedRegex(@"[\.\,\/\\_\-\(\)\[\]]")]
    private static partial Regex ArtistPunctuationRegex();

    [GeneratedRegex(@"\s*(?:,|&|\+|\/|(?:\s+and\s+)|\s+ft\.?\s+|\s+feat\.?\s+|\s+featuring\s+|\s+with\s+|\s+x\s+)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistTokenSplitRegex();
}
