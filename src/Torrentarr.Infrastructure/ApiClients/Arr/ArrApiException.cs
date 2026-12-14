using System.Net;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

/// <summary>
/// Thrown when an Arr API request fails. Callers must not treat failures as empty data.
/// </summary>
public sealed class ArrApiException : Exception, Torrentarr.Core.Services.IDiagnosticException, Torrentarr.Core.Services.IFailureDiagnostic
{
    public ArrApiException(string message, HttpStatusCode? statusCode = null, string? errorMessage = null, Torrentarr.Core.Services.FailureDiagnosis? diagnosis = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorMessage = errorMessage;
        Diagnosis = diagnosis ?? Torrentarr.Core.Services.FailureDiagnostics.Create("Arr", "API request", statusCode is { } code ? Torrentarr.Core.Services.FailureDiagnostics.HttpCause((int)code) : "unknown", statusCode is { } status ? (int)status : null);
    }

    public Torrentarr.Core.Services.FailureDiagnosis Diagnosis { get; }

    public string SafeDiagnostic => $"Arr API request failed; HTTP status={(StatusCode.HasValue ? ((int)StatusCode.Value).ToString() : "not supplied")}. {Diagnosis.Summary}; transport={Diagnosis.TransportStatus}. Response body omitted to protect credentials.";

    public HttpStatusCode? StatusCode { get; }

    public string? ErrorMessage { get; }
}
