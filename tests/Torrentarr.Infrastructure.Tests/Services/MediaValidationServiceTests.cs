using System.Net;
using System.IO.Compression;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;
using Moq;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Tests.Services;

public class MediaValidationServiceTests : IDisposable
{
    private readonly string _probeDirectory = Directory.CreateTempSubdirectory("torrentarr-probe-").FullName;

    private MediaValidationService CreateService()
        => new(NullLogger<MediaValidationService>.Instance, new TorrentarrConfig(), _probeDirectory);

    public void Dispose() => Directory.Delete(_probeDirectory, recursive: true);

    [Theory]
    [InlineData("accepted")]
    [InlineData("failed-copy")]
    [InlineData("short-copy")]
    [InlineData("cancelled")]
    [InlineData("timeout")]
    [InlineData("http-failure")]
    [InlineData("existing-temp")]
    [InlineData("declared-oversize")]
    [InlineData("unknown-oversize")]
    [InlineData("declared-exact-limit")]
    [InlineData("unknown-exact-limit")]
    public async Task ProbeDownloadStreamsDirectlyToOwnedTempAndRetainsInstalledBinaryOnFailure(string scenario)
    {
        var destination = Path.Combine(_probeDirectory, MediaValidationService.ProbeExecutableName);
        var temp = Path.Combine(_probeDirectory, "download.zip");
        await File.WriteAllTextAsync(destination, "previous");
        if (scenario == "existing-temp") await File.WriteAllTextAsync(temp, "unowned");
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(archive.CreateEntry(MediaValidationService.ProbeExecutableName).Open()))
            writer.Write("candidate");
        using var cancelled = new CancellationTokenSource();
        var content = new ProbeDownloadContent(zip.ToArray(), scenario, cancelled);
        var accepted = scenario is "accepted" or "declared-exact-limit" or "unknown-exact-limit";
        using var client = new HttpClient(new ProbeDownloadHandler(content, scenario == "http-failure"
            ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK))
        {
            Timeout = scenario == "timeout" ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = scenario is "declared-oversize" or "unknown-oversize" ? 32 : zip.Length
        };
        var checkedStage = false;
        async Task Verify(string stage, CancellationToken token)
        {
            checkedStage = true;
            (await File.ReadAllTextAsync(destination, token)).Should().Be("previous");
            (await File.ReadAllTextAsync(stage, token)).Should().Be("candidate");
        }
        Func<Task> install = () => MediaValidationService.DownloadAndInstallProbeAsync(client, "https://fixture.invalid/ffprobe.zip", temp, destination, Verify, cancelled.Token);
        if (accepted) await install();
        else if (scenario is "cancelled" or "timeout")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install().WaitAsync(TimeSpan.FromSeconds(5)));
        else await Assert.ThrowsAnyAsync<Exception>(install);
        checkedStage.Should().Be(accepted);
        (content.Body.BytesRead > 0).Should().Be(scenario is not ("http-failure" or "existing-temp" or "declared-oversize"),
            "declared oversized bodies are refused before reading; unknown bodies are streamed without prebuffering");
        if (scenario == "unknown-oversize") content.Body.BytesRead.Should().Be(33, "only one byte beyond the limit is needed to reject");
        if (scenario == "timeout") cancelled.IsCancellationRequested.Should().BeFalse("the body must obey the client's own download timeout");
        (await File.ReadAllTextAsync(destination)).Should().Be(accepted ? "candidate" : "previous");
        if (scenario == "existing-temp") (await File.ReadAllTextAsync(temp)).Should().Be("unowned");
        else File.Exists(temp).Should().BeFalse();
        Directory.GetFiles(_probeDirectory).Select(Path.GetFileName).Should().BeEquivalentTo(scenario == "existing-temp"
            ? new[] { MediaValidationService.ProbeExecutableName, "download.zip" } : new[] { MediaValidationService.ProbeExecutableName });
    }

    private sealed class ProbeDownloadHandler(HttpContent content, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    private sealed class ProbeDownloadContent(byte[] bytes, string scenario, CancellationTokenSource cancelled) : HttpContent
    {
        internal ProbeDownloadBody Body { get; } = new(bytes, scenario, cancelled);
        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return scenario is not ("unknown-oversize" or "unknown-exact-limit");
        }
        // Any accidental HttpClient response buffering fails the fixture before the download can succeed.
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new InvalidOperationException("The response must not be prebuffered");
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(Body);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => Task.FromResult<Stream>(Body);
    }

    private sealed class ProbeDownloadBody(byte[] bytes, string scenario, CancellationTokenSource cancelled) : Stream
    {
        internal int BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (BytesRead > 0)
            {
                if (scenario == "failed-copy") throw new IOException("fixture body interrupted");
                if (scenario == "short-copy") return 0;
                if (scenario == "cancelled") await cancelled.CancelAsync();
                if (scenario == "timeout") await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, Math.Min(bytes.Length / 2, bytes.Length - BytesRead));
            bytes.AsMemory(BytesRead, count).CopyTo(buffer);
            BytesRead += count;
            return count;
        }
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("invalid-version")]
    [InlineData("cancelled")]
    public async Task ProbeArchiveKeepsInstalledBinaryUntilVerificationSucceeds(string outcome)
    {
        var root = Directory.CreateTempSubdirectory("torrentarr-ffprobe-stage-");
        try
        {
            var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
            var destination = Path.Combine(root.FullName, name);
            await File.WriteAllTextAsync(destination, "previous");
            using var zip = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(zip, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var file in outcome == "duplicate" ? new[] { name, "second/" + name }
                    : new[] { outcome == "missing" ? "README.txt" : name })
                {
                    using var writer = new StreamWriter(archive.CreateEntry(file).Open());
                    writer.Write("candidate");
                }
            }
            zip.Position = 0;
            using var read = new System.IO.Compression.ZipArchive(zip);
            using var cancelled = new CancellationTokenSource();
            var checks = 0;
            async Task Verify(string staged, CancellationToken token)
            {
                checks++;
                (await File.ReadAllTextAsync(destination, token)).Should().Be("previous");
                (await File.ReadAllTextAsync(staged, token)).Should().Be("candidate");
                if (outcome == "invalid-version") throw new IOException("invalid staged probe");
                if (outcome == "cancelled") await cancelled.CancelAsync();
            }
            var install = () => MediaValidationService.InstallProbeArchiveAsync(read, destination, Verify, cancelled.Token);
            if (outcome == "accepted") await install();
            else if (outcome == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(install);
            else await Assert.ThrowsAnyAsync<Exception>(install);
            checks.Should().Be(outcome is "missing" or "duplicate" ? 0 : 1);
            (await File.ReadAllTextAsync(destination)).Should().Be(outcome == "accepted" ? "candidate" : "previous");
            root.GetFiles().Select(file => file.Name).Should().Equal(name);
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StagedProbeMustReportItsVersion(bool accepted)
    {
        if (OperatingSystem.IsWindows())
        {
            Skip.If(true, "Uses a temporary POSIX fixture executable.");
            return;
        }
        var staged = Path.Combine(_probeDirectory, "staged-probe");
        var output = accepted ? "ffprobe version fixture" : "not ffprobe";
        await File.WriteAllTextAsync(staged, $"#!/bin/sh\n[ \"$1\" = '-version' ] || exit 1\nprintf '%s\\n' '{output}'\n");
        File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var verify = () => MediaValidationService.VerifyProbeAsync(staged, default);
        if (accepted) await verify();
        else await Assert.ThrowsAsync<IOException>(verify);
    }

    [SkippableFact]
    public async Task ProbePreservesQuotedFilenameAsOneInputArgument()
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX fixture executable."); return; }
        var file = Path.Combine(_probeDirectory, "a \"quoted\" file.mkv");
        await File.WriteAllTextAsync(file, "fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, """
            #!/bin/sh
            [ "$#" -eq 13 ] && [ "$3" = '-protocol_whitelist' ] && [ "$4" = 'file,pipe' ] && [ "$5" = '-format_whitelist' ] && [ "${12}" = '-i' ] && [ -f "${13}" ] || exit 1
            printf '%s\n' '{"format":{"format_name":"matroska","duration":"1.0"},"streams":[{"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"disposition":{"attached_pic":0}}]}'
            """);
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var result = await CreateService().ValidateFileAsync(file);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.IsMediaFile.Should().BeTrue();
        result.Format.Should().Be("matroska");
    }

    [SkippableTheory]
    [InlineData("[]")]
    [InlineData("[{\"codec_type\":\"audio\",\"codec_name\":\"aac\"}]")]
    [InlineData("[{\"codec_type\":\"video\",\"codec_name\":\"mjpeg\",\"width\":640,\"height\":480,\"disposition\":{\"attached_pic\":1}}]")]
    [InlineData("[{\"codec_type\":\"video\",\"codec_name\":\"h264\",\"width\":0,\"height\":0,\"disposition\":{\"attached_pic\":0}}]")]
    public async Task SuccessfulProbeWithoutAnActualVideoStreamIsNotValidVideo(string streams)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a temporary POSIX probe fixture");
        var media = Path.Combine(_probeDirectory, "file.mkv");
        await File.WriteAllTextAsync(media, "fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, "#!/bin/sh\nprintf '%s' '{\"format\":{\"format_name\":\"matroska\",\"duration\":\"1.0\"},\"streams\":" + streams + "}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var issues = new Mock<IOperationalIssueReporter>();
        var result = await new MediaValidationService(NullLogger<MediaValidationService>.Instance, new(), _probeDirectory, issues.Object).ValidateFileAsync(media);
        result.IsValid.Should().BeFalse();
        result.Failure!.Cause.Should().Be("media-rejected");
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "media.inspection"), It.IsAny<CancellationToken>()), Times.Never);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "media.inspection" && r.SubjectId == media), It.IsAny<CancellationToken>()), Times.Once);
    }

    [SkippableTheory]
    [InlineData("png_pipe", false)]
    [InlineData("jpeg_pipe", false)]
    [InlineData("image2", false)]
    [InlineData("avi", true)]
    public async Task StillImageDemuxersAreNotMoviesButMjpegMovieContainersAreValid(string format, bool valid)
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX probe fixture"); return; }
        var media = Path.Combine(_probeDirectory, "movie.mkv"); await File.WriteAllTextAsync(media, "fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        var output = "{\"format\":{\"format_name\":\"" + format + "\"},\"streams\":[{\"codec_type\":\"video\",\"codec_name\":\"mjpeg\",\"width\":640,\"height\":480,\"disposition\":{\"attached_pic\":0}}]}";
        await File.WriteAllTextAsync(probe, $"#!/bin/sh\nprintf '%s' '{output}'\n");
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var service = CreateService(); var result = await service.ValidateFileAsync(media);
        result.IsValid.Should().Be(valid); (await service.RecognizePartialMediaAsync(media)).Should().Be(valid);
        if (!valid) result.Failure!.Cause.Should().Be("media-rejected");
    }

    [SkippableTheory]
    [InlineData("{}")]
    [InlineData("{\"format\":{\"format_name\":\"matroska\"}}")]
    [InlineData("{\"format\":{\"format_name\":\"matroska\"},\"streams\":[{}]}")]
    [InlineData("{\"format\":{\"format_name\":\"matroska\"},\"streams\":[{\"codec_type\":\"video\",\"codec_name\":\"h264\"}]}")]
    public async Task NominallySuccessfulMalformedProbeIsInconclusiveRatherThanDefinitiveRejection(string output)
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX probe fixture"); return; }
        var media = Path.Combine(_probeDirectory, "file.mkv"); await File.WriteAllTextAsync(media, "fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, $"#!/bin/sh\nprintf '%s' '{output}'\n");
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var service = CreateService(); var result = await service.ValidateFileAsync(media);
        result.IsValid.Should().BeFalse(); result.Failure!.Cause.Should().Be("probe-execution");
        (await service.RecognizePartialMediaAsync(media)).Should().BeNull();
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcessiveProbeOutputIsBoundedAndNeverAuthorizesRejection(bool stderr)
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX probe fixture"); return; }
        var media = Path.Combine(_probeDirectory, "file.mkv"); await File.WriteAllTextAsync(media, "fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, "#!/bin/sh\nhead -c 300000 /dev/zero " + (stderr ? ">&2" : "") + "\n");
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var result = await CreateService().ValidateFileAsync(media);
        result.IsValid.Should().BeFalse(); result.Failure!.Cause.Should().Be("probe-execution");
    }

    [SkippableFact]
    public async Task CancelledProbeIsKilledAndReaped()
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX fixture executable."); return; }
        var file = Path.Combine(_probeDirectory, "fixture.mkv");
        await File.WriteAllTextAsync(file, "fixture");
        var pidPath = Path.Combine(_probeDirectory, "probe.pid");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, """
            #!/bin/sh
            printf '%s' "$$" > "$(dirname "$0")/probe.pid"
            exec sleep 30
            """);
        File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var cancellation = new CancellationTokenSource();
        var validation = CreateService().ValidateFileAsync(file, cancellation.Token);
        System.Diagnostics.Process? child = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(pidPath) || new FileInfo(pidPath).Length == 0)
                await Task.Delay(20, timeout.Token);
            var pid = int.Parse(await File.ReadAllTextAsync(pidPath, timeout.Token));
            child = System.Diagnostics.Process.GetProcessById(pid);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validation);
            child.HasExited.Should().BeTrue("cancellation must terminate and reap the actual running probe");
        }
        finally
        {
            cancellation.Cancel();
            if (child != null)
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                child.Dispose();
            }
        }
    }

    [Fact]
    public async Task ValidateFileAsync_MissingFFprobe_TreatsFileAsValid()
    {
        var service = CreateService();
        service.IsFFprobeAvailable.Should().BeFalse();

        var result = await service.ValidateFileAsync("/tmp/does-not-need-to-exist.mkv");

        result.IsValid.Should().BeTrue();
        result.ErrorMessage.Should().Contain("ffprobe not available");
        result.Failure!.Cause.Should().Be("probe-execution");
    }

    [Fact]
    public async Task ValidateFileAsync_EbookExtension_SkipsProbeAsValid()
    {
        var dir = Path.Combine(Path.GetTempPath(), "torrentarr-ffprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var epub = Path.Combine(dir, "book.epub");
        await File.WriteAllTextAsync(epub, "ebook");
        try
        {
            var service = CreateService();
            var result = await service.ValidateFileAsync(epub);

            result.IsValid.Should().BeTrue();
            result.IsMediaFile.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ProbeStartupFailureIsReportedWithoutChangingInvalidResult()
    {
        var probe = Path.Combine(_probeDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        await File.WriteAllTextAsync(probe, "not an executable");
        var media = Path.Combine(_probeDirectory, "movie.mkv");
        await File.WriteAllTextAsync(media, "media");
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new MediaValidationService(NullLogger<MediaValidationService>.Instance, new(), _probeDirectory, issues.Object);
        var result = await service.ValidateFileAsync(media);
        result.IsValid.Should().BeFalse("legacy cleanup policy is unchanged");
        result.Failure!.Cause.Should().Be("probe-execution");
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "media.inspection"
            && r.Evidence!.Failure!.Cause == "probe-execution" && r.SubjectId == media), It.IsAny<CancellationToken>()), Times.Once);
    }

    [SkippableTheory]
    [InlineData("Invalid data found when processing input", -1094995529, "media-rejected", 1)]
    [InlineData("movie Invalid data found when processing input.mkv: Permission denied", -13, "probe-execution", 1)]
    [InlineData("Invalid data found when processing input", null, "probe-execution", 1)]
    [InlineData("Permission denied", -13, "probe-execution", 1)]
    [InlineData("", null, "probe-execution", 0)]
    public async Task ProbeEvidenceDistinguishesInvalidInputFromExecutionFailure(string stderr, int? code, string cause, int exitCode)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a local POSIX probe fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        var output = code.HasValue ? "{\"error\":{\"code\":" + code.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}" : "{}";
        await File.WriteAllTextAsync(probe, $"#!/bin/sh\nprintf '%s' '{stderr}' >&2\nprintf '%s' '{output}'\nexit {exitCode}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var media = Path.Combine(_probeDirectory, "movie.mkv");
        await File.WriteAllTextAsync(media, "fixture");
        var issues = new Mock<IOperationalIssueReporter>();
        var service = new MediaValidationService(NullLogger<MediaValidationService>.Instance, new(), _probeDirectory, issues.Object);
        var result = await service.ValidateFileAsync(media);
        result.IsValid.Should().BeFalse();
        result.Failure!.Cause.Should().Be(cause);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "media.inspection" && r.SubjectId == media), It.IsAny<CancellationToken>()), cause == "media-rejected" ? Times.Never() : Times.Once());
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "media.inspection" && r.SubjectId == media), It.IsAny<CancellationToken>()), cause == "media-rejected" ? Times.Once() : Times.Never());
    }

    [SkippableFact]
    public async Task InstalledProbeReadsGeneratedAudioAndRejectsADifferentCorruptFile()
    {
        var executable = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var installed = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, executable)).FirstOrDefault(File.Exists);
        Skip.If(OperatingSystem.IsWindows() || installed == null, "Needs a host ffprobe on PATH and POSIX symlink support");

        File.CreateSymbolicLink(Path.Combine(_probeDirectory, executable), Path.GetFullPath(installed!));
        var audio = Path.Combine(_probeDirectory, "silence.wav");
        const int sampleRate = 8000, bytes = sampleRate * 2;
        using (var wave = new BinaryWriter(File.Create(audio)))
        {
            wave.Write("RIFF"u8); wave.Write(36 + bytes); wave.Write("WAVEfmt "u8);
            wave.Write(16); wave.Write((short)1); wave.Write((short)1);
            wave.Write(sampleRate); wave.Write(sampleRate * 2); wave.Write((short)2); wave.Write((short)16);
            wave.Write("data"u8); wave.Write(bytes); wave.Write(new byte[bytes]);
        }
        var corrupt = Path.Combine(_probeDirectory, "corrupt.wav");
        await File.WriteAllTextAsync(corrupt, "not audio");
        var still = Path.Combine(_probeDirectory, "still.mkv");
        await File.WriteAllBytesAsync(still, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jX1sAAAAASUVORK5CYII="));
        var service = CreateService();
        (await service.ValidateFileAsync(still)).Failure!.Cause.Should().Be("media-rejected");
        (await service.RecognizePartialMediaAsync(still)).Should().BeFalse();

        var playlist = Path.Combine(_probeDirectory, "fake.wav");
        await File.WriteAllTextAsync(playlist, "ffconcat version 1.0\nfile silence.wav\n");
        var indirect = await service.ValidateFileAsync(playlist);
        indirect.IsValid.Should().BeFalse(); indirect.Failure!.Cause.Should().Be("probe-execution");
        (await service.RecognizePartialMediaAsync(playlist)).Should().BeNull();
        var valid = await service.ValidateFileAsync(audio);
        valid.IsValid.Should().BeTrue();
        valid.IsMediaFile.Should().BeTrue();
        valid.Format.Should().Be("wav");
        valid.Duration.Should().Be(TimeSpan.FromSeconds(1));
        valid.Codec.Should().Be("pcm_s16le");
        var again = await service.ValidateFileAsync(audio);
        again.IsMediaFile.Should().BeTrue();
        again.Format.Should().Be(valid.Format);
        again.Duration.Should().Be(valid.Duration);
        again.Codec.Should().Be(valid.Codec);
        await File.WriteAllTextAsync(audio, "replaced with invalid audio");
        var replaced = await service.ValidateFileAsync(audio);
        replaced.IsValid.Should().BeFalse();
        replaced.Failure!.Cause.Should().Be("media-rejected");
        var rejected = await service.ValidateFileAsync(corrupt);
        rejected.IsValid.Should().BeFalse();
        rejected.Failure!.Cause.Should().Be("media-rejected");
    }

    [Fact]
    public async Task MissingPathReportsStorageFailureRatherThanMediaCorruption()
    {
        await File.WriteAllTextAsync(Path.Combine(_probeDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"), "fixture");
        var result = await CreateService().ValidateFileAsync(Path.Combine(_probeDirectory, "missing.mkv"));
        result.IsValid.Should().BeFalse();
        result.Failure!.Cause.Should().Be("storage-access");
    }
}
