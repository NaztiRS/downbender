using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

// How the window uses the packaged tools and the two updaters: Downbender's own (Velopack) and yt-dlp's.
internal static partial class Tests
{
    private static async Task TestWiring()
    {
        try
        {
            TestToolsLayout();
            await TestEngineWiring();
            await TestAppUpdateWiring();
        }
        finally
        {
            foreach (var window in Opened.Where(w => w.IsVisible)) Close(window);
        }
    }

    private static MainWindow OpenUpdates(Session session, AppUpdater? app, EngineUpdater? engine, string? path = null, bool live = false,
        Preferences? preferences = null)
    {
        var window = new MainWindow(session, path, null, app, engine, preferences) { Live = live };
        Opened.Add(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static string NoticeText(Window window) =>
        Control<Border>(window, "Notice").IsVisible ? Control<TextBlock>(window, "Message").Text ?? "" : "";

    private static List<string?> DialogButtons(Window window) =>
        window.OwnedWindows.Single().GetVisualDescendants().OfType<Button>().Select(b => b.Content as string).ToList();

    // Settings, opened from the window as the gear does: it holds what the old Updates button did.
    private static SettingsWindow OpenSettingsOf(MainWindow window, SettingsSection section = SettingsSection.Updates)
    {
        window.OpenSettings(section);
        Dispatcher.UIThread.RunJobs();
        return window.OwnedWindows.OfType<SettingsWindow>().Single();
    }

    private static T In<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;

    private static async Task<bool> Until(Func<bool> condition, int milliseconds = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }

    private static MediaClient MediaOf(MainWindow window) =>
        (MediaClient)typeof(MainWindow).GetField("media", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

    // The layout scripts/bundle-desktop.py builds: yt-dlp's directory build unpacked into tools.
    private static void TestToolsLayout()
    {
        string tools = Path.Combine(Root, "layout", "tools"), exe = OperatingSystem.IsWindows() ? ".exe" : "";
        Directory.CreateDirectory(Path.Combine(tools, "_internal"));
        foreach (var tool in new[] { "yt-dlp", "deno", "ffmpeg", "ffprobe" }) File.WriteAllText(Path.Combine(tools, tool + exe), "");
        var media = new MediaClient(tools);
        var args = media.Arguments(new Download
        {
            Title = "Clip", Folder = Root, Url = Links.Parse("https://example.org/watch"), Format = new(Output.Video)
        });
        Check(media.YtDlp == Path.Combine(tools, "yt-dlp" + exe) && MediaClient.BundledYtDlp(tools) == media.YtDlp
            && args[args.IndexOf("--ffmpeg-location") + 1] == tools
            && args[args.IndexOf("--js-runtimes") + 1] == "deno:" + Path.Combine(tools, "deno" + exe),
            "Find yt-dlp, Deno and FFmpeg where the Windows package puts them");
        Check(MainWindow.Tools == Path.Combine(AppContext.BaseDirectory, "tools"), "Look for the tools beside Downbender.exe");
        Check(!MainWindow.MissingTools(tools) && MainWindow.MissingTools(Path.Combine(Root, "layout", "nowhere")),
            "Notice when the tools are missing, as when Downbender.exe is opened from inside the ZIP");
    }

    private static async Task TestEngineWiring()
    {
        var feed = new EngineFeed();
        string root = Path.Combine(Root, "engine-wiring");
        string bundled = UpdaterBundled(root, "2026.12.12");
        // The real time: Updates says "checked today" against the computer's own date.
        var engine = UpdaterEngine(bundled, root, feed, new UpdaterClock { Now = DateTimeOffset.UtcNow });
        var window = OpenUpdates(new Session { Accepted = true, Folder = Root }, null, engine);
        var media = MediaOf(window);
        Check(media.YtDlp == bundled, "Start yt-dlp from the package until an update is installed");

        var settings = OpenSettingsOf(window, SettingsSection.Engine);
        var updateEngine = In<Button>(settings, "UpdateEngine");
        Check(updateEngine.IsEffectivelyVisible && updateEngine.Content as string == "Update yt-dlp"
            && await Until(() => In<TextBlock>(settings, "EngineVersions").Text!.StartsWith("Stable 2026.12.12"))
            && In<SelectableTextBlock>(settings, "UpdateDetail").Text!.Contains("Updates need the installed app"),
            "Settings shows both versions and offers a yt-dlp update in a copy that was not installed");

        feed.Publish("2026.12.20", UpdaterEngineZip("2026.12.20"));
        Click(updateEngine);
        Check(await Until(() => NoticeText(window) == "yt-dlp is now version 2026.12.20. New downloads use it.")
            && In<TextBlock>(settings, "EngineUpdateNote").Text == "yt-dlp is now version 2026.12.20. New downloads use it."
            && updateEngine.IsEnabled, "Update yt-dlp from Settings and say what new downloads use");
        Check(media.YtDlp == engine.ExecutablePath && media.YtDlp != bundled && engine.UsesUpdatedEngine,
            "Start the next yt-dlp process from the updated engine");
        Check(await Until(() => In<TextBlock>(settings, "EngineVersions").Text!.StartsWith("Stable 2026.12.20 (updated)"))
            && In<TextBlock>(settings, "EngineChecked").Text!.StartsWith("Checked for updates today at"),
            "Show the updated yt-dlp version and when it was checked");
        settings.Close();
        Dispatcher.UIThread.RunJobs();

        feed.Status = HttpStatusCode.Forbidden;
        await window.UpdateEngineAsync();
        Check(NoticeText(window) == "yt-dlp was not updated. GitHub is limiting requests from this network. Try again later. "
            + "Downloads keep using version 2026.12.20.", "Explain a failed yt-dlp update and which version stays in use");
        Check(media.YtDlp == engine.ExecutablePath && engine.UsesUpdatedEngine, "Keep the working engine after a failed update");
        feed.Status = HttpStatusCode.OK;
        await window.UpdateEngineAsync();
        Check(NoticeText(window) == "yt-dlp 2026.12.20 is the latest version.", "Report a yt-dlp that is already current");
        Close(window);

        // A window with a saved queue is not the app by itself: tests open such windows, and on
        // Windows they must leave the machine's update checks and browser connection alone.
        var idle = UpdaterEngine(UpdaterBundled(Path.Combine(Root, "engine-not-live"), "2026.12.12"),
            Path.Combine(Root, "engine-not-live"), feed, new UpdaterClock());
        feed.Requests.Clear();
        window = OpenUpdates(new Session { Accepted = true, Folder = Root }, null, idle, Path.Combine(Root, "not-live.json"));
        await Task.Delay(500);
        Dispatcher.UIThread.RunJobs();
        Check(!window.Live && feed.Requests.Count == 0 && !idle.UsesUpdatedEngine,
            "Start no update check or browser connection from a window the app did not open");
        Close(window);

        // The app's own window starts these checks when it opens. On Windows a live window would
        // also take over the machine's browser connection, so there they are started directly.
        var automatic = UpdaterEngine(UpdaterBundled(Path.Combine(Root, "engine-automatic"), "2026.12.12"),
            Path.Combine(Root, "engine-automatic"), feed, new UpdaterClock());
        bool live = !OperatingSystem.IsWindows();
        window = OpenUpdates(new Session { Accepted = true, Folder = Root }, null, automatic, Path.Combine(Root, "live.json"), live);
        if (!live) window.StartUpdateChecks();
        Check(await Until(() => automatic.UsesUpdatedEngine) && MediaOf(window).YtDlp == automatic.ExecutablePath
            && NoticeText(window) == "", "Update yt-dlp in the background when Downbender opens, without a message");
        Close(window);
    }

    private static async Task TestAppUpdateWiring()
    {
        // TestVelopackLocator stands in for an installation and records Velopack's exit instead of
        // exiting. Update.exe is played by a shell script, so this runs where scripts are executable.
        if (OperatingSystem.IsWindows()) return;
        string root = Path.Combine(Root, "velopack"), current = Path.Combine(root, "current"), packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(packages);
        string updater = Path.Combine(root, "Update.exe"), calls = updater + ".args";
        File.WriteAllText(updater, "#!/bin/sh\necho \"$@\" >> \"$0.args\"\n");
        File.SetUnixFileMode(updater, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var feed = new AppFeed();
        (AppUpdater, TestVelopackLocator) Install()
        {
            var locator = new TestVelopackLocator("NaztiRS.Downbender", "1.9.1", packages, current, root, updater, "win",
                NullVelopackLogger.Instance, null!, Path.Combine(current, "Downbender.exe"));
            return (new AppUpdater(new UpdateManager(feed, null, locator)), locator);
        }

        var (app, locator) = Install();
        var session = new Session { Accepted = true, Folder = Root };
        var window = OpenUpdates(session, app, null);
        var bar = Control<Border>(window, "UpdateBar");
        var settings = OpenSettingsOf(window);
        var action = In<Button>(settings, "UpdateAction");
        Check(!bar.IsVisible && In<TextBlock>(settings, "UpdateTitle").Text == "Downbender application"
            && In<SelectableTextBlock>(settings, "UpdateDetail").Text == "Checks for a newer Downbender release."
            && action.Content as string == "Check for updates" && In<TextBlock>(settings, "VersionText").Text == "V1.9.1",
            "Show the installed version while no update is waiting");
        settings.Close();
        Dispatcher.UIThread.RunJobs();
        await window.CheckAppAsync();
        Check(NoticeText(window) == "Downbender 1.9.1 is up to date." && !bar.IsVisible, "Report an up-to-date Downbender");
        feed.Fail = true;
        await window.CheckAppAsync();
        Check(NoticeText(window) == "Couldn't check for Downbender updates. GitHub could not be reached.",
            "Explain a failed check for Downbender updates");
        feed.Fail = false;

        feed.Version = "1.10.0";
        feed.Hold = new();
        settings = OpenSettingsOf(window);
        action = In<Button>(settings, "UpdateAction");
        // After the failed check above, Settings words the manual check "Retry", as on macOS.
        Check(action.Content as string == "Retry" && action.IsEffectivelyVisible
            && In<TextBlock>(settings, "UpdateTitle").Text == "Update failed", "Offer a manual check in an installed copy");
        Click(action);
        var text = Control<TextBlock>(window, "UpdateText");
        var update = Control<Button>(window, "UpdateNowButton");
        // Automatic updates are off by default, as on macOS: a check only finds the new version.
        Check(app.AutoUpdate != null && await Until(() => bar.IsVisible && text.Text == "Downbender v1.10.0 is available")
            && update.IsVisible && update.Content as string == "UPDATE" && Control<Button>(window, "LaterButton").IsVisible
            && !Control<Button>(window, "RestartButton").IsVisible && !Control<StackPanel>(window, "UpdateProgressPanel").IsVisible
            && !app.IsReadyToApply && NoticeText(window) == "", "Offer a version found while automatic updates are off");
        Check(await Until(() => action.Content as string == "Update now")
            && In<SelectableTextBlock>(settings, "UpdateDetail").Text == "Downbender v1.9.1 → v1.10.0",
            "Settings offers Update now for the found version");
        Click(Control<Button>(window, "LaterButton"));
        Check(!bar.IsVisible, "Dismiss the found version");
        settings.Close();
        Dispatcher.UIThread.RunJobs();
        await window.CheckAppAsync();
        Check(bar.IsVisible && update.IsVisible, "A manual check offers a dismissed version again");
        Click(update);
        Check(await Until(() => bar.IsVisible && text.Text == "Updating Downbender")
            && Control<StackPanel>(window, "UpdateProgressPanel").IsVisible && Control<TextBlock>(window, "UpdatePercent").Text!.EndsWith('%')
            && !Control<Button>(window, "RestartButton").IsVisible && !update.IsVisible, "Show the download of a new version in the update banner");
        feed.Hold.SetResult();
        Check(await Until(() => Control<Button>(window, "RestartButton").IsVisible)
            && text.Text == "Downbender was updated" && Control<TextBlock>(window, "UpdateDetail").Text == "Restart when you're ready."
            && Control<Button>(window, "RestartButton").Content as string == "RESTART" && app.IsReadyToApply,
            "Offer the restart once the new version is downloaded");
        Check(await Until(() => NoticeText(window) == ""), "Let the update banner replace the checking message");

        Click(Control<Button>(window, "LaterButton"));
        Check(!bar.IsVisible, "Later hides the update banner");
        settings = OpenSettingsOf(window);
        Check(In<Button>(settings, "UpdateAction").Content as string == "Restart Downbender"
            && In<TextBlock>(settings, "UpdateTitle").Text == "Downbender was updated", "Settings offers the restart while an update waits");
        settings.Close();
        Dispatcher.UIThread.RunJobs();

        var job = Stored("Long video", TransferState.Active);
        session.Jobs.Add(job);
        var restart = window.RestartAsync();
        Dispatcher.UIThread.RunJobs();
        Check(DialogTitle(window) == "Restart to finish updating?" && DialogButtons(window).Contains("Restart (pauses 1 download)"),
            "Ask before a restart pauses downloads");
        window.OwnedWindows.Single().KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
        await restart;
        Check(window.IsVisible && job.IsActive && !File.Exists(calls), "Enter keeps Downbender open with its downloads");

        bool closed = false;
        window.Closed += (_, _) => closed = true;
        restart = window.RestartAsync();
        Dispatcher.UIThread.RunJobs();
        Click(ButtonIn(window.OwnedWindows.Single(), "Restart (pauses 1 download)"));
        await restart;
        Check(await Until(() => closed) && job.IsPaused, "Pause downloads and close before restarting");
        Check(await Until(() => File.Exists(calls)) && File.ReadAllText(calls) is var call
            && call.Contains("apply") && call.Contains("NaztiRS.Downbender-1.10.0-full.nupkg") && !call.Contains("--norestart")
            && locator.ExitCode == 0, "Hand the update to Velopack, which restarts Downbender");

        // A normal exit with a downloaded update installs it silently, without starting the app again.
        File.Delete(calls);
        (app, locator) = Install();
        var automatic = new Preferences { AutoUpdate = true };
        window = OpenUpdates(new Session { Accepted = true, Folder = Root }, app, null, preferences: automatic);
        await window.CheckAppAsync();
        Close(window);
        Check(await Until(() => File.Exists(calls)) && File.ReadAllText(calls) is var exit
            && exit.Contains("--silent") && exit.Contains("--norestart") && locator.ExitCode == null,
            "Install a downloaded update silently when Downbender closes");

        // Signing out or shutting down leaves the update for the next exit. Avalonia 11 reports
        // Windows' WM_QUERYENDSESSION as ApplicationShutdown; OSShutdown is never passed there.
        foreach (var reason in new[] { WindowCloseReason.ApplicationShutdown, WindowCloseReason.OSShutdown })
        {
            File.Delete(calls);
            (app, _) = Install();
            window = OpenUpdates(new Session { Accepted = true, Folder = Root }, app, null, preferences: automatic);
            await window.CheckAppAsync();
            Check(app.IsReadyToApply && !window.KeepOpenWhileStopping(reason), $"Let Windows sign out with an update waiting ({reason})");
            Close(window);
            await Task.Delay(300);
            Check(!File.Exists(calls), $"Don't start Velopack's updater while Windows signs out ({reason})");
        }
    }

    /// <summary>A release feed with at most one full package, the way Velopack reads GitHub Releases.</summary>
    private sealed class AppFeed : IUpdateSource
    {
        private static readonly byte[] Package = "Downbender package"u8.ToArray();
        public string? Version { get; set; }
        public bool Fail { get; set; }
        public TaskCompletionSource? Hold { get; set; }

        public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
            Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
        {
            if (Fail) throw new HttpRequestException("GitHub could not be reached.");
            VelopackAsset[] assets = Version == null ? [] :
            [
                new()
                {
                    PackageId = appId!, Version = SemanticVersion.Parse(Version), Type = VelopackAssetType.Full,
                    FileName = $"{appId}-{Version}-full.nupkg", SHA1 = Convert.ToHexString(SHA1.HashData(Package)),
                    SHA256 = Convert.ToHexString(SHA256.HashData(Package)), Size = Package.Length
                }
            ];
            return Task.FromResult(new VelopackAssetFeed { Assets = assets });
        }

        public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
            Action<int> progress, CancellationToken cancelToken = default)
        {
            progress(50);
            if (Hold is { } hold) await hold.Task.WaitAsync(cancelToken);
            await File.WriteAllBytesAsync(localFile, Package, cancelToken);
            progress(100);
        }
    }
}
