using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using FluentAssertions;
using RestSharp;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class FailureDiagnosisTests
{
    [Theory]
    [InlineData(401, "authentication")]
    [InlineData(403, "authentication")]
    [InlineData(429, "rate-limit")]
    [InlineData(500, "service")]
    [InlineData(502, "service")]
    [InlineData(504, "timeout")]
    [InlineData(404, "http-rejected")]
    public async Task BooleanAdapterRetainsHttpCauseWithoutChangingItsResult(int status, string cause)
    {
        using var observation = FailureObservation.Begin();
        var response = await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post),
            () => Task.FromResult(new RestResponse { StatusCode = (HttpStatusCode)status, ResponseStatus = ResponseStatus.Completed }));
        response.IsSuccessful.Should().BeFalse();
        var issue = new OperationalIssueReport("search.submission", "automation", "Generic failure", "Work held", "Check logs")
            .WithFailure(observation.Failure).WithEvidence("Search API returned false");
        issue.Evidence!.Failure!.Cause.Should().Be(cause);
        issue.Evidence.Failure.HttpStatus.Should().Be(status);
        issue.Code.Should().Be("search.submission");
        issue.Title.Should().Contain(issue.Evidence.Failure.Summary);
    }

    [Fact]
    public void UnknownCauseKeepsTheOperationTitleAndFailureEvidence()
    {
        var failure = FailureDiagnostics.Create("torrent processing", "process torrent", "unknown");
        var issue = new OperationalIssueReport("torrent.processing", "automation", "Torrent processing failed", "Work held", "Check logs")
            .WithFailure(failure);

        issue.Title.Should().Be("Torrent processing failed");
        issue.Evidence!.Failure.Should().Be(failure);
    }

    [Theory]
    [InlineData("120")]
    [InlineData("Mon, 30 Nov 2026 15:00:00 GMT")]
    public void AdvertisedRetryTimeIsEvidenceOnly(string retryAfter)
    {
        var before = DateTimeOffset.UtcNow;
        var response = new RestResponse
        {
            StatusCode = HttpStatusCode.TooManyRequests,
            ResponseStatus = ResponseStatus.Completed,
            Headers = [new HeaderParameter("Retry-After", retryAfter)]
        };
        var failure = ResponseFailure.Diagnose(response, "Arr", "search")!;
        failure.RetryAt.Should().NotBeNull();
        if (retryAfter == "120") failure.RetryAt.Should().BeOnOrAfter(before.AddSeconds(120)).And.BeBefore(before.AddSeconds(125));
        else failure.RetryAt.Should().Be(DateTimeOffset.Parse(retryAfter, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TransportEvidenceSurvivesArrExceptionWithoutExposingResponseBody()
    {
        var response = new RestResponse
        {
            ResponseStatus = ResponseStatus.Error,
            ErrorException = new HttpRequestException("https://user:secret@example/announce/passkey", new SocketException((int)SocketError.HostNotFound)),
            Content = "password=secret",
            ErrorMessage = "token=secret"
        };
        var failure = Assert.Throws<ArrApiException>(() => ArrClientResponse.EnsureSuccess(response, "GET catalog"));
        failure.Diagnosis.Cause.Should().Be("dns");
        DiagnosticText.Error(failure).Should().Contain("Name resolution").And.NotContain("secret").And.NotContain("passkey");
    }

    [Fact]
    public void TransportAndLocalFailuresAreNotTorrentCorruption()
    {
        FailureDiagnostics.FromException(new HttpRequestException("TLS", new AuthenticationException()), "Arr", "read").Cause.Should().Be("tls");
        FailureDiagnostics.FromException(new TimeoutException(), "Arr", "read").Cause.Should().Be("timeout");
        FailureDiagnostics.FromException(new UnauthorizedAccessException(), "storage", "read").Cause.Should().Be("storage-access");
        FailureDiagnostics.FromException(new JsonException(), "Arr", "read").Cause.Should().Be("malformed-response");
        FailureDiagnostics.FromException(new Newtonsoft.Json.JsonSerializationException(), "Arr", "read").Cause.Should().Be("malformed-response");
        FailureDiagnostics.FromException(new Exception("something failed"), "Arr", "read").Confidence.Should().Be("unknown");
    }

    [Fact]
    public async Task CancellationDoesNotCreateADependencyFailure()
    {
        using var observation = FailureObservation.Begin();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post),
            () => Task.FromCanceled<RestResponse>(cancellation.Token), ct: cancellation.Token));
        observation.Failure.Should().BeNull();
    }

    [Theory]
    [InlineData("one", "abc", "api/v2/torrents/files", 404, true)]
    [InlineData("two", "abc", "api/v2/torrents/files", 404, false)]
    [InlineData("one", "other", "api/v2/torrents/files", 404, false)]
    [InlineData("one", "abc", "api/v2/torrents/info", 404, false)]
    [InlineData("one", "abc", "api/v2/torrents/files", 403, false)]
    public async Task InventoryAbsenceOnlyDefersMatchingRead404(string client, string hash, string resource, int status, bool deferred)
    {
        using var failures = FailureObservation.Begin();
        using (var pending = new WorkerHistory.InventoryNotFoundObservation("one", "abc", "api/v2/torrents/files"))
        {
            await WorkerHistory.ExecuteAsync(new RestRequest(resource, Method.Get).AddQueryParameter("hash", hash),
                () => Task.FromResult(new RestResponse { StatusCode = (HttpStatusCode)status, ResponseStatus = ResponseStatus.Completed }), client);
            if (deferred) failures.Failure.Should().BeNull();
            else { failures.Failure.Should().NotBeNull(); failures.Failure!.HttpStatus.Should().Be(status); }
            pending.ConfirmAbsent();
        }
        if (deferred) failures.Failure.Should().BeNull();
        else failures.Failure!.HttpStatus.Should().Be(status);
    }

    [Fact]
    public async Task EvidenceIsScopedAndOnlyMatchingSuccessClearsIt()
    {
        using (var observation = FailureObservation.Begin())
        {
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post),
                () => Task.FromResult(new RestResponse { StatusCode = HttpStatusCode.ServiceUnavailable, ResponseStatus = ResponseStatus.Completed }));
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/system/status"),
                () => Task.FromResult(Success()));
            observation.Failure!.Cause.Should().Be("service");
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/movie/42"),
                () => Task.FromResult(new RestResponse { StatusCode = HttpStatusCode.TooManyRequests, ResponseStatus = ResponseStatus.Completed }));
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/movie/42"), () => Task.FromResult(Success()));
            observation.Failure!.Cause.Should().Be("service", "recovery of a second operation cannot erase the first failure");
            await WorkerHistory.ExecuteAsync(new RestRequest("/api/v3/command", Method.Post), () => Task.FromResult(Success()));
            observation.Failure.Should().BeNull();
        }
        FailureObservation.Current.Should().BeNull();
        using var next = FailureObservation.Begin();
        new OperationalIssueReport("test", "system", "Unrelated", "", "").WithEvidence("new operation").Evidence!.Failure.Should().BeNull();
    }

    [Theory]
    [InlineData("Too many announces", "rate-limit")]
    [InlineData("Invalid passkey", "authentication")]
    [InlineData("Unregistered passkey", "authentication")]
    [InlineData("You already have 3 peers on this torrent", "peer-limit")]
    [InlineData("Torrent has been deleted.", "registration")]
    [InlineData("info hash is not authorized", "registration")]
    [InlineData("Host not found", "dns")]
    [InlineData("Connection timed out", "timeout")]
    [InlineData("Certificate verify failed", "tls")]
    [InlineData("Something unusual", "unknown")]
    public void TrackerMessagesHaveSpecificButQualifiedCauses(string message, string cause)
        => TrackerRecovery.Diagnose(message).Cause.Should().Be(cause);

    [Fact]
    public void OldEvidenceJsonRemainsReadable()
        => JsonSerializer.Deserialize<IssueEvidence>("{\"Detail\":\"old evidence\"}")!.Failure.Should().BeNull();

    private static RestResponse Success() => new()
    {
        StatusCode = HttpStatusCode.OK,
        ResponseStatus = ResponseStatus.Completed,
        IsSuccessStatusCode = true
    };
}
