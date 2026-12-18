using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ArrQueueAttributionPathsTests
{
    [Theory]
    [InlineData("/arr/Media", "/torrent/Media", "/torrent", "/arr", "one")]
    [InlineData("/arr/media", "/torrent/Media", "/torrent", "/arr", null)]
    [InlineData("/arr/Media", "/torrent-else/Media", "/torrent", "/arr", null)]
    [InlineData("/arr/Media", "/torrent/Media", "/torrent", "/arr/../arr", null)]
    [InlineData("/arr/Media", @"C:\DOWNLOADS\Media", @"c:\downloads", "/arr", "one")]
    [InlineData(@"z:\out\media", "/torrent/Media", "/torrent", @"Z:\Out", "one")]
    public void UsesAbsoluteBoundariesAndTheDestinationPathDomain(string output, string payload, string remote, string local, string? expected)
    {
        var mappings = new JArray(new JObject { ["host"] = "client-one", ["remotePath"] = remote, ["localPath"] = local });
        Assert.Equal(expected, ArrImportService.AttributeQueuePath(output, [new("one", "client-one", payload)], mappings));
    }

    [Fact]
    public void HoldsWhenDistinctClientsTranslateToTheSamePath()
    {
        var mappings = JArray.Parse("""
            [{"host":"client-one","remotePath":"/client-one","localPath":"/arr"},
             {"host":"client-two","remotePath":"/client-two","localPath":"/arr"}]
            """);
        Assert.Null(ArrImportService.AttributeQueuePath("/arr/Media",
            [new("one", "client-one", "/client-one/Media"), new("two", "client-two", "/client-two/Media")], mappings));
    }
}
