using Torrentarr.Infrastructure.Services;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Torrentarr.Infrastructure.Endpoints;

/// <summary>qBitrr log search / SSE helpers shared by Host and WebUI.</summary>
public static class LogFileApi
{
    public sealed record TailPayload(string content, long next_bytes, long size, long inode, bool rotated, bool truncated, long start_bytes = 0, long start_inode = 0, long start_line = 1,
        long[]? line_start_bytes = null, long? older_bytes = null);
    private const int MaxWindowBytes = 8 * 1024 * 1024;
    private const int MaxSearchLineBytes = 64 * 1024;
    private sealed class StaleLogMatchException : IOException { }

    private const int LegacyMaxLines = 20000;
    private const int LegacyMaxLineChars = 64 * 1024;
    private const int LegacyMaxTailChars = MaxWindowBytes / 2;
    public const string LegacyTailTruncationNotice = "[Log tail incomplete or truncated]";
    public sealed record LegacyTail(string[] Lines, long TotalLines, bool Truncated)
    {
        public string PlainText => string.Join("\n", Truncated ? Lines.Prepend(LegacyTailTruncationNotice) : Lines);
    }

    // Plain legacy routes use ReadAllLines semantics; standalone JSON historically uses Split('\n').
    // The latter requires an exact line count and therefore one streaming pass over the opened file.
    public static async Task<LegacyTail> ReadLegacyTailAsync(string path, int requestedLines, bool splitLf, CancellationToken ct,
        bool detectEncoding = true)
    {
        ct.ThrowIfCancellationRequested();
        var lines = Math.Clamp(requestedLines, 0, LegacyMaxLines);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            65536, FileOptions.Asynchronous);
        var size = stream.Length;
        var buffer = new byte[65536];
        var prefixLength = await ReadAtMostAsync(stream, buffer.AsMemory(0, (int)Math.Min(4, size)), ct);
        var (encoding, dataStart) = LegacyEncoding(buffer, prefixLength, detectEncoding);
        long start = dataStart;
        var truncated = false;
        if (!splitLf && lines == 0) return new([], 0, false);
        if (!splitLf && encoding.CodePage == Encoding.UTF8.CodePage)
        {
            // UTF-8 CR/LF bytes cannot occur inside a multibyte character. Find the exact
            // start of the requested tail without reading a large ordinary log from the front.
            var floor = Math.Max(dataStart, size - MaxWindowBytes);
            start = floor;
            var separators = 0;
            byte next = 0;
            for (var end = size; end > floor;)
            {
                var begin = Math.Max(floor, end - buffer.Length);
                stream.Position = begin;
                var expected = (int)(end - begin);
                var count = await ReadAtMostAsync(stream, buffer.AsMemory(0, expected), ct);
                if (count != expected)
                {
                    // A concurrent copy-truncate invalidated the byte window. Stay bounded and report it.
                    size = Math.Min(size, stream.Length);
                    start = Math.Min(dataStart, size);
                    truncated = true;
                    break;
                }
                for (var i = count - 1; i >= 0; i--)
                {
                    var value = buffer[i];
                    if ((value == (byte)'\n' || value == (byte)'\r' && next != (byte)'\n')
                        && begin + i != size - 1 && ++separators == lines)
                    {
                        start = begin + i + 1;
                        break;
                    }
                    next = value;
                }
                if (separators == lines) break;
                end = begin;
            }
            truncated |= start == floor && floor > dataStart && separators < lines;
        }

        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(buffer.Length)];
        var current = new StringBuilder();
        var retained = new Queue<(string Text, bool Cut)>();
        long total = 0;
        var retainedChars = 0;
        var lineCut = false;
        var sawText = false;
        var skipLf = false;
        var sizeLimited = false;
        void FinishLine()
        {
            total++;
            if (lines > 0)
            {
                if (lineCut && current.Length > 0 && char.IsHighSurrogate(current[current.Length - 1])) current.Length--;
                var text = current.ToString();
                if (lineCut) text += " [Log line truncated]";
                while (retained.Count > 0 && (retained.Count >= lines || retainedChars + text.Length + 1 > LegacyMaxTailChars))
                {
                    if (retained.Count < lines) sizeLimited = true;
                    retainedChars -= retained.Dequeue().Text.Length + 1;
                }
                retained.Enqueue((text, lineCut));
                retainedChars += text.Length + 1;
            }
            current.Clear();
            sawText = lineCut = false;
        }
        void Consume(int count)
        {
            for (var i = 0; i < count; i++)
            {
                var value = chars[i];
                if (skipLf)
                {
                    skipLf = false;
                    if (value == '\n') continue;
                }
                if (value == '\n' || !splitLf && value == '\r')
                {
                    FinishLine();
                    skipLf = !splitLf && value == '\r';
                    continue;
                }
                sawText = true;
                if (lines == 0) continue;
                if (current.Length < LegacyMaxLineChars) current.Append(value);
                else lineCut = true;
            }
        }
        stream.Position = start;
        while (stream.Position < size)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - stream.Position)), ct);
            if (count == 0) { truncated = true; break; }
            Consume(decoder.GetChars(buffer, 0, count, chars, 0, flush: false));
        }
        Consume(decoder.GetChars(buffer, 0, 0, chars, 0, flush: true));
        if (splitLf || sawText) FinishLine();
        ct.ThrowIfCancellationRequested();
        truncated |= retained.Any(line => line.Cut) || sizeLimited && retained.Count < lines
            || requestedLines > LegacyMaxLines && total > LegacyMaxLines;
        return new(retained.Select(line => line.Text).ToArray(), total, truncated);
    }

    private static async Task<int> ReadAtMostAsync(FileStream stream, Memory<byte> data, CancellationToken ct)
    {
        var read = 0;
        while (read < data.Length)
        {
            var count = await stream.ReadAsync(data[read..], ct);
            if (count == 0) break;
            read += count;
        }
        return read;
    }

    private static (Encoding Encoding, int Offset) LegacyEncoding(byte[] prefix, int count, bool detectEncoding)
    {
        var bytes = prefix.AsSpan(0, count);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) return (Encoding.UTF8, 3);
        if (detectEncoding)
        {
            var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            if (bytes.StartsWith(Encoding.UTF32.Preamble)) return (Encoding.UTF32, 4);
            if (bytes.StartsWith(utf32Be.Preamble)) return (utf32Be, 4);
            if (bytes.StartsWith(Encoding.Unicode.Preamble)) return (Encoding.Unicode, 2);
            if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return (Encoding.BigEndianUnicode, 2);
        }
        return (Encoding.UTF8, 0);
    }


    public static async Task<IResult> TailFromRequestAsync(string logsRoot, string name, HttpRequest request, CancellationToken ct)
    {
        var path = ResolveLogFile(logsRoot, name);
        if (path is null) return Results.BadRequest(new { error = "Invalid log file name" });
        try
        {
            var payload = await ReadWindowAsync(path, request, ct);
            return Results.Ok(payload);
        }
        catch (StaleLogMatchException) { return Results.Conflict(new { error = "This log changed; run the search again." }); }
        catch (FileNotFoundException) { return Results.NotFound(new { error = "Log file not found" }); }
        catch (DirectoryNotFoundException) { return Results.NotFound(new { error = "Log file not found" }); }
    }

    public static async Task<TailPayload> ReadWindowAsync(string path, HttpRequest request, CancellationToken ct)
    {
        static long Number(HttpRequest req, string key, long fallback = 0) =>
            long.TryParse(req.Query[key], out var value) ? Math.Max(0, value) : fallback;
        var lines = (int)Math.Clamp(Number(request, "lines", 2000), 1, 20000);
        var offset = (int)Math.Min(Number(request, "offset"), 100000);
        var around = Number(request, "around_line");
        var aroundByte = Number(request, "around_byte", -1);
        var matchEnd = Number(request, "match_end");
        var matchInode = Number(request, "match_inode", -1);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = stream.Length;
        var since = Number(request, "since_bytes");
        var generation = Number(request, "inode");
        var delta = request.Query.ContainsKey("since_bytes") && !request.Query.ContainsKey("before_bytes");
        var rotated = delta && (since > size || (generation != 0 && generation != await CursorFingerprintAsync(stream, since, ct)));

        var history = request.Query.ContainsKey("before_bytes");
        var before = Number(request, "before_bytes", size);
        var historyAnchor = request.Query.ContainsKey("since_bytes") ? since : before;
        if (history && (before > size || historyAnchor > size || (generation != 0 && generation != await CursorFingerprintAsync(stream, historyAnchor, ct))))
        {
            rotated = true;
            before = size;
        }
        long windowStart = 0;
        long windowEnd = history ? before : size;
        var startLine = Math.Max(1, around - lines / 2);
        if (aroundByte >= 0)
        {
            if (around <= 0 || matchEnd <= aroundByte || matchEnd > size
                || matchEnd - aroundByte > MaxSearchLineBytes + 1
                || matchInode != await CursorFingerprintAsync(stream, matchEnd, ct))
                throw new StaleLogMatchException();
            windowStart = Math.Max(0, aroundByte - (MaxWindowBytes - (matchEnd - aroundByte)) / 2);
            windowEnd = windowStart + Math.Min(size - windowStart, MaxWindowBytes);
        }
        else if (around > 0)
        {
            // Locate actual byte boundaries; StreamReader.Position includes read-ahead bytes.
            var buffer = new byte[65536];
            long position = 0, line = 1;
            windowEnd = 0;
            stream.Position = 0;
            var started = Stopwatch.GetTimestamp();
            while (position < Math.Min(size, SearchMaxBytes) && Stopwatch.GetElapsedTime(started).TotalSeconds < SearchMaxSeconds)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, Math.Min(size, SearchMaxBytes) - position)), ct);
                if (count == 0) break;
                var done = false;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] != (byte)'\n') continue;
                    var boundary = position + i + 1;
                    if (line < startLine) windowStart = boundary;
                    else windowEnd = boundary;
                    if (++line >= startLine + lines) { done = true; break; }
                }
                position += count;
                if (done) break;
            }
            if (windowEnd < windowStart) windowEnd = windowStart;
        }
        var start = around > 0 ? windowStart
            : delta && !rotated ? since : Math.Max(0, windowEnd - MaxWindowBytes);
        var length = (int)Math.Min(windowEnd - start, MaxWindowBytes);
        stream.Seek(start, SeekOrigin.Begin);
        var bytes = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(read, length - read), ct);
            if (count == 0) break;
            read += count;
        }
        // Delta cursors stop at a complete line, so partial writes and UTF-8 characters are retried.
        var complete = read == 0 ? -1 : Array.LastIndexOf(bytes, (byte)'\n', read - 1, read);
        if (delta && !rotated && aroundByte < 0)
        {
            // Skip a record that cannot fit in a window. The preceding byte also
            // identifies its continuation on a later request or SSE reconnect.
            var consumed = complete < 0 && read == MaxWindowBytes ? read : complete + 1;
            var firstByte = 0;
            if (start > 0 && complete >= 0)
            {
                stream.Position = start - 1;
                if (stream.ReadByte() != (byte)'\n') firstByte = Array.IndexOf(bytes, (byte)'\n', 0, complete + 1) + 1;
            }
            var deltaStarts = new List<long>();
            for (var at = firstByte; at <= complete;)
            {
                deltaStarts.Add(start + at);
                at = Array.IndexOf(bytes, (byte)'\n', at, complete - at + 1) + 1;
                if (deltaStarts.Count < 20000) continue;
                consumed = at;
                complete = at - 1;
                break;
            }
            var content = Encoding.UTF8.GetString(bytes, firstByte, complete + 1 - firstByte);
            var next = start + consumed;
            return new(content, next, size, await CursorFingerprintAsync(stream, next, ct), false, next < size,
                line_start_bytes: deltaStarts.ToArray());
        }
        var boundaries = new List<int> { 0 };
        for (var i = 0; i <= complete; i++)
            if (bytes[i] == (byte)'\n') boundaries.Add(i + 1);
        var first = 0;
        if (start > 0)
        {
            stream.Position = start - 1;
            if (stream.ReadByte() != (byte)'\n') first = Math.Min(1, boundaries.Count - 1);
        }
        var end = Math.Max(first, boundaries.Count - 1 - (around > 0 || history ? 0 : offset));
        if (aroundByte >= 0)
        {
            var match = boundaries.BinarySearch((int)(aroundByte - start));
            if (match < first || match >= boundaries.Count - 1 || start + boundaries[match + 1] != matchEnd)
                throw new StaleLogMatchException();
            first = Math.Max(first, match - lines / 2);
            end = Math.Min(end, first + lines);
            startLine = around - (match - first);
        }
        else
            first = Math.Max(first, end - lines);
        var startBytes = start + boundaries[first];
        var cursor = start + complete + 1;
        var lineStarts = boundaries.Skip(first).Take(end - first).Select(at => start + at).ToArray();
        // Keep blank records; only omit the last record separator from the legacy content shape.
        var text = Encoding.UTF8.GetString(bytes, boundaries[first], Math.Max(0, boundaries[end] - boundaries[first] - 1));
        // A window containing just the suffix of one oversized record may have no complete lines.
        // Advance the history cursor across those bytes; clients must not interpret empty text as EOF.
        var older = lineStarts.Length == 0 ? start : startBytes;
        return new(text, cursor, size, await CursorFingerprintAsync(stream, cursor, ct), rotated,
            older > 0 || cursor < size, startBytes, await CursorFingerprintAsync(stream, startBytes, ct),
            around > 0 ? startLine : 1, lineStarts, older);
    }

    // Fingerprint both ends of the consumed window: stable on append, detects replacement and copy-truncate.
    private static async Task<long> CursorFingerprintAsync(FileStream stream, long boundary, CancellationToken ct)
    {
        var first = (int)Math.Min(512, boundary);
        var last = (int)Math.Min(512, boundary - first);
        var bytes = new byte[first + last];
        stream.Position = 0;
        await stream.ReadExactlyAsync(bytes.AsMemory(0, first), ct);
        stream.Position = boundary - last;
        await stream.ReadExactlyAsync(bytes.AsMemory(first, last), ct);
        return Fingerprint(bytes);
    }

    private static long SearchCursorFingerprint(FileStream stream, long boundary)
    {
        var position = stream.Position;
        try
        {
            var first = (int)Math.Min(512, boundary);
            var last = (int)Math.Min(512, boundary - first);
            Span<byte> bytes = stackalloc byte[first + last];
            stream.Position = 0;
            stream.ReadExactly(bytes[..first]);
            stream.Position = boundary - last;
            stream.ReadExactly(bytes[first..]);
            return Fingerprint(bytes);
        }
        finally { stream.Position = position; }
    }

    private static long Fingerprint(ReadOnlySpan<byte> bytes)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return (long)(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash) & ((1UL << 53) - 1));
    }

    public const int SearchMaxMatchesDefault = 200;
    public const int SearchMaxMatchesHard = 1000;
    public const int SearchContextHard = 10;
    public const int RegexPatternMax = 256;
    public const long SearchMaxBytes = 80L * 1024 * 1024;
    public const double SearchMaxSeconds = 8.0;
    public const double SsePollSeconds = 0.75;
    public const double SsePingSeconds = 15.0;
    public const double SseMaxSeconds = 120.0;


    /// <summary>
    /// Make a stable, on-disk snapshot of a log that may be appended or rotated while
    /// being downloaded. DeleteOnClose prevents lingering temporary files.
    /// </summary>
    public static async Task<Stream> CreateDownloadSnapshotAsync(string path, CancellationToken ct)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"torrentarr-download-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read,
            BufferSize = 65536,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        // The source log may contain secrets. Restrict the snapshot from its first byte.
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var snapshot = new FileStream(tempPath, options);
        try
        {
            await using (var source = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous))
                await source.CopyToAsync(snapshot, ct);
            snapshot.Position = 0;
            return snapshot;
        }
        catch
        {
            await snapshot.DisposeAsync();
            throw;
        }
    }

    private static readonly Regex FileName = new(
        @"^(?<stream>.+?)(?:-(?<date>\d{8}))?(?:_\d{3,})?\.log(?:\.\d+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool IsValidLogFileName(string name) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Contains('/')
        && !name.Contains('\\')
        && !name.Contains("..")
        && FileName.IsMatch(name);

    public static IEnumerable<string> ListFiles(string logsRoot) =>
        Directory.Exists(logsRoot)
            ? Directory.EnumerateFiles(Path.GetFullPath(logsRoot)).Where(file => IsValidLogFileName(Path.GetFileName(file))).OrderDescending(StringComparer.Ordinal)
            : [];

    public static string? ResolveLogFile(string logsRoot, string name)
    {
        if (!IsValidLogFileName(name))
            return null;
        var root = Path.GetFullPath(logsRoot);
        var candidate = Path.GetFullPath(Path.Combine(root, Path.GetFileName(name)));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !string.Equals(candidate, root, StringComparison.Ordinal))
            return null;
        return candidate;
    }

    public static IResult SearchFromRequest(string logsRoot, string name, HttpRequest request)
    {
        int? maxMatches = int.TryParse(request.Query["max_matches"].FirstOrDefault(), out var mm) ? mm : null;
        int? context = int.TryParse(request.Query["context"].FirstOrDefault(), out var ctx) ? ctx : null;
        return Search(
            logsRoot,
            name,
            request.Query["q"].FirstOrDefault(),
            request.Query["case"].FirstOrDefault(),
            request.Query["regex"].FirstOrDefault(),
            request.Query["include_rotated"].FirstOrDefault(),
            maxMatches,
            context,
            request.Query["include_dates"].FirstOrDefault() == "1",
            request.Query["levels"].FirstOrDefault(), request.HttpContext.RequestAborted);
    }

    public static IResult Search(
        string logsRoot,
        string name,
        string? query,
        string? caseFlag,
        string? regexFlag,
        string? includeRotatedFlag,
        int? maxMatches,
        int? context,
        bool includeDates = false,
        string? levelFilter = null,
        CancellationToken ct = default)
    {
        var q = (query ?? "").Trim();
        if (string.IsNullOrEmpty(q))
            return Results.BadRequest(new { error = "query is required" });

        var caseSensitive = caseFlag is "1" or "true" or "True";
        var useRegex = regexFlag is "1" or "true" or "True";
        var includeRotated = includeRotatedFlag is not ("0" or "false" or "False");
        var matchCap = Math.Clamp(maxMatches ?? SearchMaxMatchesDefault, 1, SearchMaxMatchesHard);
        var contextN = Math.Clamp(context ?? 2, 0, SearchContextHard);

        Func<string, bool>? matcher;
        try
        {
            matcher = CompileMatcher(q, caseSensitive, useRegex);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        var files = SiblingLogFiles(logsRoot, name, includeRotated, includeDates);
        if (files.Count == 0)
            return Results.NotFound(new { error = "not found" });

        var levels = (levelFilter ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeLevel).ToHashSet(StringComparer.Ordinal);
        var (matches, truncated) = SearchFiles(files, matcher, matchCap, contextN, levels, ct);
        return Results.Ok(new
        {
            query = q,
            truncated,
            matches,
            files_searched = files.Select(f => Path.GetFileName(f)).ToList()
        });
    }

    public static Task StreamAsync(HttpContext ctx, string logsRoot, string name, CancellationToken ct) =>
        StreamAsync(ctx, logsRoot, name, ct, path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    internal static async Task StreamAsync(HttpContext ctx, string logsRoot, string name, CancellationToken ct,
        Func<string, FileStream> openPlainLog)
    {
        using var lifetime = ctx.CreateWebUIStreamLifetime(ct);
        try { await StreamCoreAsync(ctx, logsRoot, name, lifetime.Token, openPlainLog); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    private static async Task StreamCoreAsync(HttpContext ctx, string logsRoot, string name, CancellationToken ct,
        Func<string, FileStream> openPlainLog)
    {
        var path = ResolveLogFile(logsRoot, name);
        if (path == null || !File.Exists(path))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { error = "not found" }, ct);
            return;
        }

        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Response.Headers.Connection = "keep-alive";

        if (ctx.Request.Query["format"] == "json")
        {
            var startedAt = DateTime.UtcNow;
            TailPayload? latest = null;
            while (!ct.IsCancellationRequested && (DateTime.UtcNow - startedAt).TotalSeconds < SseMaxSeconds)
            {
                try
                {
                    var payload = await ReadWindowAsync(path, ctx.Request, ct);
                    latest = payload;
                    await ctx.Response.WriteAsync($"event: {(payload.rotated ? "rotated" : "append")}\ndata: {System.Text.Json.JsonSerializer.Serialize(payload)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(ctx.Request.QueryString.Value ?? "");
                    query["since_bytes"] = payload.next_bytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    query["inode"] = payload.inode.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    ctx.Request.Query = new QueryCollection(query);
                    await Task.Delay(TimeSpan.FromSeconds(SsePollSeconds), ct);
                }
                catch (FileNotFoundException) { await Task.Delay(TimeSpan.FromSeconds(SsePollSeconds), ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            }
            if (!ct.IsCancellationRequested && latest is not null)
            {
                await ctx.Response.WriteAsync($"event: reconnect\ndata: {System.Text.Json.JsonSerializer.Serialize(latest)}\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
            return;
        }

        var started = DateTime.UtcNow;
        var lastPing = DateTime.UtcNow;
        long lastLength = 0;
        long lastFingerprint = 0;
        var discardLine = false;
        var initialized = false;

        while (!ct.IsCancellationRequested)
        {
            if ((DateTime.UtcNow - started).TotalSeconds >= SseMaxSeconds)
                break;

            try
            {
                await using var fs = openPlainLog(path);
                var length = fs.Length;
                if (!initialized)
                {
                    if (length > 0)
                    {
                        fs.Position = length - 1;
                        discardLine = fs.ReadByte() != '\n';
                    }
                    lastFingerprint = await CursorFingerprintAsync(fs, length, ct);
                    lastLength = length;
                    initialized = true;
                }
                // A rotated log can have the same size as its predecessor.
                else if (lastLength > length || (lastLength > 0
                    && lastFingerprint != await CursorFingerprintAsync(fs, lastLength, ct)))
                {
                    lastLength = 0;
                    lastFingerprint = 0;
                    discardLine = false;
                }

                if (length > lastLength)
                {
                    fs.Position = lastLength;
                    var bytes = new byte[(int)Math.Min(length - lastLength, MaxWindowBytes)];
                    var count = await fs.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
                    var lastNewline = count == 0 ? -1 : Array.LastIndexOf(bytes, (byte)'\n', count - 1, count);
                    // shortcut: skip records beyond the log window cap rather than buffering them unboundedly.
                    var oversized = lastNewline < 0 && count == MaxWindowBytes;
                    var consumed = oversized ? count : lastNewline + 1;
                    if (consumed > 0)
                    {
                        // Set the verified cursor before emitting; a concurrent truncate can invalidate this read.
                        var boundary = lastLength + consumed;
                        lastFingerprint = await CursorFingerprintAsync(fs, boundary, ct);
                        lastLength = boundary;
                        var skipFirst = discardLine;
                        discardLine = oversized;
                        var wroteLine = false;
                        for (var start = 0; start <= lastNewline;)
                        {
                            var newline = Array.IndexOf(bytes, (byte)'\n', start, consumed - start);
                            if (!skipFirst)
                            {
                                var end = newline > start && bytes[newline - 1] == '\r' ? newline - 1 : newline;
                                var line = System.Text.Encoding.UTF8.GetString(bytes, start, end - start);
                                await ctx.Response.WriteAsync($"data: {line}\n\n", ct);
                                wroteLine = true;
                            }
                            skipFirst = false;
                            start = newline + 1;
                        }
                        if (wroteLine)
                            await ctx.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                lastLength = 0;
                lastFingerprint = 0;
                discardLine = false;
            }
            catch
            {
                // Keep the stream alive across brief IO errors.
            }

            if ((DateTime.UtcNow - lastPing).TotalSeconds >= SsePingSeconds)
            {
                await ctx.Response.WriteAsync(": ping\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
                lastPing = DateTime.UtcNow;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SsePollSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static Func<string, bool> CompileMatcher(string query, bool caseSensitive, bool useRegex)
    {
        if (useRegex)
        {
            if (query.Length > RegexPatternMax)
                throw new ArgumentException("regex pattern too long");
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            Regex pattern;
            try
            {
                pattern = new Regex(query, options, TimeSpan.FromMilliseconds(250));
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"invalid regex: {ex.Message}");
            }
            return line => pattern.IsMatch(line);
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return line => line.Contains(query, comparison);
    }

    private static List<string> SiblingLogFiles(string logsRoot, string name, bool includeRotated, bool includeDates)
    {
        var files = new List<string>();
        var primary = ResolveLogFile(logsRoot, name);
        if (primary != null && File.Exists(primary))
            files.Add(primary);
        if (primary == null || !includeRotated || !Directory.Exists(logsRoot))
            return files;

        var selected = FileName.Match(name);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in ListFiles(logsRoot))
        {
            if (string.Equals(primary, candidate, comparison)) continue;
            var sibling = FileName.Match(Path.GetFileName(candidate));
            if (!string.Equals(sibling.Groups["stream"].Value, selected.Groups["stream"].Value, comparison))
                continue;
            var sameDate = sibling.Groups["date"].Value == selected.Groups["date"].Value;
            if (sameDate || includeDates && sibling.Groups["date"].Success && selected.Groups["date"].Success)
                files.Add(candidate);
        }

        return files.OrderBy(f => f == primary ? 0 : 1)
            .ThenByDescending(f => File.GetLastWriteTimeUtc(f))
            .ToList();
    }

    private const string LevelNames = "TRACE|DEBUG|INFORMATION|INFO|NOTICE|WARNING|WARN|ERROR|CRITICAL|FATAL|SUCCESS|INF|WRN|ERR|DBG|VRB|FTL|VERBOSE";
    private static readonly Regex LevelHeader = new(
        @"^(?:\[[^\]]+\]\s*|\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}(?::\d{2}(?:[.,]\d+)?)?(?:\s*[+-]\d{2}:\d{2})?\s*(?:-\s*)?)?(?:\[(?<level>" + LevelNames + @")\s*\]|(?<level>" + LevelNames + @")\s*:)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Ansi = new(@"\x1b\[[0-9;]*m");

    private static string NormalizeLevel(string name) => name.ToUpperInvariant() switch
    {
        "INF" or "INFORMATION" => "INFO",
        "WRN" or "WARN" => "WARNING",
        "ERR" => "ERROR",
        "DBG" => "DEBUG",
        "VRB" or "VERBOSE" => "TRACE",
        "FTL" or "FATAL" => "CRITICAL",
        var level => level
    };

    private static (List<object> Matches, bool Truncated) SearchFiles(
        List<string> files,
        Func<string, bool> matcher,
        int maxMatches,
        int context,
        HashSet<string> levels, CancellationToken ct)
    {
        var matches = new List<object>();
        var truncated = false;
        long bytesScanned = 0;
        var started = Stopwatch.GetTimestamp();
        bool TimeExpired() => Stopwatch.GetElapsedTime(started).TotalSeconds >= SearchMaxSeconds;
        var block = new byte[65536];
        var line = new byte[MaxSearchLineBytes];

        foreach (var path in files)
        {
            if (matches.Count >= maxMatches || bytesScanned >= SearchMaxBytes || TimeExpired())
            {
                truncated = true;
                break;
            }

            var before = new Queue<string>();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var capturedSize = fs.Length;
                long position = 0, lineStart = 0;
                var lineNo = 0;
                var level = "";
                var used = 0;
                var oversized = false;
                while (position < capturedSize && bytesScanned < SearchMaxBytes && !TimeExpired())
                {
                    ct.ThrowIfCancellationRequested();
                    var read = fs.Read(block, 0, (int)Math.Min(block.Length, Math.Min(capturedSize - position, SearchMaxBytes - bytesScanned)));
                    if (read == 0) break;
                    bytesScanned += read;
                    for (var at = 0; at < read;)
                    {
                        var newline = Array.IndexOf(block, (byte)'\n', at, read - at);
                        var end = newline < 0 ? read : newline;
                        var count = end - at;
                        if (!oversized)
                        {
                            if (count > line.Length - used)
                            {
                                oversized = true;
                                truncated = true;
                            }
                            else
                            {
                                block.AsSpan(at, count).CopyTo(line.AsSpan(used));
                                used += count;
                            }
                        }
                        if (newline < 0) break;
                        at = newline + 1;
                        lineNo++;
                        if (!oversized)
                        {
                            var text = Encoding.UTF8.GetString(line, 0, used > 0 && line[used - 1] == '\r' ? used - 1 : used);
                            if (lineNo == 1) text = text.TrimStart('\uFEFF');
                            if (levels.Count > 0)
                            {
                                var header = LevelHeader.Match(text.Contains('\x1b') ? Ansi.Replace(text, "") : text);
                                if (header.Success) level = NormalizeLevel(header.Groups["level"].Value);
                            }
                            if ((levels.Count == 0 || levels.Contains(level)) && matcher(text))
                            {
                                if (matches.Count == maxMatches) return (matches, true);
                                var matchEnd = position + at;
                                matches.Add(new
                                {
                                    file = Path.GetFileName(path),
                                    line = lineNo,
                                    text,
                                    start_bytes = lineStart,
                                    end_bytes = matchEnd,
                                    inode = SearchCursorFingerprint(fs, matchEnd),
                                    context_before = before.ToList(),
                                    context_after = Array.Empty<string>()
                                });
                            }
                            if (context > 0)
                            {
                                before.Enqueue(text);
                                if (before.Count > context) before.Dequeue();
                            }
                        }
                        else
                        {
                            // The skipped record could have changed the inherited severity.
                            level = "";
                            before.Clear();
                        }
                        lineStart = position + at;
                        used = 0;
                        oversized = false;
                        if (TimeExpired()) return (matches, true);
                    }
                    position += read;
                }

                truncated |= position < capturedSize || used > 0 || oversized;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                truncated = true;
            }
        }

        return (matches, truncated);
    }
}
