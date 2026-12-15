using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Downbender;
using Downbender.Core;

internal static partial class Tests
{
    private sealed class MediaProgress : IProgress<TransferProgress>
    {
        public bool ReceivedProgress { get; private set; }
        public bool Processing { get; private set; }
        public void Report(TransferProgress value)
        {
            ReceivedProgress |= value.Detail != "Starting yt-dlp…";
            Processing |= value.Processing;
        }
    }
    private static async Task TestBrowser(string? tools)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var received = new List<Uri>();
        var server = BrowserBridge.ListenAsync(link => { received.Add(link); return true; }, stop.Token);
        if (server.IsFaulted) await server;
        async Task<bool> Send(string url)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { command = "enqueue", url });
            using var input = new MemoryStream([.. BitConverter.GetBytes(json.Length), .. json]);
            using var output = new MemoryStream();
            if (OperatingSystem.IsWindows() && tools != null)
            {
                var host = Path.Combine(Path.GetFullPath(tools), "..", "Downbender.exe");
                using var process = Process.Start(new ProcessStartInfo(host)
                {
                    ArgumentList = { BrowserBridge.Origin, "--parent-window=0" },
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
                })!;
                await input.CopyToAsync(process.StandardInput.BaseStream, stop.Token);
                process.StandardInput.Close();
                await process.StandardOutput.BaseStream.CopyToAsync(output, stop.Token);
                await process.WaitForExitAsync(stop.Token);
            }
            else await BrowserBridge.RunHostAsync(input, output);
            byte[] reply = output.ToArray();
            Check(BitConverter.ToInt32(reply) == reply.Length - 4, "Frame the browser response");
            using var message = JsonDocument.Parse(reply.AsMemory(4));
            return message.RootElement.GetProperty("ok").GetBoolean();
        }

        Check(!await Send("file:///private/local.txt"), "Reject non-web URLs from the native host");
        Check(await Send("https://example.org/movie?a=1&b=2"), "Confirm delivery to the open window");
        stop.Cancel();
        try { await server; } catch (OperationCanceledException) { }
        Check(received.Count == 1 && received[0].Query == "?a=1&b=2", "Forward only the requested web link");
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(respond(request));
    }

    private static async Task TestDirect()
    {
        var job = Job();
        var progress = new Progress<TransferProgress>();
        Directory.CreateDirectory(job.Staging);
        File.WriteAllText(Path.Combine(Root, "file.zip"), "keep");
        File.WriteAllText(Path.Combine(job.Staging, "file.part"), "abc");
        File.WriteAllText(Path.Combine(job.Staging, "if-range"), "\"v1\"");
        using var direct = new DirectClient(new Handler(request =>
        {
            Check(request.Headers.Range?.ToString() == "bytes=3-" && request.Headers.IfRange?.ToString() == "\"v1\"",
                "Send a conditional range for a partial file");
            var content = new StringContent("def");
            content.Headers.ContentRange = new ContentRangeHeaderValue(3, 5, 6);
            return new(HttpStatusCode.PartialContent) { Content = content };
        }));
        var result = await direct.DownloadAsync(job, progress, default);
        Check(File.ReadAllText(result) == "abcdef", "Reassemble a partial response");
        Check(result.EndsWith("file (1).zip") && File.ReadAllText(Path.Combine(Root, "file.zip")) == "keep", "Keep existing files intact");

        File.WriteAllText(Path.Combine(job.Staging, "file.part"), "old");
        using var changed = new DirectClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent("new") }));
        result = await changed.DownloadAsync(job, progress, default);
        Check(File.ReadAllText(result) == "new", "Restart when the server ignores the range");

        using var downgrade = new DirectClient(new Handler(_ => new(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri("http://example.org/file.zip") } }));
        try
        {
            await downgrade.PreviewAsync(job.Url, default);
            throw new Exception("Allowed an HTTPS downgrade.");
        }
        catch (InvalidDataException) { Check(true, "Refuse an HTTPS downgrade"); }
    }

    // Real tools and a loopback-only source, requiring no external video service.
    private static async Task TestMedia(string tools)
    {
        var wav = new byte[16044];
        using (var writer = new BinaryWriter(new MemoryStream(wav)))
        {
            writer.Write("RIFF"u8);
            writer.Write(wav.Length - 8);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(wav.Length - 44);
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 16044\r\nContent-Type: audio/wav\r\nConnection: close\r\n\r\n"u8.ToArray());
                await stream.WriteAsync(wav);
            }
        });
        var uri = new Uri($"http://{listener.LocalEndpoint}/sound.wav");
        var media = new MediaClient(tools);
        using var direct = new DirectClient();
        try
        {
            var preview = await direct.PreviewAsync(uri, stop.Token);
            Check(preview.Size == wav.Length, "Inspect an HTTP file on loopback");
            var engine = new TransferEngine(direct, media);
            var file = new Download { Title = preview.Name, Url = uri, Format = new(Output.File), Folder = Root };
            var original = await engine.StartAsync(file, new Progress<TransferProgress>(), stop.Token);
            Check(File.ReadAllBytes(original).SequenceEqual(wav), "Download a byte-identical file on loopback");
            var probe = await media.InspectAsync(uri, false, stop.Token);
            Check(probe.Entries.Count == 1, "Analyze local media with yt-dlp");
            var job = new Download { Title = "Sound", Url = uri, Format = new(Output.MP3), Folder = Root };
            var progress = new MediaProgress();
            string path = await engine.StartAsync(job, progress, stop.Token);
            Check(progress.ReceivedProgress, "Read progress from the real media engine");
            Check(path.EndsWith(".mp3") && new FileInfo(path).Length > 100 && !Directory.Exists(job.Staging),
                "Download and extract MP3 with yt-dlp and FFmpeg in a path containing spaces");
            Check(progress.Processing, "Report FFmpeg post-processing so pausing can be disabled");

            // What a pause, crash or power cut during the conversion leaves behind: the complete
            // source and a truncated MP3 that yt-dlp would otherwise report as already converted.
            byte[] converted = File.ReadAllBytes(path);
            var resumed = new Download { Title = "Sound", Url = uri, Format = new(Output.MP3), Folder = Root };
            Directory.CreateDirectory(resumed.Staging);
            File.WriteAllBytes(Path.Combine(resumed.Staging, "sound.wav"), wav);
            File.WriteAllBytes(Path.Combine(resumed.Staging, "sound.mp3"), converted[..(converted.Length / 2)]);
            string redone = await engine.StartAsync(resumed, new MediaProgress(), stop.Token);
            Check(File.ReadAllBytes(redone).Length == converted.Length,
                "Convert again after an interrupted conversion instead of delivering a truncated file");
        }
        finally
        {
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) { }
        }
    }
}
