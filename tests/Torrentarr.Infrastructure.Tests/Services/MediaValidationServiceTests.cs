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
    public async Task ValidateDirectoryAsync_AllowlistSkipsNonMatchingFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "torrentarr-ffprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "notes.txt"), "x");
        await File.WriteAllTextAsync(Path.Combine(dir, "movie.mkv"), "x");
        try
        {
            var service = CreateService();
            var result = await service.ValidateDirectoryAsync(dir, extensionAllowlist: new[] { @"\.mkv" });

            result.Results.Should().ContainSingle(r => r.FilePath.EndsWith("movie.mkv"));
            result.ValidFiles.Should().Be(1);
            result.HasValidMedia.Should().BeTrue();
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
    [InlineData("Invalid data found when processing input", "media-rejected", 1)]
    [InlineData("Permission denied", "probe-execution", 1)]
    [InlineData("", "probe-execution", 0)]
    public async Task ProbeEvidenceDistinguishesInvalidInputFromExecutionFailure(string stderr, string cause, int exitCode)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a local POSIX probe fixture");
        var probe = Path.Combine(_probeDirectory, "ffprobe");
        await File.WriteAllTextAsync(probe, $"#!/bin/sh\nprintf '%s' '{stderr}' >&2\nprintf 'null'\nexit {exitCode}\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var media = Path.Combine(_probeDirectory, "movie.mkv");
        await File.WriteAllTextAsync(media, "fixture");
        var result = await CreateService().ValidateFileAsync(media);
        result.IsValid.Should().BeFalse();
        result.Failure!.Cause.Should().Be(cause);
    }

    [Fact]
    public async Task MissingPathReportsStorageFailureRatherThanMediaCorruption()
    {
        await File.WriteAllTextAsync(Path.Combine(_probeDirectory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe"), "fixture");
        var result = await CreateService().ValidateFileAsync(Path.Combine(_probeDirectory, "missing.mkv"));
        result.IsValid.Should().BeFalse();
        result.Failure!.Cause.Should().Be("storage-access");
        var directory = await CreateService().ValidateDirectoryAsync(Path.Combine(_probeDirectory, "missing"));
        directory.HasValidMedia.Should().BeFalse();
        directory.Failure!.Cause.Should().Be("storage-access");
    }

    [Fact]
    public void MatchesExtensionAllowlist_RegexAndPlainExtension()
    {
        MediaValidationService.MatchesExtensionAllowlist("film.mkv", new[] { @"\.mkv" }).Should().BeTrue();
        MediaValidationService.MatchesExtensionAllowlist("film.mkv", new[] { ".mkv" }).Should().BeTrue();
        MediaValidationService.MatchesExtensionAllowlist("film.txt", new[] { ".mkv" }).Should().BeFalse();
    }
}
