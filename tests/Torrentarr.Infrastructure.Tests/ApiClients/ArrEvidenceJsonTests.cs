using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrEvidenceJsonTests
{
    [Theory]
    [InlineData("{'id':42}")]
    [InlineData("{\"id\":42,}")]
    [InlineData("{/*comment*/\"id\":42}")]
    [InlineData("{id:42}")]
    [InlineData("{\"id\":0x2a}")]
    [InlineData("{\"nested\":{\"id\":42,}}")]
    public void NonstandardJsonCannotBecomeRawEvidence(string text)
        => Assert.ThrowsAny<JsonException>(() => ArrEvidenceJson.Read(text, DateParseHandling.None));

    [Theory]
    [InlineData("[{\"id\":1},{\"id\":1}]")]
    [InlineData("[{\"id\":1,\"Id\":2}]")]
    [InlineData("[{\"id\":\"1\"}]")]
    [InlineData("[{}]")]
    public void HistoryInventoryRequiresUniqueNativeRecordIds(string json)
        => Assert.ThrowsAny<JsonException>(() => ArrEvidenceJson.ReadHistory(json));

    [Fact]
    public void HistoryInventoryPreservesExactRawDateText()
    {
        var rows = ArrEvidenceJson.ReadHistory("[{\"id\":1,\"date\":\"2026-01-02T03:04:05.001Z\"}]");
        Assert.Equal(JTokenType.String, rows[0]["date"]!.Type);
    }

    [Fact]
    public void StrictJsonKeepsExistingDateParsingAndIntegerIdentity()
    {
        const string text = """{"id":42,"timestamp":"2026-01-02T03:04:05Z","paths":["quoted \"path\"","folder\\name"]}""";
        var raw = ArrEvidenceJson.Read(text, DateParseHandling.None);
        Assert.Equal(42, raw["id"]!.Value<int>());
        Assert.Equal(JTokenType.String, raw["timestamp"]!.Type);
        Assert.Equal(JTokenType.Date, ArrEvidenceJson.Read(text)["timestamp"]!.Type);
        Assert.Equal("quoted \"path\"", raw["paths"]![0]!.Value<string>());
        Assert.Equal("folder\\name", raw["paths"]![1]!.Value<string>());
    }
}
