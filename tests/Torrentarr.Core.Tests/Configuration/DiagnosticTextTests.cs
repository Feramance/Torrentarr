using FluentAssertions;
using Torrentarr.Core.Services;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class DiagnosticTextTests
{
    [Theory]
    [InlineData("https://user:password@example.test/passkey/announce?token=secret")]
    [InlineData("password=secret; token=other; apiKey=credential")]
    [InlineData("Authorization=Bearer secret")]
    [InlineData("\"apiKey\": \"secret\"")]
    [InlineData("Bearer secret")]
    [InlineData("qbt_secretABCDEFGHIJKLMNOPQRSTUV")]
    public void SecretsAreNeverIncluded(string input)
    {
        var text = DiagnosticText.Safe(input);
        text.Should().NotContain("password@example").And.NotContain("/passkey/").And.NotContain("secret").And.NotContain("credential");
    }

    [Theory]
    [InlineData("udp://tracker.example:6969/announce/opaque-private-path")]
    [InlineData("UDP://user:credential@tracker.example:6969/opaque-private-path?key=private")]
    public void UdpTrackerDiagnosticsRetainHostButNeverAnnounceCredentials(string url)
    {
        var safe = DiagnosticText.Safe($"Tracker replied: {url}");
        safe.Should().Contain("udp://tracker.example:6969/[redacted]")
            .And.NotContain("opaque-private-path").And.NotContain("credential").And.NotContain("key=private").And.NotContain("user:");
    }

    [Fact]
    public void HttpFailureIncludesStatusWithoutRawResponse()
    {
        var text = DiagnosticText.Error(new HttpRequestException("secret response", null, System.Net.HttpStatusCode.Forbidden));
        text.Should().Contain("403").And.NotContain("secret response");
    }
}
