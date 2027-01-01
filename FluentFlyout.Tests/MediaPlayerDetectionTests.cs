// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FluentFlyout.Tests;

[TestClass]
[DoNotParallelize]
public sealed class MediaPlayerDetectionTests
{
    private const int ExtendedStyle = -20;
    private const int ToolWindow = 0x80;
    private const int AppWindow = 0x40000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private readonly List<Process> processes = [];
    private string root = null!;

    public TestContext TestContext { get; set; } = null!;

    private sealed record DetectionResult(string Title, int? ProcessId, bool HasIcon, string? IconFingerprint);
    private sealed record ResolverAssembly(string Path, string Sha256);

    [TestInitialize]
    public async Task SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "FluentFlyout-media-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string identity = await RunProbe("--assembly");
        var assembly = JsonSerializer.Deserialize<ResolverAssembly>(identity)
            ?? throw new InvalidOperationException($"Invalid resolver assembly identity: {identity}");
        TestContext.WriteLine($"Resolver assembly: {identity}");
        Assert.AreEqual(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "FluentFlyout.dll")),
            Path.GetFullPath(assembly.Path), ignoreCase: true, "The probe loaded an unexpected resolver assembly.");
        string projectDirectory = ResolverBuildVerification.FindProjectDirectory();
        ResolverBuildVerification.Verify(assembly.Path, projectDirectory);
        TestContext.WriteLine($"Verified production source: {projectDirectory}");
    }

    [TestCleanup]
    public void CleanUp()
    {
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.WriteLine();
                    if (!process.WaitForExit(5000))
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit();
                    }
                }
            }
            finally
            {
                process.Dispose();
            }
        }

        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public async Task ExactBackgroundProcessResolvesNameIconAndPid()
    {
        var player = await StartPlayer("Music", "FFMusicFixture", "Music", false);
        var result = await Detect("FFMusicFixture.exe");
        Assert.AreEqual("FF Music Fixture", result.Title);
        Assert.AreEqual(player.Id, result.ProcessId);
        Assert.IsTrue(result.HasIcon);
    }

    [TestMethod]
    public async Task ExactMatchBeatsAVisibleProcessWhosePathContainsTheName()
    {
        await StartPlayer("Decoy", "FFDecoyFixture", @"FFMusicFixture\Decoy", true);
        var player = await StartPlayer("Music", "FFMusicFixture", "Music", true);
        var result = await Detect("FFMusicFixture.exe");
        Assert.AreEqual("FF Music Fixture", result.Title);
        Assert.AreEqual(player.Id, result.ProcessId);
    }

    [TestMethod]
    public async Task SimilarProcessNamesResolveToTheExactPlayer()
    {
        await StartPlayer("Decoy", "FFTunePro", "FFTunePro", true);
        var player = await StartPlayer("Music", "FFTune", "FFTune", true);
        var result = await Detect("FFTune.Music");
        Assert.AreEqual("FF Music Fixture", result.Title);
        Assert.AreEqual(player.Id, result.ProcessId);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task BackgroundPlayerWithDifferentProcessNameCanBeFound(string property)
    {
        var player = await StartPlayer("Music", "FFNightPlayer", "FFNight", false);
        var result = await Detect("FFNight.Radio");
        string?[] icons = await ExpectedIcons(property, player.MainModule!.FileName);
        AssertProperty(property, [result], ["FF Music Fixture"], [player.Id], icons);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task UnregisteredIdDoesNotMatchAnUnrelatedDesktopDirectory(string property)
    {
        await StartPlayer("Decoy", "FFDecoyFixture", "Telegram Desktop", true);
        var id = "FFUnknown" + Guid.NewGuid().ToString("N") + ".desktop.music";
        var result = await Detect(id);
        AssertProperty(property, [result], [id], [null], [null]);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task UnknownOpaqueIdFallsBackWithoutInventingAPlayer(string property)
    {
        var id = "FFUnknown" + Guid.NewGuid().ToString("N");
        var result = await Detect(id);
        AssertProperty(property, [result], [id], [null], [null]);
    }

    [TestMethod]
    public async Task TwoUnregisteredBrowserStyleIdsCanResolveToTheSameHost()
    {
        var browser = await StartPlayer("Music", "FFWebHost", "FFWebHost", true);
        var first = await Detect("FFWebHost._crx_ffmusicfixture");
        var second = await Detect("FFWebHost._crx_ffradiofixture");
        Assert.AreEqual("FF Music Fixture", first.Title);
        Assert.AreEqual(browser.Id, first.ProcessId);
        Assert.AreEqual("FF Music Fixture", second.Title);
        Assert.AreEqual(browser.Id, second.ProcessId);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task RegisteredPwasSharingAHostKeepTheirOwnIdentity(string property)
    {
        var browser = await StartPlayer("Music", "FFWebHost", "FFWebHost", true);
        var iconFixture = await StartPlayer("Decoy", "FFIconFixture", "IconFixture", false);
        using var registrations = new ShellRegistration();
        string token = Guid.NewGuid().ToString("N");
        string musicId = $"FFWebHost._crx_music{token}";
        string radioId = $"FFWebHost._crx_radio{token}";
        string executable = browser.MainModule!.FileName;
        string radioIcon = iconFixture.MainModule!.FileName;
        await registrations.RegisterAsync(musicId, "FF Music PWA " + token, executable, executable);
        await registrations.RegisterAsync(radioId, "FF Radio PWA " + token, executable, radioIcon);
        var results = await DetectMany(musicId, radioId);
        string?[] icons = await ExpectedIcons(property, executable, radioIcon);
        AssertProperty(property, results, ["FF Music PWA " + token, "FF Radio PWA " + token],
            [browser.Id, browser.Id], icons);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task PwaShortcutLauncherResolvesToRunningBrowser(string property)
    {
        var browser = await StartPlayer("Music", "FFChrome", @"FFChrome\Application", true);
        var desktop = await StartPlayer("Decoy", "FFChromeMusic", @"FFChromeMusic\Application", false);
        string browserPath = browser.MainModule!.FileName;
        string desktopPath = desktop.MainModule!.FileName;
        string launcherPath = Path.Combine(Path.GetDirectoryName(browserPath)!, "FFChromeProxy.exe");
        File.Copy(browserPath, launcherPath);

        string firstAppId = NewChromiumAppId();
        string secondAppId = NewChromiumAppId();
        string firstId = $"FFChrome._crx_{firstAppId}";
        string secondId = $"FFChrome._crx_{secondAppId}";
        string firstName = "FF PWA One " + firstAppId[..8];
        string secondName = "FF PWA Two " + secondAppId[..8];
        string firstIcon = CreatePwaIcon(firstAppId, browserPath);
        string secondIcon = CreatePwaIcon(secondAppId, desktopPath);

        using var registrations = new ShellRegistration();
        await registrations.RegisterAsync(firstId, firstName, launcherPath, firstIcon,
            $"--profile-directory=\"Default\" --app-id={firstAppId}");
        await registrations.RegisterAsync(secondId, secondName, launcherPath, secondIcon,
            $"--profile-directory=\"Default\" --app-id={secondAppId}");

        var results = await DetectMany(firstId, secondId, secondId, firstId);
        string?[] icons = await ExpectedIcons(property, firstIcon, secondIcon);
        AssertProperty(property, results, [firstName, secondName, secondName, firstName],
            [browser.Id, browser.Id, browser.Id, browser.Id], [icons[0], icons[1], icons[1], icons[0]]);
    }

    [TestMethod]
    [DataRow(true, "Name")]
    [DataRow(true, "Process")]
    [DataRow(true, "Icon")]
    [DataRow(false, "Name")]
    [DataRow(false, "Process")]
    [DataRow(false, "Icon")]
    public async Task MultiplePwasAndBrowsersDoNotResolveToHiddenDesktopPlayer(bool startHiddenPlayerFirst, string property)
    {
        Process browser;
        if (startHiddenPlayerFirst)
        {
            await StartPlayer("Decoy", "FFMultiDesktop", @"FFMultiWeb\Desktop Music", false);
            browser = await StartPlayer("Music", "FFMultiWeb", "FFMultiWeb", true);
        }
        else
        {
            browser = await StartPlayer("Music", "FFMultiWeb", "FFMultiWeb", true);
            await StartPlayer("Decoy", "FFMultiDesktop", @"FFMultiWeb\Desktop Music", false);
        }
        var otherBrowser = await StartPlayer("Decoy", "FFOtherWeb", "FFOtherWeb", true);
        using var registrations = new ShellRegistration();
        string token = Guid.NewGuid().ToString("N");
        string[] ids = [
            $"FFMultiWeb._crx_music{token}",
            $"FFMultiWeb._crx_radio{token}",
            $"FFOtherWeb._crx_video{token}"
        ];
        string[] names = ["FF Music " + token, "FF Radio " + token, "FF Video " + token];
        string browserPath = browser.MainModule!.FileName;
        string otherPath = otherBrowser.MainModule!.FileName;
        await registrations.RegisterAsync(ids[0], names[0], browserPath, browserPath);
        await registrations.RegisterAsync(ids[1], names[1], browserPath, otherPath);
        await registrations.RegisterAsync(ids[2], names[2], otherPath, otherPath);

        var requests = ids.Concat(ids.Reverse()).ToArray();
        var results = await DetectMany(requests);
        string?[] icons = await ExpectedIcons(property, browserPath, otherPath);
        AssertProperty(property, results, names.Concat(names.Reverse()).ToArray(),
            [browser.Id, browser.Id, otherBrowser.Id, otherBrowser.Id, browser.Id, browser.Id],
            [icons[0], icons[1], icons[1], icons[1], icons[1], icons[0]]);
    }

    [TestMethod]
    public async Task InaccessibleCompetingProcessDoesNotPreventMatchingAccessiblePlayer()
    {
        var inaccessible = await StartPlayer("Decoy", "FFGuardFixture", "FFGuardFixture", true, denyInspection: true);
        IntPtr handle = OpenProcess(0x410, false, inaccessible.Id);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            Assert.Inconclusive("Windows allowed process inspection despite the fixture's access restriction.");
        }
        Assert.AreEqual(5, Marshal.GetLastPInvokeError(), "The fixture must deny process inspection.");
        using (var inspection = Process.GetProcessById(inaccessible.Id))
            Assert.ThrowsExactly<Win32Exception>(() => _ = inspection.MainModule);

        var player = await StartPlayer("Music", "FFAccessible", "FFAccessible", true);
        var result = await Detect("FFGuardFixture.FFAccessible");
        Assert.AreEqual("FF Music Fixture", result.Title);
        Assert.AreEqual(player.Id, result.ProcessId);
        Assert.IsTrue(result.HasIcon);
    }

    [TestMethod]
    public async Task ExitedCompetingProcessDoesNotPreventMatchingRemainingPlayer()
    {
        var exiting = await StartPlayer("Decoy", "FFExiting", "FFExiting", true);
        var player = await StartPlayer("Music", "FFRemaining", "FFRemaining", true);
        using var probe = StartProbe("--interactive");
        try
        {
            string? ready = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual("READY", ready, "Probe did not start.");
            var elapsed = Stopwatch.StartNew();
            var beforeExit = await ProbeCommand(probe, "FFExiting.exe");
            Assert.AreEqual(exiting.Id, beforeExit.ProcessId, "The exiting process was not resolved before exit.");
            await exiting.StandardInput.WriteLineAsync();
            await exiting.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var result = await ProbeCommand(probe, "FFExiting.FFRemaining");
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                Assert.Inconclusive("The process snapshot may have expired before the second lookup.");
            Assert.AreEqual("FF Music Fixture", result.Title);
            Assert.AreEqual(player.Id, result.ProcessId);
            Assert.IsTrue(result.HasIcon);
        }
        finally
        {
            probe.StandardInput.Close();
            if (!probe.WaitForExit(5000))
            {
                probe.Kill(entireProcessTree: true);
                probe.WaitForExit();
            }
        }
    }

    [TestMethod]
    [DataRow(true, "Name")]
    [DataRow(true, "Process")]
    [DataRow(true, "Icon")]
    [DataRow(false, "Name")]
    [DataRow(false, "Process")]
    [DataRow(false, "Icon")]
    public async Task RegisteredLocalizedPlayerDoesNotResolveToDesktopDecoy(bool hasWindow, string property)
    {
        var decoy = await StartPlayer("Decoy", "FFDecoyFixture", "Telegram Desktop", true);
        var player = await StartPlayer("Music", "Яндекс Музыка", @"Программы\Яндекс Музыка", hasWindow);
        using var registrations = new ShellRegistration();
        string token = Guid.NewGuid().ToString("N");
        string id = $"ff{token}.yandex.desktop.music";
        const string name = "FF Music Fixture";
        await registrations.RegisterAsync(id, name, player.MainModule!.FileName);
        var result = await Detect(id);
        string?[] icons = await ExpectedIcons(property, player.MainModule.FileName, decoy.MainModule!.FileName);
        AssertProperty(property, [result], [name], [player.Id], [icons[0]]);
    }

    [TestMethod]
    [DataRow("Name")]
    [DataRow("Process")]
    [DataRow("Icon")]
    public async Task RegisteredOpaqueBrowserIdResolvesToBrowser(string property)
    {
        var browser = await StartPlayer("Music", "FFGeckoBrowser", "FFGeckoBrowser", true);
        using var registrations = new ShellRegistration();
        string id = Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
        const string name = "FF Music Fixture";
        await registrations.RegisterAsync(id, name, browser.MainModule!.FileName);
        var result = await Detect(id);
        string?[] icons = await ExpectedIcons(property, browser.MainModule.FileName);
        AssertProperty(property, [result], [name], [browser.Id], icons);
    }

    [TestMethod]
    [DataRow(true, true, "Name")]
    [DataRow(true, true, "Process")]
    [DataRow(true, true, "Icon")]
    [DataRow(false, true, "Name")]
    [DataRow(false, true, "Process")]
    [DataRow(false, true, "Icon")]
    [DataRow(true, false, "Name")]
    [DataRow(true, false, "Process")]
    [DataRow(true, false, "Icon")]
    [DataRow(false, false, "Name")]
    [DataRow(false, false, "Process")]
    [DataRow(false, false, "Icon")]
    public async Task UnregisteredPwaBrandCollisionPrefersBrowser(bool decoyFirst, bool decoyVisible, string property)
    {
        string brand = "FFBrand" + Guid.NewGuid().ToString("N");
        Process browser;
        Process decoy;
        if (decoyFirst)
        {
            decoy = await StartPlayer("Decoy", "FFBrandMusic", brand + "Music", decoyVisible);
            browser = await StartPlayer("Music", "FFBrandBrowser", brand, true);
        }
        else
        {
            browser = await StartPlayer("Music", "FFBrandBrowser", brand, true);
            decoy = await StartPlayer("Decoy", "FFBrandMusic", brand + "Music", decoyVisible);
        }
        string first = $"{brand}._crx_abcdefghijklmnopabcdefghijklmnop";
        string second = $"{brand}._crx_ponmlkjihgfedcbaponmlkjihgfedcba";
        var results = await DetectMany(first, second, second, first);
        string?[] icons = await ExpectedIcons(property, browser.MainModule!.FileName, decoy.MainModule!.FileName);
        AssertProperty(property, results, ["FF Music Fixture", "FF Music Fixture", "FF Music Fixture", "FF Music Fixture"],
            [browser.Id, browser.Id, browser.Id, browser.Id], [icons[0], icons[0], icons[0], icons[0]]);
    }

    private static async Task<string?[]> ExpectedIcons(string property, params string[] paths)
    {
        if (property != "Icon") return new string?[paths.Length];
        string?[] icons = await IconFingerprints(paths);
        foreach (string? icon in icons)
            Assert.IsNotNull(icon, "A fixture icon could not be extracted.");
        if (icons.Length > 1)
            Assert.AreNotEqual(icons[0], icons[1], "The fixture icons must be distinguishable.");
        return icons;
    }

    private static string NewChromiumAppId()
    {
        const string hex = "0123456789abcdef";
        const string alphabet = "abcdefghijklmnop";
        return string.Concat(Guid.NewGuid().ToString("N").Select(character => alphabet[hex.IndexOf(character)]));
    }

    private string CreatePwaIcon(string appId, string executable)
    {
        string directory = Path.Combine(root, "User Data", "Default", "Web Applications", appId);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "app.ico");
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(executable)
            ?? throw new InvalidOperationException($"Could not extract the fixture icon from '{executable}'.");
        using var output = File.Create(path);
        icon.Save(output);
        return path;
    }

    private static void AssertProperty(string property, DetectionResult[] results, string[] names,
        int?[] pids, string?[] icons)
    {
        var failures = new List<string>();
        for (int i = 0; i < results.Length; i++)
        {
            string? expected = property switch
            {
                "Name" => names[i],
                "Process" => pids[i]?.ToString(),
                "Icon" => icons[i],
                _ => throw new ArgumentOutOfRangeException(nameof(property), property, "Unknown detection property.")
            };
            string? actual = property switch
            {
                "Name" => results[i].Title,
                "Process" => results[i].ProcessId?.ToString(),
                "Icon" => results[i].IconFingerprint,
                _ => throw new ArgumentOutOfRangeException(nameof(property))
            };
            if (expected != actual)
                failures.Add($"Result {i}: expected {property} '{expected}', got '{actual ?? "<null>"}'.");
        }
        Assert.AreEqual(0, failures.Count, string.Join(Environment.NewLine, failures));
    }

    private async Task<Process> StartPlayer(string fixture, string executableName, string folder, bool hasWindow,
        bool denyInspection = false)
    {
        string source = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
        string directory = Path.Combine(root, folder);
        Directory.CreateDirectory(directory);
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));

        string original = fixture == "Music" ? "FFMusicFixture.exe" : "FFDecoyFixture.exe";
        string exe = Path.Combine(directory, executableName + ".exe");
        if (!string.Equals(original, Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase))
            File.Move(Path.Combine(directory, original), exe);

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (hasWindow) start.ArgumentList.Add("--window");
        if (denyInspection) start.ArgumentList.Add("--deny-inspection");
        var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start fixture.");
        processes.Add(process);
        string? ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        if (ready != "READY")
        {
            string error = process.HasExited ? await process.StandardError.ReadToEndAsync() : "fixture did not signal readiness";
            Assert.Fail($"Fixture failed to start: {error}");
        }
        process.Refresh();
        if (hasWindow)
        {
            var until = Stopwatch.StartNew();
            while (process.MainWindowHandle == IntPtr.Zero && until.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50);
                process.Refresh();
            }
            Assert.AreNotEqual(IntPtr.Zero, process.MainWindowHandle, "Fixture window was not detected.");
            Marshal.SetLastPInvokeError(0);
            int style = GetWindowLong(process.MainWindowHandle, ExtendedStyle);
            int error = Marshal.GetLastPInvokeError();
            Assert.IsFalse(style == 0 && error != 0, $"Could not read fixture window style: {error}.");
            Assert.AreNotEqual(0, style & ToolWindow, "Fixture window is not marked as a tool window.");
            Assert.AreEqual(0, style & AppWindow, "Fixture window is marked for the taskbar.");
        }
        else
            Assert.AreEqual(IntPtr.Zero, process.MainWindowHandle);
        return process;
    }

    private static async Task<DetectionResult> Detect(string id) => (await DetectMany(id))[0];

    private static async Task<DetectionResult[]> DetectMany(params string[] ids)
    {
        string stdout = await RunProbe(ids);
        var results = JsonSerializer.Deserialize<DetectionResult[]>(stdout)
            ?? throw new InvalidOperationException($"Invalid probe output: {stdout}");
        Assert.AreEqual(ids.Length, results.Length, "Probe did not return one result per session ID.");
        return results;
    }

    private static async Task<string?[]> IconFingerprints(params string[] paths)
    {
        string stdout = await RunProbe(["--icons", .. paths]);
        var icons = JsonSerializer.Deserialize<string?[]>(stdout)
            ?? throw new InvalidOperationException($"Invalid icon probe output: {stdout}");
        Assert.AreEqual(paths.Length, icons.Length, "Probe did not return one icon per path.");
        return icons;
    }

    private static async Task<string> RunProbe(params string[] args)
    {
        using var probe = StartProbe(args);
        Task<string> output = probe.StandardOutput.ReadToEndAsync();
        Task<string> error = probe.StandardError.ReadToEndAsync();
        try
        {
            await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            probe.Kill(entireProcessTree: true);
            await probe.WaitForExitAsync();
            throw;
        }

        string stdout = await output;
        string stderr = await error;
        Assert.AreEqual(0, probe.ExitCode, $"Probe failed: {stderr}\n{stdout}");
        return stdout;
    }

    private static Process StartProbe(params string[] args)
    {
        string exe = Path.Combine(AppContext.BaseDirectory, "FluentFlyout.Tests.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start probe.");
    }

    private static async Task<DetectionResult> ProbeCommand(Process probe, string id)
    {
        await probe.StandardInput.WriteLineAsync(id);
        string? output = await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        if (output == null)
            throw new InvalidOperationException($"Probe exited without a result: {await probe.StandardError.ReadToEndAsync()}");
        return JsonSerializer.Deserialize<DetectionResult>(output)
            ?? throw new InvalidOperationException($"Invalid probe output: {output}");
    }
}
