using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Downbender.Core;

// Download engine behaviour (queue persistence, staging, conversions, direct transfers) that runs
// on any OS without the bundled tools.
internal static partial class Tests
{
    private static async Task TestMotor()
    {
        TestSessionRecovery();
        TestStaging();
        TestUnfinishedConversions();
        TestNames();
        TestOrphanedExtractions();
        await TestDirectRecovery();
        await TestParallelRanges();
        await TestHeaderEncoding();
    }

    private static void TestSessionRecovery()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Root, "state")).FullName;
        string path = Path.Combine(folder, "queue.json");
        var session = new Session { Accepted = true, Folder = Root, Parallelism = 3 };
        session.Jobs.AddRange([Job("one.zip"), Job("two.zip")]);
        session.Save(path);
        var loaded = Session.Open(path);
        Check(loaded is { Recovery: QueueRecovery.None, Notice: null, Session.Jobs.Count: 2, Session.Parallelism: 3 }
              && !File.Exists(path + ".tmp"), "Save the queue durably and reopen it intact");

        // Notepad (before Windows 10 1903) and PowerShell 5.1 save UTF-8 with a byte order mark.
        byte[] saved = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. saved]);
        var marked = Session.Open(path);
        Check(marked is { Recovery: QueueRecovery.None, Copy: null, Session.Jobs.Count: 2, Session.Parallelism: 3 },
            "Open a queue saved with a UTF-8 byte order mark intact");
        File.WriteAllBytes(path, saved);

        // What NTFS can leave after a power cut: the rename survived but the data did not.
        File.WriteAllBytes(path, new byte[512]);
        var reset = Session.Open(path);
        Check(reset is { Recovery: QueueRecovery.Reset, Session.Jobs.Count: 0 } && reset.Copy != null
              && File.ReadAllBytes(reset.Copy).SequenceEqual(new byte[512]) && reset.Notice!.Contains(reset.Copy),
            "Start empty from a zero-filled queue and keep a copy of it");
        Check(Session.Load(path).Jobs.Count == 0, "Never fail to start because of a damaged queue");

        var nodes = JsonSerializer.SerializeToNode(session)!;
        var jobs = nodes["Jobs"]!.AsArray();
        jobs[0]!["Title"] = "  ";
        jobs.Add(JsonNode("{\"Url\":\"file:///C:/x\",\"Title\":\"bad\",\"Folder\":\"/x\",\"Format\":{\"Kind\":0}}"));
        jobs.Add(JsonNode("{\"Title\":\"no url\"}"));
        jobs.Add(jobs[1]!.DeepClone());
        File.WriteAllText(path, nodes.ToJsonString());
        var repaired = Session.Open(path);
        Check(repaired is { Recovery: QueueRecovery.Repaired, Discarded: 3, Session.Jobs.Count: 2 } && repaired.Copy != null
              && repaired.Session.Jobs[0].Title == "example.org" && repaired.Session.Jobs.All(j => j.IsPaused)
              && repaired.Notice!.StartsWith("3 saved downloads"),
            "Drop only the damaged jobs and name an untitled one after its site");
        File.Delete(path);
        Check(Session.Open(path) is { Recovery: QueueRecovery.None, Session.Jobs.Count: 0 }, "Start empty without a saved queue");
    }

    private static System.Text.Json.Nodes.JsonNode JsonNode(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!;

    private static void TestStaging()
    {
        var job = Job();
        Check(Path.GetFileName(job.Staging) == ".db-" + job.Id.ToString("N")[..12], "Keep the staging folder name short");
        var legacy = Job();
        Directory.CreateDirectory(Path.Combine(Root, $".downbender-{legacy.Id:N}"));
        Check(legacy.Staging == Path.Combine(Root, $".downbender-{legacy.Id:N}"), "Resume from a staging folder of an earlier build");

        Check(MediaClient.TitleLength(Job(new string('a', 300))) == 100, "Keep the usual 100-character title limit");
        // Deep enough to leave yt-dlp room for a 50-character title: 259 - (staging + 1) - 48 = 50.
        string deep = Path.Combine(Root, new string('d', 142 - Root.Length));
        var nested = new Download { Title = new string('t', 300), Folder = deep, Url = Links.Parse("https://example.org/v"), Format = new(Output.MP3) };
        int length = MediaClient.TitleLength(nested);
        Check(Path.GetFullPath(nested.Staging).Length + 1 + length + 48 <= 259 && length < 100,
            "Shorten the title so yt-dlp's working paths fit within MAX_PATH");
        var emoji = new Download { Title = string.Concat(Enumerable.Repeat("😀", 100)), Folder = deep, Url = nested.Url, Format = nested.Format };
        Check(Path.GetFullPath(emoji.Staging).Length + 1 + 2 * MediaClient.TitleLength(emoji) + 48 <= 259,
            "Count emoji as two path characters");
        try
        {
            MediaClient.TitleLength(new Download { Title = "x", Folder = Path.Combine(Root, new string('d', 250)), Url = nested.Url, Format = nested.Format });
            throw new Exception("Accepted a folder too deep for yt-dlp.");
        }
        catch (IOException error) { Check(error.Message.Contains("shorter path"), "Explain a download folder that is too deep"); }
    }

    private static void TestUnfinishedConversions()
    {
        string staging = Directory.CreateDirectory(Path.Combine(Root, "conversions")).FullName;
        foreach (var name in new[] { "Song.webm", "Song.mp3", "Single.mp3", "Clip.mp4", "Clip.mkv", "Track.m4a",
                     "Video.mkv", "Video.en.vtt", "Video.temp.mkv", "Partial.mp3", "Partial.webm.part" })
            File.WriteAllText(Path.Combine(staging, name), name);
        Check(MediaClient.DiscardUnfinished(staging, MediaClient.ConvertedExtensions(new(Output.MP3))) == 1
              && !File.Exists(Path.Combine(staging, "Song.mp3")) && File.Exists(Path.Combine(staging, "Song.webm"))
              && File.Exists(Path.Combine(staging, "Single.mp3")) && File.Exists(Path.Combine(staging, "Partial.mp3")),
            "Discard an MP3 whose conversion was interrupted, keeping its source");
        Check(MediaClient.DiscardUnfinished(staging, MediaClient.ConvertedExtensions(new(Output.Video))) == 1
              && !File.Exists(Path.Combine(staging, "Clip.mkv")) && File.Exists(Path.Combine(staging, "Video.mkv")),
            "Discard an interrupted MKV remux but keep a finished merge");
        Check(MediaClient.DiscardUnfinished(staging, MediaClient.ConvertedExtensions(new(Output.M4A))) == 0
              && MediaClient.ConvertedExtensions(new(Output.Video, 720)).Length == 0,
            "Keep audio that needed no conversion");
    }

    private static void TestNames()
    {
        Check(Files.SafeName("برنامه\u200Cنویسی.mp4") == "برنامه\u200Cنویسی.mp4"
              && Files.SafeName("dev 👩\u200D💻.mp4") == "dev 👩\u200D💻.mp4", "Keep joiners used by Persian, Hindi and emoji");
        Check(Files.SafeName("photo\u202Egpj.exe") == "photo_gpj.exe" && Files.SafeName("a\u0007b\uFEFFc.txt") == "a_b_c.txt",
            "Still neutralize bidirectional overrides and controls");
        Check(!Files.MarkFromInternet(Path.Combine(Root, "missing", "file.bin")), "Never fail a delivery over the mark of the web");
        if (OperatingSystem.IsWindows())
        {
            string file = Path.Combine(Root, "marked.bin");
            File.WriteAllText(file, "x");
            Check(Files.MarkFromInternet(file) && File.ReadAllText(file + ":Zone.Identifier").Contains("ZoneId=3"),
                "Mark downloads from the internet on NTFS");
        }
    }

    private static void TestOrphanedExtractions()
    {
        string temp = Directory.CreateDirectory(Path.Combine(Root, "temp")).FullName;
        string Make(string name, bool ytDlp, bool old)
        {
            string folder = Directory.CreateDirectory(Path.Combine(temp, name)).FullName;
            if (ytDlp)
            {
                Directory.CreateDirectory(Path.Combine(folder, "yt_dlp_ejs"));
                File.WriteAllText(Path.Combine(folder, "base_library.zip"), "");
            }
            if (old) Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-3));
            return folder;
        }
        string orphan = Make("_MEI1a2b3c", true, true), fresh = Make("_MEI4d5e6f", true, false);
        string other = Make("_MEI777777", false, true), leftover = Make("_MEI888.downbender-removing", true, false);
        Check(Files.RemoveOrphanedExtractions(temp, TimeSpan.FromHours(1)) == 1 && !Directory.Exists(orphan)
              && !Directory.Exists(leftover) && Directory.Exists(fresh) && Directory.Exists(other),
            "Remove only old yt-dlp extractions from the temporary folder");
    }

    // Serves fixed bytes, then runs a failure (or waits) instead of ending the body.
    private sealed class ScriptedStream(byte[] data, Func<CancellationToken, Task>? then = null) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (position < data.Length)
            {
                int count = Math.Min(buffer.Length, data.Length - position);
                data.AsMemory(position, count).CopyTo(buffer);
                position += count;
                return count;
            }
            if (then != null) await then(token);
            return 0;
        }
    }

    private static HttpResponseMessage Body(HttpStatusCode status, string text, long? length = null,
        Func<CancellationToken, Task>? then = null, string? etag = null)
    {
        var content = new StreamContent(new ScriptedStream(Encoding.ASCII.GetBytes(text), then));
        content.Headers.ContentLength = length ?? text.Length;
        var response = new HttpResponseMessage(status) { Content = content };
        if (etag != null) response.Headers.ETag = new EntityTagHeaderValue(etag);
        return response;
    }

    private static Download Staged(string? part = null, string? validator = null, string? done = null)
    {
        var job = Job("recovered.bin");
        Directory.CreateDirectory(job.Staging);
        if (part != null) File.WriteAllText(Path.Combine(job.Staging, "file.part"), part);
        if (validator != null) File.WriteAllText(Path.Combine(job.Staging, "if-range"), validator);
        if (done != null) File.WriteAllText(Path.Combine(job.Staging, "file.done"), done);
        return job;
    }

    private static async Task TestParallelRanges()
    {
        byte[] data = new byte[(16 << 20) + 123];
        new Random(42).NextBytes(data);
        foreach (bool invalidate in new[] { false, true })
        {
            var job = Job(invalidate ? "fallback.bin" : "ranges.bin");
            Directory.CreateDirectory(job.Staging);
            int bounded = 0;
            long resumedAt = -1;
            using var client = new DirectClient(new Handler(request =>
            {
                var range = request.Headers.Range?.Ranges.Single();
                long first = range?.From ?? 0;
                long last = range?.To ?? data.Length - 1;
                if (range?.To != null) Interlocked.Increment(ref bounded);
                else if (range != null) resumedAt = first;

                bool changed = invalidate && first == (8 << 20) && range?.To != null;
                var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(data, (int)first, (int)(last - first + 1))
                };
                response.Headers.AcceptRanges.Add("bytes");
                response.Headers.ETag = new EntityTagHeaderValue(changed ? "\"v2\"" : "\"v1\"");
                if (range != null)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, data.Length);
                return response;
            }));
            string path = await client.DownloadAsync(job, new Progress<TransferProgress>(), default);
            Check(bounded >= 4 && File.ReadAllBytes(path).SequenceEqual(data)
                && resumedAt == (invalidate ? 8 << 20 : -1),
                invalidate ? "Discard a batch with a changed ETag and resume from the last contiguous byte"
                           : "Join bounded ranges including a short final block");
        }
    }

    private static async Task TestDirectRecovery()
    {
        var quiet = new Progress<TransferProgress>();
        int requests = 0;

        var whole = Staged(part: "abcdef", validator: "\"v1\"");
        using (var client = new DirectClient(new Handler(request =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(6);
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        })))
            Check(File.ReadAllText(await client.DownloadAsync(whole, quiet, default)) == "abcdef" && requests == 1,
                "Deliver a complete partial file when the server answers 416 bytes */N");

        requests = 0;
        var changed = Staged(part: "abcdef", validator: "\"v1\"");
        using (var client = new DirectClient(new Handler(request =>
        {
            requests++;
            if (request.Headers.Range == null) return Body(HttpStatusCode.OK, "ghijkl", etag: "\"v9\"");
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(6);
            response.Headers.ETag = new EntityTagHeaderValue("\"v9\"");
            return response;
        })))
            Check(File.ReadAllText(await client.DownloadAsync(changed, quiet, default)) == "ghijkl" && requests == 2,
                "Download again when a 416 belongs to a changed file");

        var finished = Staged(done: "kept");
        using (var client = new DirectClient(new Handler(_ => throw new Exception("Requested a finished file again."))))
            Check(File.ReadAllText(await client.DownloadAsync(finished, quiet, default)) == "kept",
                "Retry only the delivery of a finished transfer");

        requests = 0;
        var messages = new List<string>();
        var dropped = Staged();
        using (var client = new DirectClient(new Handler(request =>
        {
            if (requests++ == 0)
                return Body(HttpStatusCode.OK, "abc", 6, _ => throw new IOException("Connection reset by peer"), "\"v2\"");
            Check(request.Headers.Range?.ToString() == "bytes=3-" && request.Headers.IfRange?.ToString() == "\"v2\"",
                "Resume the interrupted attempt from the partial file");
            var response = Body(HttpStatusCode.PartialContent, "def", etag: "\"v2\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(3, 5, 6);
            return response;
        })) { RetryDelay = TimeSpan.Zero })
        {
            var progress = new Recorder(messages);
            Check(File.ReadAllText(await client.DownloadAsync(dropped, progress, default)) == "abcdef"
                  && messages.Any(m => m.Contains("Retrying (2 of 3)")), "Retry a dropped connection automatically");
        }

        requests = 0;
        var stalled = Staged();
        using (var client = new DirectClient(new Handler(_ =>
        {
            requests++;
            return Body(HttpStatusCode.OK, "", 6, token => Task.Delay(Timeout.Infinite, token));
        })) { IdleTimeout = TimeSpan.FromMilliseconds(100), RetryDelay = TimeSpan.Zero })
        {
            try
            {
                await client.DownloadAsync(stalled, quiet, default);
                throw new Exception("Accepted a stalled transfer.");
            }
            catch (IOException error)
            {
                Check(error.Message.Contains("No data arrived") && requests == 3, "Report a stalled server clearly after three attempts");
            }
        }

        requests = 0;
        using (var client = new DirectClient(new Handler(_ => requests++ == 0
                   ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Body(HttpStatusCode.OK, "ok")))
               { RetryDelay = TimeSpan.Zero })
            Check(File.ReadAllText(await client.DownloadAsync(Staged(), quiet, default)) == "ok", "Retry a temporary server error");

        requests = 0;
        using (var client = new DirectClient(new Handler(_ =>
               {
                   requests++;
                   return new HttpResponseMessage(HttpStatusCode.NotFound);
               })) { RetryDelay = TimeSpan.Zero })
        {
            try
            {
                await client.DownloadAsync(Staged(), quiet, default);
                throw new Exception("Accepted a missing file.");
            }
            catch (HttpRequestException) { Check(requests == 1, "Do not retry a missing file"); }
        }
    }

    private sealed class Recorder(List<string> messages) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value)
        {
            lock (messages) messages.Add(value.Detail);
        }
    }

    // Raw UTF-8 and Latin-1 in Content-Disposition, as written by many PHP scripts and older servers.
    private static async Task TestHeaderEncoding()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        byte[][] names = [Encoding.UTF8.GetBytes("café 日本.pdf"), Encoding.Latin1.GetBytes("café.pdf")];
        var server = Task.Run(async () =>
        {
            foreach (var name in names)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\nContent-Disposition: attachment; filename=\""), stop.Token);
                await stream.WriteAsync(name, stop.Token);
                await stream.WriteAsync("\"\r\n\r\n"u8.ToArray(), stop.Token);
            }
        });
        using var direct = new DirectClient();
        var url = new Uri($"http://{listener.LocalEndpoint}/download.php");
        var utf8 = await direct.PreviewAsync(url, stop.Token);
        var latin1 = await direct.PreviewAsync(url, stop.Token);
        await server;
        Check(utf8.Name == "café 日本.pdf" && latin1.Name == "café.pdf", "Read UTF-8 and Latin-1 file names from Content-Disposition");
    }

    // Runs on the UI context like the real queue, so progress callbacks are processed in order.
    private static async Task TestProcessingGate()
    {
        var converting = new Download
        {
            Title = "Mix", Folder = Root, Url = Links.Parse("https://example.org/mix"), Format = new(Output.MP3),
            State = TransferState.Active, Progress = new(null, "Converting audio…", Processing: true)
        };
        Check(converting is { Processing: true, CanPause: false, CanCancel: true, CanAct: false, ActionLabel: "Finishing…" },
            "Do not offer pause while FFmpeg writes the final file");

        var transfer = new ConvertingTransfer();
        var session = new Session { Folder = Root };
        var queue = new TransferQueue(session, transfer);
        var job = new Download { Title = "Mix", Folder = Root, Url = converting.Url, Format = new(Output.MP3) };
        queue.Add([job]);
        for (int i = 0; i < 100 && !job.Processing; i++) await Task.Delay(10);
        queue.Stop([job]);
        Check(job is { IsActive: true, Stopping: false } && queue.Finishing.Single() == job, "Ignore pause during post-processing");
        var shutdown = queue.ShutdownAsync();
        await Task.Delay(100);
        Check(!shutdown.IsCompleted, "Let a running conversion finish before quitting");
        transfer.Release.SetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        Check(job.IsComplete, "Complete the conversion and then quit");

        var forced = new ConvertingTransfer();
        var second = new TransferQueue(new Session { Folder = Root }, forced);
        var interrupted = new Download { Title = "Mix", Folder = Root, Url = converting.Url, Format = new(Output.MP3) };
        second.Add([interrupted]);
        for (int i = 0; i < 100 && !interrupted.Processing; i++) await Task.Delay(10);
        _ = second.ShutdownAsync();
        await second.ShutdownAsync(interrupt: true).WaitAsync(TimeSpan.FromSeconds(5));
        Check(interrupted.IsPaused, "Interrupt a conversion only when asked to quit at once");
    }

    private sealed class ConvertingTransfer : ITransfer
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> StartAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
        {
            progress.Report(new(null, "Converting audio…", Processing: true));
            await Release.Task.WaitAsync(token);
            return Path.Combine(Root, "converted.mp3");
        }

        public void Discard(Download job) { }
    }
}
