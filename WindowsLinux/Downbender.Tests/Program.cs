using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Downbender;
using Downbender.Core;

internal static partial class Tests
{
    private static readonly string Root = Directory.CreateTempSubdirectory("Downbender Tests ").FullName;
    private static int passed;

    // DOWNBENDER_TESTS_KEEP_GOING=1 (CI on a new system) lists every failed check instead of
    // stopping at the first one; the run still fails.
    private static readonly bool KeepGoing = Environment.GetEnvironmentVariable("DOWNBENDER_TESTS_KEEP_GOING") == "1";
    private static readonly List<string> Failures = [];

    private static void Check(bool success, string description)
    {
        if (!success)
        {
            Console.WriteLine($"FAIL  {description}");
            if (KeepGoing)
            {
                Failures.Add(description);
                return;
            }
            throw new Exception(description);
        }
        Console.WriteLine($"PASS  {description}");
        passed++;
    }

    private static Download Job(string title = "file.zip") => new()
    {
        Title = title, Folder = Root, Url = Links.Parse("https://example.org/file.zip"), Format = new(Output.File)
    };

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public static async Task Main(string[] args)
    {
        // The checks read English texts whatever the machine's language.
        Tr.Use(Tr.EnglishCode);
        var ui = HeadlessUnitTestSession.StartNew(typeof(Tests));
        try
        {
            // Resumed on the thread pool whatever the outcome: a failed check completes this task on
            // the session's own dispatcher thread, and disposing the session from there would wait
            // for that thread forever instead of reporting the failure.
            await ui.Dispatch(async () =>
            {
                await TestWindow(args.FirstOrDefault());
                await TestQueue();
                await TestProcessingGate();
                await TestInterface();
                await TestWiring();
                await TestQueueParity();
                await TestSettings();
                await TestSurfaces();
                await TestConnections();
                await TestHardening();
                await TestExtensionStatus();
                await TestRenders(args.FirstOrDefault());
                await TestLinuxInterface();
                await TestLanguageSetting();
                return true;
            }, CancellationToken.None).ContinueWith(run => run, TaskScheduler.Default).Unwrap();
            TestLocalization();
            TestParsing();
            await TestBrowser(args.ElementAtOrDefault(1));
            await TestBridge();
            await TestRunningCopy();
            await TestDirect();
            await TestMotor();
            await TestUpdaters();
            await TestLinux();
            if (args.ElementAtOrDefault(1) is string tools) await TestMedia(Path.GetFullPath(tools));
            Console.WriteLine($"{passed} checks passed.");
            if (Failures.Count > 0)
            {
                Console.WriteLine($"{Failures.Count} checks failed:\n  " + string.Join("\n  ", Failures));
                Environment.ExitCode = 1;
            }
        }
        finally
        {
            // Avalonia 11.3's StartNew can give the session a null dispatch task: the Task.Run that
            // builds the session reads the variable that is assigned the same Task.Run's result. Dispose
            // then throws NullReferenceException after every check has run, on some runs only.
            try { ui.Dispose(); }
            catch (NullReferenceException) { }
            Directory.Delete(Root, recursive: true);
        }
    }

