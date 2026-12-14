using System.Net;
using Newtonsoft.Json;
using RestSharp;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrClientResponse
{
    internal static async Task<RestResponse> ExecuteAsync(RestClient client, RestRequest request, CancellationToken ct)
    {
        var response = await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
            () => HttpRetryHelper.ExecuteArrAsync(client, request, ct), ct: ct);
        await Torrentarr.Infrastructure.Services.ArrActivityTracking.RecordAcceptedAsync(request, response, ConfigMutationGuard.DispatchedActionToken(ct));
        return response;
    }

    internal static async Task<RestResponse> ExecuteOnceAsync(RestClient client, RestRequest request, CancellationToken ct)
    {
        using var submission = new RestClient(new RestClientOptions(client.Options.BaseUrl!)
        {
            FollowRedirects = false,
            Timeout = client.Options.Timeout,
            RemoteCertificateValidationCallback = client.Options.RemoteCertificateValidationCallback
        });
        return await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
            () => ConfigMutationGuard.AdmitAction<Task<RestResponse>>(() => submission.ExecuteAsync(request,
                ConfigMutationGuard.DispatchedActionToken(ct)), ct), ct: ct);
    }

    internal static void EnsureSuccess(RestResponse response, string operation)
    {
        if (response.ResponseStatus != ResponseStatus.Completed)
        {
            throw new ArrApiException(
                $"Arr API {operation} failed: {response.ResponseStatus}",
                (int)response.StatusCode >= 400 ? response.StatusCode : null,
                response.ErrorMessage, ResponseFailure.Diagnose(response, "Arr", operation));
        }

        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 200 and < 300)
            return;

        var status = statusCode != 0
            ? $"{statusCode} {response.StatusDescription}"
            : response.ResponseStatus.ToString();

        throw new ArrApiException(
            $"Arr API {operation} failed: HTTP {status}",
            statusCode != 0 ? (HttpStatusCode)statusCode : null,
            response.ErrorMessage, ResponseFailure.Diagnose(response, "Arr", operation));
    }

    internal static T DeserializeOrDefault<T>(string? content) where T : new()
    {
        if (string.IsNullOrWhiteSpace(content))
            return new T();

        return JsonConvert.DeserializeObject<T>(content) ?? new T();
    }

    /// <summary>
    /// pyarr-unmapped HTTP 4xx/5xx (including 415) that should skip one series, not kill the worker.
    /// </summary>
    internal static bool IsArrHttpError(Exception ex)
    {
        if (ex is ArrApiException { StatusCode: { } code })
        {
            var n = (int)code;
            return n is >= 400 and <= 599;
        }
        return false;
    }

    /// <summary>
    /// Connectivity / incomplete HTTP that should abort remaining series fetches.
    /// </summary>
    internal static bool IsArrTransportError(Exception ex)
        => ex is HttpRequestException or TimeoutException or TaskCanceledException
           || (ex is ArrApiException api && api.StatusCode is null);

    internal static void RaiseIfAllEpisodeFetchesFailed(int attempted, int failed, Exception? lastFailure)
    {
        if (attempted > 0 && failed == attempted && lastFailure != null)
            throw lastFailure;
    }
}
