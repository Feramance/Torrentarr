using FluentAssertions;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class CurrentImportContentProofTests
{
    [Fact]
    public async Task LegacyProofUsesOnlyNativeSourceVersionFenceNotLibraryFile()
    {
        var dir = Directory.CreateTempSubdirectory("torrentarr-import-proof-");
        try
        {
            var source = Path.Combine(dir.FullName, "source.bin");
            var destination = Path.Combine(dir.FullName, "library.bin");
            await File.WriteAllTextAsync(source, "native payload");
            await File.WriteAllTextAsync(destination, "post-processed content of another size");
            var length = new FileInfo(source).Length;
            var sourceStamp = ArrImportService.CurrentFileStamp(source, length);
            var proof = new CurrentImportContentProof(sourceStamp ?? new string('A', 64), new string('B', 64), destination, 7,
                length, DateTime.UtcNow.Ticks, Guid.NewGuid().ToString("N"));
            ArrImportService.MatchesHistoricalNativeSourceProof(proof, source, length).Should().Be(sourceStamp != null);
            File.Delete(destination);
            ArrImportService.MatchesHistoricalNativeSourceProof(proof, source, length).Should().Be(sourceStamp != null);
            var originalWrite = File.GetLastWriteTimeUtc(source);
            await Task.Delay(25);
            await using (var stream = File.OpenWrite(source)) stream.WriteByte(1);
            File.SetLastWriteTimeUtc(source, originalWrite);
            ArrImportService.MatchesHistoricalNativeSourceProof(proof, source, length).Should().BeFalse(
                "restoring the weak timestamp cannot bypass old native source protection");
        }
        finally { dir.Delete(recursive: true); }
    }
}