    private static async Task TestWindow(string? preview)
    {
        var session = new Session();
        var job = new Download
        {
            Title = "Demo Video", Url = Links.Parse("https://example.org/watch"), Folder = Root, Format = new(Output.Video, 1080)
        };
        job.State = TransferState.Active;
        job.Progress = new(72, "72%  ·  23.47 MiB/s  ·  00:18");
        session.Jobs.Add(job);
        var window = new MainWindow(session, null);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var gate = window.OwnedWindows.Single();
        Check(!session.Accepted, "Show the first-run terms before accepting links");
        var agree = gate.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "I understand");
        agree.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Yield();
        Check(session.Accepted, "Accept the terms and close the prompt");
        using var frame = window.CaptureRenderedFrame();
        Check(frame is { PixelSize.Width: >= 790 }, "Render the desktop window");
        if (!string.IsNullOrEmpty(preview)) frame!.Save(preview);
        Check(window.FindControl<TextBlock>("ActiveCount")!.Text == "01", "Show the active count");
        Check(window.FindControl<ListBox>("Rows")!.ItemCount == 1, "Show the persisted queue");
        var pause = window.GetVisualDescendants().OfType<Button>().Single(b => ToolTip.GetTip(b) as string == "Pause");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Check(job.IsPaused && ToolTip.GetTip(pause) as string == "Resume", "Refresh the row after a pause");
        window.FindControl<TextBox>("Address")!.Text = "file:///private";
        window.FindControl<Button>("Execute")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(window.FindControl<TextBlock>("Message")!.Text!.Contains("HTTPS"), "Reject invalid input in the window");
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task TestQueue()
    {
        var session = new Session { Folder = Root };
        var queue = new TransferQueue(session, new FakeTransfer());
        var jobs = new[] { Job(), Job(), Job() };
        queue.Add(jobs);
        Check(jobs.Count(j => j.IsActive) == 2 && jobs[2].State == TransferState.Queued, "Limit simultaneous transfers");
        string path = Path.Combine(Root, "queue.json");
        session.Save(path);
        var restored = Session.Load(path);
        Check(restored.Jobs.All(j => j.IsPaused) && restored.Jobs[0].Id == jobs[0].Id, "Restore unfinished jobs paused");
        await Task.Yield();
        queue.Stop([jobs[0]]);
        for (int i = 0; i < 100 && jobs[0].Stopping; i++) await Task.Delay(10);
        Check(jobs[0].IsPaused && jobs[2].IsActive, "Pause and hand the free slot to the next job");
        queue.Resume([jobs[0]]);
        Check(jobs[0].State == TransferState.Queued, "Resume respects parallelism");
        queue.Stop(jobs, cancel: true);
        await queue.Idle.WaitAsync(TimeSpan.FromSeconds(5));
        Check(jobs.All(j => j.State == TransferState.Cancelled && !j.Stopping), "Cancel active and queued jobs");
        queue.Resume(jobs);
        await queue.ShutdownAsync();
        Check(jobs.All(j => j.IsPaused), "Shutdown waits for cancelled workers");

        var retry = new TransferQueue(new Session(), new RetryTransfer());
        var job = Job();
        retry.Add([job]);
        await retry.Idle;
        Check(job.IsFailed && job.Error == "Interrupted", "Keep failed transfers available for retry");
        retry.Resume([job]);
        await retry.Idle;
        Check(job.IsComplete && job.Error == null, "Complete the retry and clear its old error");
    }

    private sealed class RetryTransfer : ITransfer
    {
        private int attempts;
        public Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
            => attempts++ == 0 ? throw new IOException("Interrupted") : Task.FromResult(job.Title);
        public void Discard(Download job) { }
    }

    private sealed class FakeTransfer : ITransfer
    {
        public async Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        public void Discard(Download job) { }
    }

    private static void TestParsing()
    {
        var uri = Links.Parse("https://example.org/watch?v=one&label=a%20b");
        string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));
        var video = Probe.Parse(uri, Fixture("probe"));
        Check(video.Formats.Where(f => f.Height != null).Select(f => f.Height).SequenceEqual([2160, 1440, 1080, 720, 360, 144]),
            "Read unique heights from the shared Swift fixture");
        Check(video.Subtitles && video.Formats.Any(f => f.Kind == Output.Opus), "Find subtitle and audio options");
        var list = Probe.Parse(uri, Fixture("playlist"));
        Check(list.Playlist && list.Entries.Count == 3 && list.Entries[1].Url.Query == "?v=vid2", "Resolve flat playlist entries");
        var media = new MediaClient(Root);
        foreach (var format in video.Formats)
        {
            var args = media.Arguments(new Download { Title = video.Title, Format = format with { Subtitles = true }, Folder = Root, Url = uri });
            Check(args[^2] == "--" && args[^1] == uri.AbsoluteUri && args.Contains("--windows-filenames")
                && args.Contains("--embed-subs") == (format.Kind == Output.Video)
                && (format.Kind == Output.Video || args.Contains(format.Kind.ToString().ToLowerInvariant())),
                $"Pass {format} and the complete URL to yt-dlp");
        }
        Check(Files.SafeName(@"..\..\CON.txt") == "_CON.txt" && Files.SafeName("x:y?.exe .") == "x_y_.exe"
            && Files.SafeName("..") == "download", "Handle Windows device names, paths and streams");
        Check(!Links.IsWeb(new Uri("file:///C:/test")) && !Links.IsWeb(new Uri("ftp://example.org"))
            && !Links.IsWeb(new Uri("https://user:password@example.org/")), "Reject local paths and embedded credentials");
    }
}
