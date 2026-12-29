// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static FluentFlyout.Classes.NativeMethods;
namespace FluentFlyout.Classes.Utils;

public static class MediaPlayerData
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private class CachedMediaPlayerInfo
    {
        public required string Title { get; set; }
        public ImageSource? Icon { get; set; }
        public int ProcessId { get; set; }
        public required DateTime ProcessIdCheckedAt { get; set; }
        public string? Path { get; set; } // executable path, for launching when not running
    }
    // cache for media player info to avoid redundant process lookups
    private static readonly ConcurrentDictionary<string, CachedMediaPlayerInfo> mediaPlayerCache = [];

    // mediaPlayerId -> mediaPlayerCache key (sanitized title)
    private static readonly ConcurrentDictionary<string, string> mediaPlayerIdVariants = [];

    private sealed record ProcessInfo(int Pid, string Name, string Path);

    private static ProcessInfo[]? processInfos;
    private static DateTime processInfoCacheTime = DateTime.MinValue;
    private const int CACHE_DURATION_SECONDS = 5;

    // keeps TLD-like noise out of path matching
    private const int MIN_SUBSTRING_MATCH_LENGTH = 4;

    private readonly record struct ProcessCandidate(int Pid, string Name, string Path, bool IsExactNameMatch, int MatchedSegmentCount, bool IsAudioActive, bool HasWindow);

    public static (string, ImageSource?) GetAndCacheMediaPlayerData(string mediaPlayerId)
    {
#if DEBUG
        Stopwatch stopwatch = Stopwatch.StartNew();
#endif
        try
        {

            if (mediaPlayerCache.TryGetValue(mediaPlayerId, out var cachedInfo)
                || mediaPlayerIdVariants.TryGetValue(mediaPlayerId, out var variantKey)
                && mediaPlayerCache.TryGetValue(variantKey, out cachedInfo))
            {
                return (cachedInfo.Title, cachedInfo.Icon);
            }

            string mediaTitle;
            string? mediaPath = null;
            int processId = -1; // -1 avoids colliding with real PIDs
            ImageSource? mediaIcon = null;

            // the OS's authoritative id -> app mapping; substring matching alone is ambiguous
            var (shellTitle, shellTargetPath) = ResolveViaAppsFolder(mediaPlayerId);

            // exact exe path wins; a stale registration falls back to name matching
            var owner = shellTitle != null ? FindProcessForRegisteredApp(shellTargetPath, shellTitle) : null;

            if (shellTitle != null)
            {
                mediaTitle = owner != null ? GetProcessTitle(owner.Pid, owner.Name) : shellTitle;
                mediaPath = owner?.Path ?? shellTargetPath;
                processId = owner?.Pid ?? -1;

                // packaged apps have no executable target and keep a null icon
                if (mediaPath != null) mediaIcon = GetIconFromPath(mediaPath);
            }
            else
            {
                // no registered shell entry: match the id against running processes

                // get sanitized media title name
                string[] mediaSessionIdVariants = mediaPlayerId.Split('.');

                // remove common non-informative substrings
                var variants = mediaSessionIdVariants.Select(variant =>
                    variant.Replace("com", "", StringComparison.OrdinalIgnoreCase)
                           .Replace("github", "", StringComparison.OrdinalIgnoreCase)
                           .Replace("exe", "", StringComparison.OrdinalIgnoreCase)
                           .Trim()
                ).Where(variant => !string.IsNullOrWhiteSpace(variant)).ToList();

                // add original id to the end of the array to ensure at least one variant
                variants.Add(mediaPlayerId);
                if (variants.Any(v => v.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase)
                    || v.Equals("MSEdge", StringComparison.OrdinalIgnoreCase)
                    || v.EndsWith("!MSEdge", StringComparison.OrdinalIgnoreCase))) variants.Add("msedge");

                // audio playback breaks ties between multi-process and same-brand processes
                var activeAudioPids = GetActiveAudioSessionPids();

                ProcessCandidate? winner = GetProcessInfos()
                    .Select(p =>
                    {
                        bool isExactMatch = variants.Contains(p.Name, StringComparer.OrdinalIgnoreCase);

                        // short segments only count for exact name matches (MIN_SUBSTRING_MATCH_LENGTH)
                        int matchedCount = isExactMatch
                            ? variants.Count
                            : variants.Count(v => v.Length >= MIN_SUBSTRING_MATCH_LENGTH
                                && p.Path.Contains(v, StringComparison.OrdinalIgnoreCase));

                        if (matchedCount == 0) return (ProcessCandidate?)null;

                        return new ProcessCandidate(p.Pid, p.Name, p.Path, isExactMatch, matchedCount,
                            activeAudioPids.Contains(p.Pid), HasWindow(p.Pid));
                    })
                    .Where(c => c.HasValue)
                    // exact name > most segments matched > playing audio > has window; ties by enumeration order
                    .OrderByDescending(c => c!.Value.IsExactNameMatch)
                    .ThenByDescending(c => c!.Value.MatchedSegmentCount)
                    .ThenByDescending(c => c!.Value.IsAudioActive)
                    .ThenByDescending(c => c!.Value.HasWindow)
                    .FirstOrDefault(c => c.HasValue);

                if (winner == null) return (mediaPlayerId, null);

                mediaTitle = GetProcessTitle(winner.Value.Pid, winner.Value.Name);
                mediaPath = winner.Value.Path;
                processId = winner.Value.Pid;

                // check cache again because we have the sanitized title
                if (mediaPlayerCache.TryGetValue(mediaTitle, out cachedInfo))
                {
                    // map the original id to the sanitized title for future lookups
                    mediaPlayerIdVariants[mediaPlayerId] = mediaTitle;
                    return (cachedInfo.Title, cachedInfo.Icon);
                }

                mediaIcon = GetIconFromPath(mediaPath);
            }

            mediaPlayerCache[mediaPlayerId] = new CachedMediaPlayerInfo
            {
                Title = mediaTitle,
                Icon = mediaIcon,
                ProcessId = processId,
                ProcessIdCheckedAt = DateTime.UtcNow,
                Path = mediaPath
            };

            return (mediaTitle, mediaIcon);
        }
        finally
        {
#if DEBUG
            stopwatch.Stop();
            Logger.Debug($"GetAndCacheMediaPlayerData {stopwatch.Elapsed.TotalMilliseconds} ms");
#endif
        }
    }


    /// <summary>
    /// One WMI query for all processes; protected ones simply have no ExecutablePath.
    /// </summary>
    private static ProcessInfo[] GetProcessInfos()
    {
        if (processInfos != null && (DateTime.Now - processInfoCacheTime).TotalSeconds <= CACHE_DURATION_SECONDS)
            return processInfos;

#if DEBUG
        Stopwatch stopwatch = Stopwatch.StartNew();
#endif

        var infos = new List<ProcessInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\cimv2", "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process");
            using var results = searcher.Get();
            foreach (ManagementObject result in results)
            {
                try
                {
                    var path = result["ExecutablePath"] as string;
                    var name = result["Name"] as string;
                    if (path == null || name == null) continue;
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                    infos.Add(new ProcessInfo((int)(uint)result["ProcessId"], name, path));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Failed to query processes via WMI");
        }

        processInfos = infos.ToArray();
        processInfoCacheTime = DateTime.Now;

#if DEBUG
        stopwatch.Stop();
        Logger.Debug($"GetProcessInfos {stopwatch.Elapsed.TotalMilliseconds} ms");
#endif

        return processInfos;
    }

    private static bool HasWindow(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainWindowHandle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    private static string GetProcessTitle(int pid, string fallbackName)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var description = process.MainModule?.FileVersionInfo.FileDescription;
            if (!string.IsNullOrWhiteSpace(description)) return description;
            if (!string.IsNullOrWhiteSpace(process.MainWindowTitle)) return process.MainWindowTitle;
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }

        return fallbackName;
    }

    /// <summary>
    /// PIDs with an active audio session on any active render device (audio may not go to the default one).
    /// </summary>
    private static HashSet<int> GetActiveAudioSessionPids()
    {
        HashSet<int> pids = [];
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.State != AudioSessionState.AudioSessionStateActive) continue;

                        int pid = (int)session.GetProcessID;
                        if (pid != 0) pids.Add(pid);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // tiebreaker only; failure must not break resolution
            Logger.Warn(ex, "Failed to enumerate active audio sessions");
        }

        return pids;
    }

    /// <summary>
    /// Finds a shell-registered app's process: exact exe path (playing instance first), else display-name match.
    /// </summary>
    private static ProcessInfo? FindProcessForRegisteredApp(string? executablePath, string appName)
    {
        ProcessInfo? nameMatch = null;
        bool nameMatchExact = false;
        ProcessInfo? pathMatch = null;

        // multi-process apps: among exact path matches prefer the playing instance
        var activeAudioPids = GetActiveAudioSessionPids();

        foreach (var process in GetProcessInfos())
        {
            if (executablePath != null && string.Equals(process.Path, executablePath, StringComparison.OrdinalIgnoreCase))
            {
                bool better = pathMatch == null
                    || (activeAudioPids.Contains(process.Pid) && !activeAudioPids.Contains(pathMatch.Pid))
                    || (!activeAudioPids.Contains(process.Pid) && !activeAudioPids.Contains(pathMatch.Pid)
                        && HasWindow(process.Pid) && !HasWindow(pathMatch.Pid));
                if (better) pathMatch = process;
                continue;
            }

            bool exact = string.Equals(process.Name, appName, StringComparison.OrdinalIgnoreCase);
            if (exact && (nameMatch == null || !nameMatchExact))
            {
                nameMatch = process;
                nameMatchExact = true;
            }
            else if (!exact && nameMatch == null && !nameMatchExact
                && process.Name.Length >= MIN_SUBSTRING_MATCH_LENGTH
                && appName.Length >= MIN_SUBSTRING_MATCH_LENGTH
                && (process.Name.Contains(appName, StringComparison.OrdinalIgnoreCase)
                    || appName.Contains(process.Name, StringComparison.OrdinalIgnoreCase)))
            {
                nameMatch = process;
            }
        }

        return pathMatch ?? nameMatch;
    }

    public static int? GetAndCacheProcessId(string mediaPlayerId)
    {
        GetAndCacheMediaPlayerData(mediaPlayerId);

        string cacheKey;
        if (mediaPlayerCache.TryGetValue(mediaPlayerId, out var cachedInfo))
        {
            cacheKey = mediaPlayerId;
        }
        else if (mediaPlayerIdVariants.TryGetValue(mediaPlayerId, out var variantKey)
            && mediaPlayerCache.TryGetValue(variantKey, out cachedInfo))
        {
            cacheKey = variantKey;
        }
        else
        {
            return null;
        }

        if (cachedInfo.ProcessId > 0)
            return cachedInfo.ProcessId;

        if (DateTime.UtcNow - cachedInfo.ProcessIdCheckedAt < TimeSpan.FromSeconds(CACHE_DURATION_SECONDS))
            return null;

        mediaPlayerCache.TryRemove(cacheKey, out _);
        mediaPlayerIdVariants.TryRemove(mediaPlayerId, out _);
        GetAndCacheMediaPlayerData(mediaPlayerId);

        if (!mediaPlayerCache.TryGetValue(mediaPlayerId, out cachedInfo)
            && (!mediaPlayerIdVariants.TryGetValue(mediaPlayerId, out var refreshedVariantKey)
            || !mediaPlayerCache.TryGetValue(refreshedVariantKey, out cachedInfo)))
            return null;

        return cachedInfo.ProcessId > 0 ? cachedInfo.ProcessId : null;
    }

    public static bool TryActivateMediaPlayer(string mediaPlayerId, string? mediaTitle = null)
    {
        GetAndCacheMediaPlayerData(mediaPlayerId);
        if (!mediaPlayerCache.TryGetValue(mediaPlayerId, out var cachedInfo)
            && (!mediaPlayerIdVariants.TryGetValue(mediaPlayerId, out var variantKey)
            || !mediaPlayerCache.TryGetValue(variantKey, out cachedInfo))) return false;

        try
        {
            if (cachedInfo.ProcessId <= 0)
            {
                // not running: launch from the known path
                return LaunchPlayerFromPath(cachedInfo.Path);
            }

            using var process = Process.GetProcessById(cachedInfo.ProcessId);
            IntPtr handle = process.MainWindowHandle;
            if (IsBrowser(process.ProcessName)) return TryActivateBrowserTab(process.ProcessName, mediaTitle);

            if (handle == IntPtr.Zero)
            {
                foreach (var candidate in Process.GetProcessesByName(process.ProcessName))
                {
                    handle = candidate.MainWindowHandle;
                    candidate.Dispose();
                    if (handle != IntPtr.Zero) break;
                }
            }

            if (handle != IntPtr.Zero)
            {
                if (IsIconic(handle)) ShowWindow(handle, SW_RESTORE);
                return SetForegroundWindow(handle);
            }

            return LaunchPlayerFromPath(process.MainModule?.FileName);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to activate media player");
        }

        return false;
    }

    /// <summary>
    /// Starts the player's executable; browsers are skipped (a new launch wouldn't focus the playing tab).
    /// </summary>
    private static bool LaunchPlayerFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsBrowser(System.IO.Path.GetFileNameWithoutExtension(path))) return false;

        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return true;
    }

    private static bool TryActivateBrowserTab(string processName, string? mediaTitle)
    {
        if (!IsBrowser(processName) || string.IsNullOrWhiteSpace(mediaTitle)) return false;

        foreach (var browserProcess in Process.GetProcessesByName(processName))
        {
            try
            {
                var windows = AutomationElement.RootElement.FindAll(TreeScope.Children,
                    new AndCondition(
                        new PropertyCondition(AutomationElement.ProcessIdProperty, browserProcess.Id),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)));

                foreach (AutomationElement window in windows)
                {
                    IntPtr handle = new(window.Current.NativeWindowHandle);
                    if (handle == IntPtr.Zero) continue;
                    if (IsIconic(handle))
                    {
                        ShowWindow(handle, SW_RESTORE);
                        Thread.Sleep(100);
                    }

                    var tabs = window.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));

                    foreach (AutomationElement tab in tabs)
                    {
                        if (!tab.Current.Name.Contains(mediaTitle, StringComparison.OrdinalIgnoreCase)) continue;
                        if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern))
                            ((SelectionItemPattern)pattern).Select();
                        else if (tab.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                            ((InvokePattern)pattern).Invoke();
                        else continue;

                        if (IsIconic(handle)) ShowWindow(handle, SW_RESTORE);
                        return SetForegroundWindow(handle);
                    }
                }
            }
            catch { }
            finally
            {
                browserProcess.Dispose();
            }
        }

        return false;
    }

    private static bool IsBrowser(string processName) =>
        new[] { "chrome", "msedge" }
        .Contains(processName, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts the associated icon for a given process ID. Returns null if the process is inaccessible.
    /// </summary>
    public static ImageSource? GetAndCacheProcessIcon(int processId, string title)
    {
        try
        {
            if (title == "System sounds") return null;

            // search in cache
            foreach (var item in mediaPlayerCache.Values)
            {
                if (item.ProcessId == processId)
                {
                    return item.Icon;
                }
            }

            var process = Process.GetProcessById(processId);
            var path = process.MainModule?.FileName;
            if (path == null) return null;

            // store in cache for future lookups
            var icon = GetIconFromPath(path);
            if (icon != null)
            {
                mediaPlayerCache[title] = new CachedMediaPlayerInfo
                {
                    Title = title,
                    Icon = icon,
                    ProcessId = processId,
                    ProcessIdCheckedAt = DateTime.UtcNow
                };
            }

            return icon;
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? GetIconFromPath(string exePath)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (icon == null) return null;

            var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            source.Freeze();

            return source;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves an AppUserModelId via shell:AppsFolder; returns name and exe path (desktop apps).
    /// </summary>
    private static (string? Title, string? TargetPath) ResolveViaAppsFolder(string appUserModelId)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return (null, null);

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic? item = shell.NameSpace("shell:AppsFolder")?.ParseName(appUserModelId);
            if (item == null) return (null, null);

            string name = item.Name;
            if (string.IsNullOrWhiteSpace(name)) return (null, null);

            // desktop apps expose their shortcut target; packaged apps don't
            var targetPath = item.ExtendedProperty("System.Link.TargetParsingPath") as string;
            return (name, string.IsNullOrWhiteSpace(targetPath) ? null : targetPath);
        }
        catch
        {
            // id is not registered in the apps folder, nothing we can do
            return (null, null);
        }
    }
}