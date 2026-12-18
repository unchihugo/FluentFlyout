// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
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
    }
    // cache for media player info to avoid redundant process lookups
    private static readonly ConcurrentDictionary<string, CachedMediaPlayerInfo> mediaPlayerCache = [];

    // id variants of media players where the key is the mediaPlayerId and the value is the mediaPlayerCache key
    private static readonly ConcurrentDictionary<string, string> mediaPlayerIdVariants = [];

    private static Process[]? cachedProcesses = null;
    private static DateTime lastCacheTime = DateTime.MinValue;
    private const int CACHE_DURATION_SECONDS = 5;

    private static readonly HashSet<string> NonInformativeIdSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "org", "net", "app", "github", "exe", "desktop", "client",
        "windows", "win32", "win64", "x64", "x86", "electron", "www", "web", "inc", "ltd"
    };

    private static Process[] GetCachedProcesses()
    {
        if (cachedProcesses == null || (DateTime.Now - lastCacheTime).TotalSeconds > CACHE_DURATION_SECONDS)
        {
            cachedProcesses = Process.GetProcesses();
            lastCacheTime = DateTime.Now;
        }

        return cachedProcesses;
    }

    public static (string, ImageSource?) GetAndCacheMediaPlayerData(string mediaPlayerId)
    {
        if (mediaPlayerCache.TryGetValue(mediaPlayerId, out var cachedInfo)
            || mediaPlayerIdVariants.TryGetValue(mediaPlayerId, out var variantKey)
            && mediaPlayerCache.TryGetValue(variantKey, out cachedInfo))
        {
            return (cachedInfo.Title, cachedInfo.Icon);
        }

        string mediaTitle = mediaPlayerId;
        ImageSource? mediaIcon = null;

        // Resolve registered AUMIDs via shell:AppsFolder first (same authoritative source
        // as the native Windows media flyout). This avoids fuzzy process-path collisions
        // such as "ru.yandex.desktop.music" matching RustDesk ("ru") or Telegram Desktop ("desktop").
        var (shellTitle, shellIcon, shellTargetPath) = ResolveViaAppsFolder(mediaPlayerId);
        if (shellTitle != null && (!string.IsNullOrWhiteSpace(shellTargetPath) || shellIcon != null))
        {
            int shellProcessId = FindProcessIdForShellApp(shellTargetPath, shellTitle);
            Logger.Debug("MediaPlayerData: '{0}' resolved via shell:AppsFolder to '{1}' (pid {2})",
                mediaPlayerId, shellTitle, shellProcessId);

            mediaPlayerCache[mediaPlayerId] = new CachedMediaPlayerInfo
            {
                Title = shellTitle,
                Icon = shellIcon,
                ProcessId = shellProcessId,
                ProcessIdCheckedAt = DateTime.UtcNow
            };

            return (shellTitle, shellIcon);
        }

        // get sanitized media title name
        string[] mediaSessionIdVariants = mediaPlayerId.Split(['.', '!'], StringSplitOptions.RemoveEmptyEntries);

        // remove short TLD/country codes and common non-informative segments
        var variants = mediaSessionIdVariants
            .Select(segment => segment.Trim())
            .Where(segment => segment.Length >= 3 && !NonInformativeIdSegments.Contains(segment))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // add original id to the end of the array to ensure at least one variant
        if (!variants.Contains(mediaPlayerId, StringComparer.OrdinalIgnoreCase))
        {
            variants.Add(mediaPlayerId);
        }

        if (mediaSessionIdVariants.Any(v => v.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase)
            || v.Equals("MSEdge", StringComparison.OrdinalIgnoreCase)))
        {
            variants.Add("msedge");
        }

        Process[] processes = GetCachedProcesses();

        var processData = processes.Select(p =>
            {
                try
                {
                    // pre-filter processes without a main window handle unless they are an exact match to the media player id
                    bool isExactMatch = variants.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase);
                    if (!isExactMatch && p.MainWindowHandle == IntPtr.Zero)
                    {
                        return null;
                    }

                    var mainModule = p.MainModule;
                    if (mainModule == null) return null;

                    string path = mainModule.FileName;
                    string exeName = System.IO.Path.GetFileNameWithoutExtension(path);
                    bool isExeNameMatch = variants.Any(v => exeName.Contains(v, StringComparison.OrdinalIgnoreCase));
                    int matchCount = variants.Count(v => path.Contains(v, StringComparison.OrdinalIgnoreCase));

                    if (isExactMatch || matchCount > 0)
                    {
                        // prioritize the FileDescription for a user-friendly name
                        // fall back to MainWindowTitle if the description is empty
                        string title = !string.IsNullOrWhiteSpace(mainModule.FileVersionInfo.FileDescription)
                                        ? mainModule.FileVersionInfo.FileDescription
                                        : p.MainWindowTitle;

                        return new
                        {
                            Title = title,
                            Path = path,
                            ProcessId = p.Id,
                            IsExactMatch = isExactMatch,
                            IsExeNameMatch = isExeNameMatch,
                            MatchCount = matchCount
                        };
                    }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // silently ignore the exception for inaccessible processes
                }
                catch (InvalidOperationException)
                {
                    // process exited while being inspected
                }
                return null;
            })
            .Where(data => data != null)
            .OrderByDescending(data => data!.IsExactMatch)
            .ThenByDescending(data => data!.IsExeNameMatch)
            .ThenByDescending(data => data!.MatchCount)
            .FirstOrDefault();

        if (processData == null)
        {
            if (shellTitle == null) return (mediaTitle, mediaIcon);

            int shellProcessId = FindProcessIdForShellApp(shellTargetPath, shellTitle);
            mediaPlayerCache[mediaPlayerId] = new CachedMediaPlayerInfo
            {
                Title = shellTitle,
                Icon = shellIcon,
                ProcessId = shellProcessId,
                ProcessIdCheckedAt = DateTime.UtcNow
            };

            return (shellTitle, shellIcon);
        }

        mediaTitle = shellTitle ?? (!string.IsNullOrWhiteSpace(processData.Title) ? processData.Title : mediaPlayerId);

        // check cache again because we have the sanitized title
        if (mediaPlayerCache.TryGetValue(mediaTitle, out cachedInfo))
        {
            // map the original id to the sanitized title for future lookups
            mediaPlayerIdVariants[mediaPlayerId] = mediaTitle;
            return (cachedInfo.Title, cachedInfo.Icon);
        }

        mediaIcon = shellIcon ?? GetIconFromPath(processData.Path);

        mediaPlayerCache[mediaPlayerId] = new CachedMediaPlayerInfo
        {
            Title = mediaTitle,
            Icon = mediaIcon,
            ProcessId = processData.ProcessId,
            ProcessIdCheckedAt = DateTime.UtcNow
        };

        return (mediaTitle, mediaIcon);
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

            string? path = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(path) && !IsBrowser(System.IO.Path.GetFileNameWithoutExtension(path)))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to activate media player");
        }

        return false;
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
    /// Resolves an AppUserModelId through the shell Apps folder ("shell:AppsFolder"),
    /// the same way the native media flyout does. Handles apps whose session id
    /// doesn't match their process path, e.g. Firefox-based browsers (#949) or
    /// localized Electron apps like Yandex Music (#1244).
    /// </summary>
    private static (string? Title, ImageSource? Icon, string? TargetPath) ResolveViaAppsFolder(string appUserModelId)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return (null, null, null);

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic? item = shell.NameSpace("shell:AppsFolder")?.ParseName(appUserModelId);
            if (item == null) return (null, null, null);

            string name = item.Name;
            if (string.IsNullOrWhiteSpace(name)) return (null, null, null);

            // desktop apps expose their start menu shortcut target, so the icon can
            // be extracted the same way as everywhere else; packaged apps don't
            // have one and keep a null icon
            var targetPath = item.ExtendedProperty("System.Link.TargetParsingPath") as string;
            ImageSource? icon = !string.IsNullOrWhiteSpace(targetPath) ? GetIconFromPath(targetPath) : null;

            return (name, icon, targetPath);
        }
        catch
        {
            // id is not registered in the apps folder, nothing we can do
            return (null, null, null);
        }
    }

    /// <summary>
    /// Finds the running process id for an app resolved via shell:AppsFolder.
    /// Prefers a windowed process matching the shortcut target executable path, then
    /// any process matching that path (e.g. minimized to tray), then FileDescription / window title.
    /// </summary>
    private static int FindProcessIdForShellApp(string? targetPath, string displayName)
    {
        try
        {
            Process[] processes = GetCachedProcesses();
            bool hasTargetPath = !string.IsNullOrWhiteSpace(targetPath);

            int pathFallbackPid = -1;
            int descriptionFallbackPid = -1;
            int windowTitleFallbackPid = -1;

            foreach (var process in processes)
            {
                try
                {
                    var mainModule = process.MainModule;
                    if (mainModule == null) continue;

                    bool hasWindow = process.MainWindowHandle != IntPtr.Zero;

                    if (hasTargetPath && string.Equals(mainModule.FileName, targetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        if (hasWindow)
                        {
                            return process.Id;
                        }

                        if (pathFallbackPid == -1)
                        {
                            pathFallbackPid = process.Id;
                        }
                        continue;
                    }

                    if (!hasWindow) continue;

                    if (descriptionFallbackPid == -1
                        && string.Equals(mainModule.FileVersionInfo.FileDescription, displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        descriptionFallbackPid = process.Id;
                    }
                    else if (windowTitleFallbackPid == -1
                        && string.Equals(process.MainWindowTitle, displayName, StringComparison.OrdinalIgnoreCase))
                    {
                        windowTitleFallbackPid = process.Id;
                    }
                }
                catch
                {
                    // process is inaccessible or exited while being inspected
                }
            }

            if (pathFallbackPid != -1) return pathFallbackPid;
            if (descriptionFallbackPid != -1) return descriptionFallbackPid;
            return windowTitleFallbackPid;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to match a process for shell app '{0}'", displayName);
            return -1;
        }
    }
}