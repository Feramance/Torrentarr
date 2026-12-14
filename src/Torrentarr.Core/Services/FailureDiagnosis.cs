using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Torrentarr.Core.Services;

/// <summary>Observed failure evidence, independent of the decision made by a caller.</summary>
public sealed record FailureDiagnosis(string Dependency, string Operation, string Cause, string Confidence,
    string Summary, string Remediation, int? HttpStatus = null, string? TransportStatus = null,
    DateTimeOffset? RetryAt = null);

public interface IFailureDiagnostic
{
    FailureDiagnosis Diagnosis { get; }
}

public static class FailureDiagnostics
{
    public static FailureDiagnosis Create(string dependency, string operation, string cause, int? status = null,
        string? transport = null, DateTimeOffset? retryAt = null, string confidence = "observed")
    {
        var (summary, remediation) = cause switch
        {
            "authentication" => ("Authentication or access was refused", "Check credentials, account permissions and proxy access rules."),
            "rate-limit" => ("The dependency is throttling requests", "Respect any advertised retry time and review request frequency."),
            "service" => ("The dependency returned a server error", "Check the dependency and any reverse proxy logs."),
            "dns" => ("Name resolution failed", "Check DNS on the host making this request."),
            "connection" => ("A connection could not be established", "Check the endpoint, routing, firewall and service availability."),
            "timeout" => ("The request timed out; completion is unconfirmed", "Check dependency responsiveness and verify the operation before retrying."),
            "tls" => ("TLS negotiation or certificate validation failed", "Check the endpoint certificate, trust chain and TLS configuration."),
            "malformed-response" => ("The dependency returned an unreadable response", "Check API compatibility and reverse proxy responses."),
            "storage-access" => ("The path could not be accessed", "Check path mappings, mounts and the service user's permissions."),
            "database-busy" => ("The SQLite writer stayed busy after retries", "Check for long-running writes or overlapping maintenance. The next fresh observation retries the update."),
            "probe-execution" => ("Media inspection could not complete", "Check ffprobe execution, permissions and storage access; media corruption is unconfirmed."),
            "media-rejected" => ("ffprobe reported invalid input data", "Inspect the media and probe evidence before replacing the download."),
            "peer-limit" => ("The tracker refused additional peers", "Review duplicate sessions and the tracker's peer limits."),
            "registration" => ("The tracker rejected torrent registration", "Check torrent registration on the tracker; preserve protected data."),
            "tracker-network" => ("Multiple trackers are unreachable; a shared connectivity problem is possible", "Check tracker responses, client DNS, proxy, VPN and interface binding."),
            "http-rejected" => ("The dependency refused the request", "Check the HTTP status, API compatibility and access configuration."),
            _ => ("The cause could not be established", "Check dependency logs and the observed operation; do not infer torrent corruption from this failure.")
        };
        return new(DiagnosticText.Safe(dependency), DiagnosticText.Safe(operation), cause, cause == "unknown" ? "unknown" : confidence,
            summary, remediation, status, transport == null ? null : DiagnosticText.Safe(transport), retryAt);
    }

    public static FailureDiagnosis FromException(Exception error, string dependency, string operation)
    {
        var chain = new List<Exception>();
        for (var current = error; current != null; current = current.InnerException) chain.Add(current);
        if (chain.OfType<IFailureDiagnostic>().FirstOrDefault() is { } diagnostic) return diagnostic.Diagnosis;
        var http = chain.OfType<HttpRequestException>().FirstOrDefault();
        var socket = chain.OfType<SocketException>().FirstOrDefault();
        var cause = chain.Any(e => e is AuthenticationException) || http?.HttpRequestError == HttpRequestError.SecureConnectionError ? "tls"
            : http?.HttpRequestError == HttpRequestError.NameResolutionError || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData ? "dns"
            : chain.Any(e => e is TimeoutException or OperationCanceledException) || socket?.SocketErrorCode == SocketError.TimedOut ? "timeout"
            : http?.StatusCode != null ? HttpCause((int)http.StatusCode)
            : socket != null || http?.HttpRequestError == HttpRequestError.ConnectionError ? "connection"
            : http?.HttpRequestError is HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError ? "malformed-response"
            : http != null ? "unknown"
            : chain.Any(e => e is UnauthorizedAccessException)
                || (dependency is "storage" or "ffprobe" && chain.Any(e => e is IOException)) ? "storage-access"
            : chain.Any(e => e is System.Text.Json.JsonException or Newtonsoft.Json.JsonException) ? "malformed-response" : "unknown";
        return Create(dependency, operation, cause, http?.StatusCode is { } code ? (int)code : null,
            socket?.SocketErrorCode.ToString() ?? http?.HttpRequestError.ToString(), confidence: cause == "unknown" ? "unknown" : "observed");
    }

    public static string HttpCause(int status) => status switch
    {
        401 or 403 => "authentication",
        429 => "rate-limit",
        408 or 504 => "timeout",
        >= 500 => "service",
        >= 400 => "http-rejected",
        _ => "unknown"
    };
}

/// <summary>A bounded operation scope carries evidence through legacy boolean-return adapters.</summary>
public sealed class FailureObservation : IDisposable
{
    private static readonly AsyncLocal<FailureObservation?> Active = new();
    private readonly FailureObservation? _previous;
    private readonly Dictionary<(string Dependency, string Operation), FailureDiagnosis> _failures = new();
    public FailureDiagnosis? Failure { get { lock (_failures) return _failures.Values.LastOrDefault(); } }
    private FailureObservation() { _previous = Active.Value; Active.Value = this; }
    public static FailureObservation Begin() => new();
    public static FailureDiagnosis? Current => Active.Value?.Failure;
    public static void Record(FailureDiagnosis diagnosis)
    {
        if (Active.Value is { } scope)
            lock (scope._failures) scope._failures[(diagnosis.Dependency, diagnosis.Operation)] = diagnosis;
    }
    public static void Complete(string dependency, string operation)
    {
        if (Active.Value is { } scope)
            lock (scope._failures) scope._failures.Remove((dependency, operation));
    }
    public void Dispose() => Active.Value = _previous;
}
