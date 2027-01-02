using System.Globalization;
using System.Net;
using RestSharp;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Http;

internal static class ResponseFailure
{
    internal static bool IsExplicitMutationRefusal(RestResponse response) => (int)response.StatusCode is >= 400 and < 500
        && response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests
        && response.ResponseStatus is ResponseStatus.Completed or ResponseStatus.Error;

    internal static FailureDiagnosis? Diagnose(RestResponse response, string dependency, string operation)
    {
        if (response.IsSuccessful) return null;
        var status = (int)response.StatusCode;
        var transportFailure = response.ErrorException == null ? null : FailureDiagnostics.FromException(response.ErrorException, dependency, operation);
        var cause = status >= 400 ? FailureDiagnostics.HttpCause(status)
            : response.ResponseStatus == ResponseStatus.TimedOut ? "timeout"
            : transportFailure?.Cause ?? "unknown";
        DateTimeOffset? retry = null;
        var advertised = response.Headers?.FirstOrDefault(h => string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
        if (long.TryParse(advertised, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0
            && seconds <= (DateTimeOffset.MaxValue - DateTimeOffset.UtcNow).TotalSeconds - 1)
            retry = DateTimeOffset.UtcNow.AddSeconds(seconds);
        else if (DateTimeOffset.TryParse(advertised, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) retry = date;
        return FailureDiagnostics.Create(dependency, operation, cause, status == 0 ? null : status,
            response.ResponseStatus + (transportFailure?.TransportStatus is { } detail ? "; " + detail : ""), retry, cause == "unknown" ? "unknown" : "observed");
    }
}

internal sealed class DependencyHttpException(FailureDiagnosis diagnosis, Exception? inner = null)
    : HttpRequestException(diagnosis.Summary, inner, diagnosis.HttpStatus is { } code ? (System.Net.HttpStatusCode)code : null),
        IFailureDiagnostic, IDiagnosticException
{
    public FailureDiagnosis Diagnosis => diagnosis;
    public string SafeDiagnostic => $"{diagnosis.Dependency}: {diagnosis.Summary}; operation={diagnosis.Operation}; HTTP={diagnosis.HttpStatus}; transport={diagnosis.TransportStatus}";
}
