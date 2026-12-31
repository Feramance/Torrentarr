using FluentAssertions;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class CurrentImportContentProofTests
{
    [Fact]
    public async Task ResumedByteProofCannotCombineDifferentFileVersionsEvenIfMtimeIsRestored()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-import-proof-");
        try
        {
            var a = Path.Combine(dir.FullName, "source.bin");
            var b = Path.Combine(dir.FullName, "installed.bin");
            const long length = (64L << 20) + 1;
            await using (var stream = File.Create(a)) stream.SetLength(length);
            await using (var stream = File.Create(b))
            {
                stream.SetLength(length);
                stream.Position = length - 1;
                stream.WriteByte(1);
            }
            var sourceStamp = ArrImportService.CurrentFileStamp(a, length);
            var destinationStamp = ArrImportService.CurrentFileStamp(b, length);
            if (sourceStamp == null || destinationStamp == null)
            {
                // A filesystem without versioned identity cannot establish this optional proof.
                (await ArrImportService.ComparePayloadChunkAsync(a, b, length, 0,
                    sourceStamp ?? "", destinationStamp ?? "", default)).Should().BeNull();
                return;
            }
            var first = await ArrImportService.ComparePayloadChunkAsync(a, b, length, 0, sourceStamp, destinationStamp, default);
            first.Should().Be(64L << 20);
            (await ArrImportService.ComparePayloadChunkAsync(a, b, length, first!.Value, sourceStamp, destinationStamp, default))
                .Should().Be(-1, "the unequal final byte cannot be skipped");
            var oldWrite = File.GetLastWriteTimeUtc(a);
            await Task.Delay(25);
            await using (var stream = File.OpenWrite(a)) stream.WriteByte(1);
            File.SetLastWriteTimeUtc(a, oldWrite);
            File.GetLastWriteTimeUtc(a).Should().Be(oldWrite);
            ArrImportService.CurrentFileStamp(a, length).Should().NotBe(sourceStamp);
            (await ArrImportService.ComparePayloadChunkAsync(a, b, length, first.Value, sourceStamp, destinationStamp, default))
                .Should().BeNull("changes before the saved comparison cursor invalidate all prior chunks");
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExactVersionedEqualFilesCompleteAComparison()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-import-equality-");
        try
        {
            var a = Path.Combine(dir.FullName, "source.bin");
            var b = Path.Combine(dir.FullName, "installed.bin");
            await File.WriteAllTextAsync(a, "disposable exact payload");
            await File.WriteAllTextAsync(b, "disposable exact payload");
            var length = new FileInfo(a).Length;
            var first = ArrImportService.CurrentFileStamp(a, length);
            var second = ArrImportService.CurrentFileStamp(b, length);
            if (first == null || second == null)
            {
                (await ArrImportService.ComparePayloadChunkAsync(a, b, length, 0, first ?? "", second ?? "", default)).Should().BeNull();
                return;
            }
            (await ArrImportService.ComparePayloadChunkAsync(a, b, length, 0, first, second, default)).Should().Be(length);
        }
        finally { dir.Delete(recursive: true); }
    }
}
