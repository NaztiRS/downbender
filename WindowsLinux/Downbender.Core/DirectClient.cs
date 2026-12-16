using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Downbender.Core;

public record FileInfoPreview(string Name, long? Size)
{
    public static string Bytes(long value) => value switch
    {
        >= 1L << 30 => $"{value / (double)(1L << 30):0.00} GiB",
        >= 1 << 20 => $"{value / (double)(1 << 20):0.0} MiB",
        >= 1024 => $"{value / 1024d:0.0} KiB",
        _ => $"{value} B"
    };
}

public sealed class DirectClient(HttpMessageHandler? handler = null) : IDisposable
{
    // Same budget as the macOS app: two automatic retries after a transient failure.
    private const int MaxAttempts = 3;

    private readonly HttpClient http = new(handler ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // Many servers send raw UTF-8 in Content-Disposition without filename*, which the HTTP
        // default (Latin-1) would turn into "cafÃ©".
        ResponseHeaderEncodingSelector = (name, _) =>
            name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) ? Utf8OrLatin1.Instance : null
    }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>How long a transfer may receive nothing before it counts as interrupted.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Wait before the first automatic retry; each later retry waits proportionally longer.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    public void Dispose() => http.Dispose();

    // A failure worth retrying: the partial file stays and the next attempt resumes from it.
    private sealed class Interruption(string message, Exception? inner = null) : IOException(message, inner);

    private async Task<HttpResponseMessage> SendAsync(Uri url, HttpMethod method,
        CancellationToken token, long offset = 0, RangeConditionHeaderValue? validator = null, long? end = null)
    {
        for (int redirects = 0; redirects <= 10; redirects++)
        {
            if (!Links.IsWeb(url)) throw new InvalidDataException(Tr.T("Invalid download URL."));
            using var request = new HttpRequestMessage(method, url);
            request.Headers.UserAgent.ParseAdd("Downbender/1.0");
            if (validator != null)
            {
                request.Headers.Range = new RangeHeaderValue(offset, end);
                request.Headers.IfRange = validator;
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (response.Headers.Location is not Uri location || !Uri.TryCreate(url, location, out var next)
                    || !Links.IsWeb(next) || (url.Scheme == "https" && next.Scheme != "https"))
                    throw new InvalidDataException(Tr.T("Blocked an unsafe redirect."));
                url = next;
            }
        }
        throw new InvalidDataException(Tr.T("Too many redirects."));
    }

    private async Task<HttpResponseMessage> RequestAsync(Uri url, CancellationToken token,
        long offset = 0, RangeConditionHeaderValue? validator = null)
    {
        HttpResponseMessage response;
        try { response = await SendAsync(url, HttpMethod.Get, token, offset, validator); }
        catch (TaskCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new Interruption(Tr.T("{0} did not respond within {1} seconds.", url.Host, http.Timeout.TotalSeconds.ToString("0")), error);
        }
        catch (HttpRequestException error) when (!token.IsCancellationRequested)
        {
            throw new Interruption(Tr.T("Could not connect to {0}. {1}", url.Host, error.Message), error);
        }
        int code = (int)response.StatusCode;
        if (code is 408 or 429 or >= 500)
        {
            response.Dispose();
            throw new Interruption(Tr.T("{0} answered HTTP {1}.", url.Host, code));
        }
        return response;
    }

    public async Task<FileInfoPreview> PreviewAsync(Uri url, CancellationToken token)
    {
        try
        {
            using var response = await SendAsync(url, HttpMethod.Head, token);
            if (response.IsSuccessStatusCode)
            {
                var disposition = response.Content.Headers.ContentDisposition;
                string name = disposition?.FileNameStar ?? disposition?.FileName ?? Links.FileName(url);
                return new(Files.SafeName(name), response.Content.Headers.ContentLength);
            }
        }
        catch (HttpRequestException) { } // Some servers only support GET.
        return new(Links.FileName(url), null);
    }

    public async Task<string> DownloadAsync(Download job, IProgress<TransferProgress> progress, CancellationToken token)
    {
        string part = Path.Combine(job.Staging, "file.part");
        // Marks a finished transfer, so a failed delivery (a share without streams, a locked
        // folder) is retried without downloading the file again.
        string done = Path.Combine(job.Staging, "file.done");
        if (!File.Exists(done))
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await TransferAsync(job, part, progress, token, attempt == 1);
                    break;
                }
                catch (Interruption error) when (attempt < MaxAttempts && !token.IsCancellationRequested)
                {
                    progress.Report(new(null, Tr.T("{0} Retrying ({1} of {2})…", error.Message, attempt + 1, MaxAttempts)));
                    await Task.Delay(RetryDelay * attempt, token);
                }
            }
            File.Move(part, done);
        }
        token.ThrowIfCancellationRequested();
        return Files.Deliver(job, done, job.Title);
    }

    private async Task TransferAsync(Download job, string part, IProgress<TransferProgress> progress, CancellationToken token, bool allowParallel)
    {
        string tag = Path.Combine(job.Staging, "if-range");
        string host = job.Url.Host;
        long offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        RangeConditionHeaderValue? validator = null;
        if (offset > 0 && File.Exists(tag))
            RangeConditionHeaderValue.TryParse(await File.ReadAllTextAsync(tag, token), out validator);

        // A changed entity gets a 200 response, which must replace the partial file.
        var response = await RequestAsync(job.Url, token, offset, validator);
        if (validator != null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // Nothing is left to request when the partial file is already whole ("bytes */<offset>").
            bool whole = response.Content.Headers.ContentRange is { Unit: "bytes", HasRange: false, Length: long length }
                && length == offset && SameEntity(validator, response);
            response.Dispose();
            if (whole) return;
            response = await RequestAsync(job.Url, token);
            validator = null;
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
            var headers = response.Content.Headers;
            var range = headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (validator == null || range?.Unit != "bytes" || range.From != offset ||
                    range.Length == null || range.To != range.Length - 1 || !SameEntity(validator, response))
                    throw new InvalidDataException(Tr.T("Invalid partial download response."));
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                offset = 0;
                File.Delete(tag);
                File.Delete(part);
                string? marker = response.Headers.ETag is { IsWeak: false } etag
                    ? etag.ToString() : headers.LastModified?.ToString("R");
                if (marker != null) await File.WriteAllTextAsync(tag, marker, token);
            }
            else throw new InvalidDataException(Tr.T("The server did not return a file."));

            long? total = offset > 0 ? range!.Length : headers.ContentLength;
            var root = Path.GetPathRoot(job.Folder)!;
            if (total.HasValue && !root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace < total - offset)
                throw new IOException(Tr.T("Not enough free disk space."));

            if (allowParallel && total.HasValue && total.Value - offset >= 16L << 20 &&
                response.Headers.AcceptRanges.Contains("bytes") && headers.ContentEncoding.Count == 0 &&
                response.Headers.ETag is { IsWeak: false, Tag: not "*" } strong)
            {
                response.Dispose();
                if (await DownloadRangesAsync(job.Url, part, offset, total.Value, strong, progress, token)) return;
                // Only complete, contiguous batches were appended. Resume with the existing validator.
                await TransferAsync(job, part, progress, token, false);
                return;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var input = await response.Content.ReadAsStreamAsync(token);
            await using (var output = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None, 65536, true))
            {
                long received = offset;
                var buffer = new byte[65536];
                var clock = Stopwatch.StartNew();
                long nextReport = 0;
                while (true)
                {
                    timeout.CancelAfter(IdleTimeout);
                    int count;
                    try { count = await input.ReadAsync(buffer, timeout.Token); }
                    catch (OperationCanceledException error) when (!token.IsCancellationRequested)
                    {
                        throw new Interruption(Tr.T("No data arrived from {0} for {1} seconds.", host, IdleTimeout.TotalSeconds.ToString("0")), error);
                    }
                    catch (IOException error) when (!token.IsCancellationRequested)
                    {
                        throw new Interruption(Tr.T("The connection to {0} was interrupted.", host), error);
                    }
                    if (count == 0) break;
                    // Disk errors (full, removed drive) are not network blips and are not retried.
                    await output.WriteAsync(buffer.AsMemory(0, count), token);
                    received += count;
                    if (clock.ElapsedMilliseconds < nextReport) continue;
                    nextReport = clock.ElapsedMilliseconds + 200;
                    string speed = FileInfoPreview.Bytes((long)((received - offset) / Math.Max(0.1, clock.Elapsed.TotalSeconds)));
                    string size = total.HasValue
                        ? Tr.T("{0} of {1}", FileInfoPreview.Bytes(received), FileInfoPreview.Bytes(total.Value))
                        : FileInfoPreview.Bytes(received);
                    progress.Report(new(total > 0 ? received * 100d / total : null, $"{size}  ·  {speed}/s"));
                }
                if (total.HasValue && received != total)
                    throw new Interruption(Tr.T("{0} sent an incomplete file.", host));
            }
        }
    }

    private async Task<bool> DownloadRangesAsync(Uri url, string part, long start, long total,
        EntityTagHeaderValue tag, IProgress<TransferProgress> progress, CancellationToken token)
    {
        const int block = 2 << 20;
        var buffer = new byte[4 * block];
        var condition = new RangeConditionHeaderValue(tag);
        var clock = Stopwatch.StartNew();
        await using var output = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None, 65536, true);
        long pos = start;
        while (pos < total)
        {
            int length = (int)Math.Min(buffer.Length, total - pos);
            var requests = new List<Task<bool>>(4);
            for (int i = 0; i < length; i += block)
                requests.Add(ReadRangeAsync(pos + i, buffer.AsMemory(i, Math.Min(block, length - i))));
            if ((await Task.WhenAll(requests)).Contains(false)) return false;
            await output.WriteAsync(buffer.AsMemory(0, length), token);
            pos += length;
            string speed = FileInfoPreview.Bytes((long)((pos - start) / Math.Max(0.1, clock.Elapsed.TotalSeconds)));
            string size = Tr.T("{0} of {1}", FileInfoPreview.Bytes(pos), FileInfoPreview.Bytes(total));
            progress.Report(new(pos * 100d / total, $"{size}  ·  {speed}/s"));
        }
        return true;

        async Task<bool> ReadRangeAsync(long first, Memory<byte> target)
        {
            long last = first + target.Length - 1;
            try
            {
                using var response = await SendAsync(url, HttpMethod.Get, token, first, condition, last);
                var headers = response.Content.Headers;
                if (response.StatusCode != HttpStatusCode.PartialContent || !tag.Equals(response.Headers.ETag)
                    || headers.ContentEncoding.Count != 0 || headers.ContentRange is not { Unit: "bytes" } range
                    || range.From != first || range.To != last || range.Length != total
                    || (headers.ContentLength is long size && size != target.Length)) return false;

                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                await using var stream = await response.Content.ReadAsStreamAsync(token);
                while (!target.IsEmpty)
                {
                    idle.CancelAfter(IdleTimeout);
                    int read = await stream.ReadAsync(target, idle.Token);
                    if (read == 0) return false;
                    target = target[read..];
                }
                idle.CancelAfter(IdleTimeout);
                return await stream.ReadAsync(new byte[1], idle.Token) == 0;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
            catch (HttpRequestException) { return false; }
            catch (IOException) { return false; }
        }
    }

    private static bool SameEntity(RangeConditionHeaderValue validator, HttpResponseMessage response) =>
        !(validator.EntityTag is { } expected && response.Headers.ETag is { } actual && !expected.Equals(actual))
        && !(validator.Date is { } modified && response.Content.Headers.LastModified is { } current && modified != current);
}

// Decodes header bytes as UTF-8 when they are valid UTF-8 and as Latin-1, the HTTP default, otherwise.
internal sealed class Utf8OrLatin1 : Encoding
{
    public static readonly Utf8OrLatin1 Instance = new();
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static Encoding For(ReadOnlySpan<byte> bytes)
    {
        try
        {
            Strict.GetCharCount(bytes);
            return Strict;
        }
        catch (DecoderFallbackException) { return Latin1; }
    }

    public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
        UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
    public override int GetCharCount(byte[] bytes, int index, int count) =>
        For(bytes.AsSpan(index, count)).GetCharCount(bytes, index, count);
    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
        For(bytes.AsSpan(byteIndex, byteCount)).GetChars(bytes, byteIndex, byteCount, chars, charIndex);
    public override int GetCharCount(ReadOnlySpan<byte> bytes) => For(bytes).GetCharCount(bytes);
    public override int GetChars(ReadOnlySpan<byte> bytes, Span<char> chars) => For(bytes).GetChars(bytes, chars);
    public override string GetString(byte[] bytes, int index, int count) =>
        For(bytes.AsSpan(index, count)).GetString(bytes, index, count);
    public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);
    public override int GetMaxCharCount(int byteCount) => byteCount + 1;
}
