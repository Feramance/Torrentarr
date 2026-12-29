using System.IO.Pipelines;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Torrentarr.Infrastructure.Endpoints;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class LogFileApiTests
{
    [Fact]
    public void SearchLevels_KeepMatchingContinuationsAndReadOnlySelectedRotations()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-log-levels-");
        try
        {
            var primary = "worker-A-20261117_001.log";
            var archive = "worker-A-20261117.log.1";
            File.WriteAllText(Path.Combine(directory.FullName, primary),
                "[2026-11-17 12:00:00][INFO    ][Worker]match with [ERROR] in the message\n" +
                "[2026-11-17 12:00:01][ERR     ][Worker]failure\n    at MatchError()\n");
            File.WriteAllText(Path.Combine(directory.FullName, archive),
                "2026-11-17 11:59:00 +00:00 [ERR] archive match\n");
            File.WriteAllText(Path.Combine(directory.FullName, "worker-B-20261117.log"), "[ERROR] other stream match\n");

            var request = new DefaultHttpContext().Request;
            request.QueryString = new QueryString("?q=match&levels=ERROR&context=0");
            var result = (IValueHttpResult)LogFileApi.SearchFromRequest(directory.FullName, primary, request);
            var response = System.Text.Json.JsonSerializer.Serialize(result.Value);
            response.Should().Contain("MatchError").And.Contain("archive match");
            response.Should().NotContain("in the message").And.NotContain("other stream match");
            LogFileApi.ListFiles(directory.FullName).Select(Path.GetFileName).Should().Contain(archive);
            LogFileApi.ResolveLogFile(directory.FullName, archive).Should().Be(Path.Combine(directory.FullName, archive));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Search_FindsMatchingLines()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-logs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "All.log"), "alpha\nerror: boom\nbeta\n");
            var result = LogFileApi.Search(dir, "All.log", "error", null, null, "0", 10, 0);
            ((IStatusCodeHttpResult)result).StatusCode.Should().Be(200);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Search_IncludesDailyAndSizeRotationsFromTheSameStream()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "worker-A-20261117.log", "worker-A-20261117_001.log", "worker-A-20261116.log", "worker-AB-20261116.log" })
                File.WriteAllText(Path.Combine(dir.FullName, name),
                    " | Operation[MaintenanceRun] | CycleId[abc]\n | Operation[MaintenancePreview] | CycleId[abc]\n | Operation[MaintenanceRun] | CycleId[abcdef]\n");

            var result = (IValueHttpResult)LogFileApi.Search(dir.FullName, "worker-A-20261117.log",
                @"\| Operation\[MaintenanceRun\] \| CycleId\[abc\](?: \||$)", "1", "1", "1", 10, 0, includeDates: true);
            using var payload = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(result.Value));
            payload.RootElement.GetProperty("files_searched").EnumerateArray().Select(x => x.GetString())
                .Should().BeEquivalentTo(new[] { "worker-A-20261117.log", "worker-A-20261117_001.log", "worker-A-20261116.log" });
            payload.RootElement.GetProperty("matches").GetArrayLength().Should().Be(3);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Search_RequiresQuery()
    {
        var result = LogFileApi.Search("/tmp", "All.log", "", null, null, null, null, null);
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(400);
    }

    [Fact]
    public void IsValidLogFileName_RejectsTraversal()
    {
        LogFileApi.IsValidLogFileName("../secret.log").Should().BeFalse();
        LogFileApi.IsValidLogFileName("All.log").Should().BeTrue();
    }
    [Theory]
    [InlineData("")]
    [InlineData("one")]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    [InlineData("a\r\nb\r\nc\r\n")]
    [InlineData("a\rb\nc\r\n\n")]
    [InlineData("café\n😀\rno separator")]
    public async Task LegacyTail_PreservesPlainAndSplitLineSemantics(string text)
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-legacy-tail-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var plain = await File.ReadAllLinesAsync(path);
            var split = (await File.ReadAllTextAsync(path)).Split('\n');
            foreach (var count in new[] { -1, 0, 1, 2, 100 })
            {
                var host = await LogFileApi.ReadLegacyTailAsync(path, count, splitLf: false, default, detectEncoding: false);
                host.PlainText.Should().Be(string.Join("\n", plain.TakeLast(count)));
                host.Truncated.Should().BeFalse();
                var standalone = await LogFileApi.ReadLegacyTailAsync(path, count, splitLf: true, default);
                standalone.Lines.Should().Equal(split.TakeLast(count));
                standalone.TotalLines.Should().Be(split.Length);
                standalone.Truncated.Should().BeFalse();
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyTail_PreservesEncodingsAndDelimitersAcrossReadBoundaries()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-legacy-encoding-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            var encodings = new[] { System.Text.Encoding.UTF8, System.Text.Encoding.Unicode,
                System.Text.Encoding.BigEndianUnicode, System.Text.Encoding.UTF32, new System.Text.UTF32Encoding(true, true) };
            foreach (var encoding in encodings)
            {
                await File.WriteAllTextAsync(path, "a\r\nb\n😀\r最後", encoding);
                var plain = await LogFileApi.ReadLegacyTailAsync(path, 3, splitLf: false, default);
                plain.Lines.Should().Equal((await File.ReadAllLinesAsync(path)).TakeLast(3));
                var split = await LogFileApi.ReadLegacyTailAsync(path, 3, splitLf: true, default);
                split.Lines.Should().Equal((await File.ReadAllTextAsync(path)).Split('\n').TakeLast(3));
            }
            // CR and LF straddle the byte buffer boundary; the UTF-8 scalar straddles the next read.
            var boundary = new string('x', 65535) + "\r\n" + new string('y', 65533) + "😀\nlast";
            await File.WriteAllTextAsync(path, boundary, new System.Text.UTF8Encoding(false));
            (await LogFileApi.ReadLegacyTailAsync(path, 3, splitLf: false, default)).Lines
                .Should().Equal(await File.ReadAllLinesAsync(path));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyTail_LargeRotatedFileUsesExactTailAndStandaloneTotal()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-legacy-rotate-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            var padding = new string('x', 180);
            const int count = 50000;
            string Line(int n) => $"{n}: {padding}";
            await using (var writer = new StreamWriter(path, append: false) { NewLine = "\n" })
                for (var n = 0; n < count; n++) await writer.WriteLineAsync(Line(n));
            var host = await LogFileApi.ReadLegacyTailAsync(path, 500, splitLf: false, default);
            host.Lines.Should().Equal(Enumerable.Range(count - 500, 500).Select(Line));
            host.Truncated.Should().BeFalse();
            var reading = LogFileApi.ReadLegacyTailAsync(path, 3, splitLf: true, default);
            File.Move(path, path + ".1");
            await File.WriteAllTextAsync(path, "replacement");
            var old = await reading;
            old.TotalLines.Should().Be(count + 1);
            old.Lines.Should().Equal(Line(count - 2), Line(count - 1), "");
            old.Truncated.Should().BeFalse();
            (await LogFileApi.ReadLegacyTailAsync(path, 3, splitLf: false, default)).PlainText.Should().Be("replacement");
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyTail_BoundsHugeRecordsTotalTailAndCallerCount()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-legacy-bounds-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await using (var huge = File.Create(path)) huge.SetLength(9 * 1024 * 1024);
            var host = await LogFileApi.ReadLegacyTailAsync(path, 500, splitLf: false, default);
            host.Truncated.Should().BeTrue();
            host.PlainText.Should().StartWith(LogFileApi.LegacyTailTruncationNotice);
            host.Lines.Single().Length.Should().BeLessThan(66 * 1024);
            var split = await LogFileApi.ReadLegacyTailAsync(path, int.MaxValue, splitLf: true, default);
            split.TotalLines.Should().Be(1);
            split.Truncated.Should().BeTrue();
            split.Lines.Single().Should().EndWith("[Log line truncated]");
            var line = new string('x', 64 * 1024);
            await using (var writer = new StreamWriter(path, append: false) { NewLine = "\n" })
                for (var n = 0; n < 80; n++) await writer.WriteLineAsync(line);
            var limited = await LogFileApi.ReadLegacyTailAsync(path, 100, splitLf: true, default);
            limited.TotalLines.Should().Be(81);
            limited.Truncated.Should().BeTrue();
            limited.Lines.Sum(text => text.Length + 1).Should().BeLessThanOrEqualTo(4 * 1024 * 1024);
            limited.Lines[^2].Should().Be(line);
            limited.Lines[^1].Should().BeEmpty();
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat("x\n", 20005)));
            var capped = await LogFileApi.ReadLegacyTailAsync(path, int.MaxValue, splitLf: true, default);
            capped.TotalLines.Should().Be(20006);
            capped.Lines.Should().HaveCount(20000);
            capped.Truncated.Should().BeTrue();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LogFileApi.ReadLegacyTailAsync(path, 5, splitLf: false, cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LogFileApi.ReadLegacyTailAsync(path, 5, splitLf: true, cancelled.Token));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task StructuredTail_SupportsHistoryDeltasAndTruncation()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-tail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "All.log");
        try
        {
            await File.WriteAllTextAsync(path, "one\ntwo\nthree\nfour\n");
            var ctx = new DefaultHttpContext();
            ctx.Request.QueryString = new QueryString("?lines=2");
            var tail = await LogFileApi.ReadWindowAsync(path, ctx.Request, default);
            tail.content.Should().Be("three\nfour");
            ctx.Request.QueryString = new QueryString("?lines=2&offset=2");
            (await LogFileApi.ReadWindowAsync(path, ctx.Request, default)).content.Should().Be("one\ntwo");
            ctx.Request.QueryString = new QueryString($"?since_bytes={tail.next_bytes}&inode={tail.inode}");
            await File.AppendAllTextAsync(path, "caf");
            (await LogFileApi.ReadWindowAsync(path, ctx.Request, default)).content.Should().BeEmpty();
            await File.AppendAllTextAsync(path, "é\n");
            var delta = await LogFileApi.ReadWindowAsync(path, ctx.Request, default);
            delta.content.Should().Be("café\n");
            ctx.Request.QueryString = new QueryString($"?since_bytes={delta.next_bytes}&inode={delta.inode}");
            await File.WriteAllTextAsync(path, "reset\n");
            var rotated = await LogFileApi.ReadWindowAsync(path, ctx.Request, default);
            rotated.rotated.Should().BeTrue();
            rotated.content.Should().Be("reset");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task StructuredTail_RecoversAfterAnOversizedRecord()
    {
        const int window = 8 * 1024 * 1024;
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "ready\n");
            var request = new DefaultHttpContext().Request;
            var initial = await LogFileApi.ReadWindowAsync(path, request, default);

            async Task<LogFileApi.TailPayload> ReadFollowingAsync(LogFileApi.TailPayload prior)
            {
                request.QueryString = new($"?since_bytes={prior.next_bytes}&inode={prior.inode}");
                return await LogFileApi.ReadWindowAsync(path, request, default);
            }

            await File.AppendAllTextAsync(path, new string('x', window) + "discard me");
            var skipped = await ReadFollowingAsync(initial);
            skipped.content.Should().BeEmpty();
            skipped.next_bytes.Should().Be(initial.next_bytes + window);
            var partial = await ReadFollowingAsync(skipped);
            partial.content.Should().BeEmpty();
            partial.next_bytes.Should().Be(skipped.next_bytes);

            await File.AppendAllTextAsync(path, "\ncafé\n");
            var next = await ReadFollowingAsync(partial);
            next.content.Should().Be("café\n");
            next.next_bytes.Should().Be(new FileInfo(path).Length);
            next.rotated.Should().BeFalse();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StructuredTail_RetriesIncompleteInitialLine()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "ready\ncaf");
            var ctx = new DefaultHttpContext();
            var initial = await LogFileApi.ReadWindowAsync(path, ctx.Request, default);
            initial.content.Should().Be("ready");
            ctx.Request.QueryString = new QueryString($"?since_bytes={initial.next_bytes}&inode={initial.inode}");
            await File.AppendAllTextAsync(path, "é\n");
            (await LogFileApi.ReadWindowAsync(path, ctx.Request, default)).content.Should().Be("café\n");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task StructuredTail_ReadsAroundSearchMatchAndHandlesEmptyFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"torrentarr-around-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "All.log");
        try
        {
            await File.WriteAllTextAsync(path, string.Join("\n", Enumerable.Range(1, 100).Select(i => $"line {i}")) + "\n");
            var ctx = new DefaultHttpContext();
            ctx.Request.QueryString = new QueryString("?around_line=50&lines=4");
            (await LogFileApi.ReadWindowAsync(path, ctx.Request, default)).content.Should().Be("line 48\nline 49\nline 50\nline 51");
            await File.WriteAllTextAsync(path, "");
            ctx.Request.QueryString = new QueryString("?since_bytes=0");
            (await LogFileApi.ReadWindowAsync(path, ctx.Request, default)).content.Should().BeEmpty();
        }
        finally { Directory.Delete(dir, true); }
    }
    [Fact]
    public async Task HistoryCursor_IsStableAcrossAppends_AndReadsBeyondEightMiB()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, Enumerable.Range(1, 10000).Select(i => $"{i:D5} " + new string('x', 1018)), new System.Text.UTF8Encoding(false));
            var context = new DefaultHttpContext();
            context.Request.QueryString = new("?lines=2000");
            var page = await LogFileApi.ReadWindowAsync(path, context.Request, default);
            page.content.Should().StartWith("08001 ");
            await File.AppendAllTextAsync(path, "new line\n");
            for (var expected = 6001; expected >= 1; expected -= 2000)
            {
                context.Request.QueryString = new($"?lines=2000&before_bytes={page.start_bytes}&inode={page.start_inode}");
                page = await LogFileApi.ReadWindowAsync(path, context.Request, default);
                page.rotated.Should().BeFalse();
                page.content.Should().StartWith($"{expected:D5} ");
                page.content.Split('\n').Should().HaveCount(2000);
            }
            page.start_bytes.Should().Be(0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SearchCursorFindsCompleteUtf8MatchPastAnOversizedRecordAndRejectsRotation()
    {
        const string filename = "all.log";
        using var scratch = new TempLogDirectory();
        var path = Path.Combine(scratch.Directory.FullName, filename);
        await File.WriteAllTextAsync(path, "old\r\n" + new string('é', 5 * 1024 * 1024) + "\nmatch café\r\nnext\n");
        var result = (IValueHttpResult)LogFileApi.Search(scratch.Directory.FullName, filename, "match café", null, null, null, null, null);
        using var response = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(result.Value));
        response.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue("the oversized record was deliberately skipped");
        var match = response.RootElement.GetProperty("matches").EnumerateArray().Should().ContainSingle().Subject;
        var start = match.GetProperty("start_bytes").GetInt64();
        var end = match.GetProperty("end_bytes").GetInt64();
        var inode = match.GetProperty("inode").GetInt64();
        var line = match.GetProperty("line").GetInt64();
        line.Should().Be(3);
        start.Should().Be(5 + 10L * 1024 * 1024 + 1);
        var context = new DefaultHttpContext();
        context.Request.QueryString = new($"?lines=4&around_line={line}&around_byte={start}&match_end={end}&match_inode={inode}");
        await File.AppendAllTextAsync(path, "newer\n");
        var payload = await LogFileApi.ReadWindowAsync(path, context.Request, default);
        payload.content.Should().Be("match café\r\nnext\nnewer");
        payload.start_line.Should().Be(3);
        payload.line_start_bytes![0].Should().Be(start);
        await File.WriteAllTextAsync(path, "replacement\n");
        var stale = await LogFileApi.TailFromRequestAsync(scratch.Directory.FullName, filename, context.Request, default);
        ((IStatusCodeHttpResult)stale).StatusCode.Should().Be(409);
    }

    [Fact]
    public async Task HistoryEmptyByteWindowsAdvanceUntilEarlierRecordsAreReachable()
    {
        using var scratch = new TempLogDirectory();
        var path = Path.Combine(scratch.Directory.FullName, "all.log");
        await File.WriteAllTextAsync(path, "early café\r\n");
        await using (var file = new FileStream(path, FileMode.Open))
            file.SetLength(file.Length + 19 * 1024 * 1024);
        await File.AppendAllTextAsync(path, "\nlatest\n");
        var context = new DefaultHttpContext();
        context.Request.QueryString = new("?lines=2");
        var initial = await LogFileApi.ReadWindowAsync(path, context.Request, default);
        initial.content.Should().Be("latest");
        var before = initial.older_bytes!.Value;
        for (var skip = 0; skip < 2; skip++)
        {
            context.Request.QueryString = new($"?lines=2&before_bytes={before}&since_bytes={initial.next_bytes}&inode={initial.inode}");
            var empty = await LogFileApi.ReadWindowAsync(path, context.Request, default);
            empty.content.Should().BeEmpty();
            empty.older_bytes.Should().BeLessThan(before).And.BeGreaterThan(0);
            before = empty.older_bytes!.Value;
        }
        context.Request.QueryString = new($"?lines=2&before_bytes={before}&since_bytes={initial.next_bytes}&inode={initial.inode}");
        var older = await LogFileApi.ReadWindowAsync(path, context.Request, default);
        older.content.Should().Be("early café\r");
        older.older_bytes.Should().Be(0);
    }

    [Fact]
    public void SearchBudgetUsesBytesRatherThanUtf16Characters()
    {
        using var scratch = new TempLogDirectory();
        var path = Path.Combine(scratch.Directory.FullName, "all.log");
        using (var writer = new StreamWriter(path, append: false, new System.Text.UTF8Encoding(false)))
        {
            var line = new string('é', 8191) + "\r\n";
            for (var i = 0; i < 80 * 64; i++) writer.Write(line); // exactly 80 MiB of UTF-8 bytes
            writer.Write("outside budget match\n");
        }
        var result = (IValueHttpResult)LogFileApi.Search(scratch.Directory.FullName, "all.log", "outside budget match", null, null, null, null, null);
        using var response = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(result.Value));
        response.RootElement.GetProperty("truncated").GetBoolean().Should().BeTrue();
        response.RootElement.GetProperty("matches").GetArrayLength().Should().Be(0);
    }

    private sealed class TempLogDirectory : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("torrentarr-byte-search-");
        public void Dispose() => Directory.Delete(recursive: true);
    }

    [Fact]
    public async Task SearchWindow_HasAccurateUtf8HistoryBoundary_AndRejectsRotatedHistory()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "café\r\nbeta\r\nmatch\r\nlast\r\n", new System.Text.UTF8Encoding(false));
            var context = new DefaultHttpContext();
            context.Request.QueryString = new("?lines=2&around_line=3");
            var search = await LogFileApi.ReadWindowAsync(path, context.Request, default);
            search.start_line.Should().Be(2);
            search.start_bytes.Should().Be(7);
            context.Request.QueryString = new($"?lines=2&before_bytes={search.start_bytes}&inode={search.start_inode}");
            var older = await LogFileApi.ReadWindowAsync(path, context.Request, default);
            older.content.Should().Be("café\r");
            await File.WriteAllTextAsync(path, "replacement\n");
            (await LogFileApi.ReadWindowAsync(path, context.Request, default)).rotated.Should().BeTrue();
        }
        finally { File.Delete(path); }
    }


    [Fact]
    public async Task PlainStreamWaitsForCompleteUtf8Line()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-log-stream-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await File.WriteAllTextAsync(path, "old\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var context = new DefaultHttpContext();
            var pipe = new Pipe();
            await using var response = pipe.Writer.AsStream();
            context.Response.Body = response;
            using var reader = new StreamReader(pipe.Reader.AsStream());
            var streaming = LogFileApi.StreamAsync(context, dir.FullName, Path.GetFileName(path), timeout.Token);
            try
            {
                async Task AppendAsync(byte[] bytes)
                {
                    await using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    await file.WriteAsync(bytes, timeout.Token);
                }

                await AppendAsync([.. "ready\ncaf"u8, 0xC3]);
                (await reader.ReadLineAsync(timeout.Token)).Should().Be("data: ready");
                (await reader.ReadLineAsync(timeout.Token)).Should().BeEmpty();

                // Give a full poll time before completing the already-read UTF-8 character.
                await Task.Delay(TimeSpan.FromSeconds(2 * LogFileApi.SsePollSeconds), timeout.Token);
                await AppendAsync([0xA9, (byte)'\r', (byte)'\n', .. "next\n"u8]);
                (await reader.ReadLineAsync(timeout.Token)).Should().Be("data: café");
                (await reader.ReadLineAsync(timeout.Token)).Should().BeEmpty();
                (await reader.ReadLineAsync(timeout.Token)).Should().Be("data: next");
                (await reader.ReadLineAsync(timeout.Token)).Should().BeEmpty();

                // An over-limit line cannot pin the stream or turn its tail into a record.
                var oversized = new byte[8 * 1024 * 1024 + 30];
                oversized.AsSpan().Fill((byte)'x');
                await AppendAsync(oversized);
                await AppendAsync("\nfinal\n"u8.ToArray());
                (await reader.ReadLineAsync(timeout.Token)).Should().Be("data: final");
            }
            finally
            {
                await timeout.CancelAsync();
                await streaming;
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task PlainStreamDoesNotReplayHistoryAfterInitialReadFailure()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-log-stream-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await File.WriteAllTextAsync(path, "old\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var context = new DefaultHttpContext();
            var pipe = new Pipe();
            await using var response = pipe.Writer.AsStream();
            context.Response.Body = response;
            using var reader = new StreamReader(pipe.Reader.AsStream());
            var reads = 0;
            var streaming = LogFileApi.StreamAsync(context, dir.FullName, Path.GetFileName(path), timeout.Token, log =>
            {
                // Fail the first read, allow EOF initialization on the second, then append before the third opens.
                if (++reads == 1) throw new IOException("Simulated initial log read failure.");
                if (reads == 3) File.AppendAllText(log, "new\n");
                return new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            });

            try
            {
                (await reader.ReadLineAsync(timeout.Token)).Should().Be("data: new");
            }
            finally
            {
                await timeout.CancelAsync();
                await streaming;
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlainStreamFollowsReplacementWithoutReconnecting(bool deleteFirst)
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-log-stream-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await File.WriteAllTextAsync(path, new string('x', 500) + "\n");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var context = new DefaultHttpContext();
            var pipe = new Pipe();
            await using var response = pipe.Writer.AsStream();
            context.Response.Body = response;
            using var reader = new StreamReader(pipe.Reader.AsStream());

            var streaming = LogFileApi.StreamAsync(context, dir.FullName, Path.GetFileName(path), timeout.Token);
            async Task ReadUntilAsync(string message)
            {
                string? line;
                do { line = await reader.ReadLineAsync(timeout.Token); }
                while (line != null && !line.StartsWith("data: " + message, StringComparison.Ordinal));
                line.Should().NotBeNull();
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(LogFileApi.SsePollSeconds), timeout.Token);
                await File.AppendAllTextAsync(path, "old stream append\n", timeout.Token);
                await ReadUntilAsync("old stream append");

                var replacement = "replacement";
                if (deleteFirst)
                {
                    File.Delete(path);
                    await Task.Delay(TimeSpan.FromSeconds(2 * LogFileApi.SsePollSeconds), timeout.Token);
                }
                else
                {
                    replacement = replacement.PadRight((int)new FileInfo(path).Length - 1, 'y');
                }
                await File.WriteAllTextAsync(path, replacement + "\n", timeout.Token);
                await ReadUntilAsync("replacement");
                await File.AppendAllTextAsync(path, "new stream append\n", timeout.Token);
                await ReadUntilAsync("new stream append");
            }
            finally
            {
                await timeout.CancelAsync();
                await streaming;
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task DownloadSnapshot_IsStableWhenTheActiveLogGrows()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-log-download-");
        try
        {
            var path = Path.Combine(dir.FullName, "all.log");
            await File.WriteAllTextAsync(path, "before\n");
            await using (var snapshot = await LogFileApi.CreateDownloadSnapshotAsync(path, CancellationToken.None))
            {
                await File.AppendAllTextAsync(path, "after\n");
                using var reader = new StreamReader(snapshot, leaveOpen: true);
                (await reader.ReadToEndAsync()).Should().Be("before\n");
                snapshot.Length.Should().Be(7);
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
