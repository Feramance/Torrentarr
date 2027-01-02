using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

internal static class ArrClientResponse
{
    internal static async Task<RestResponse> ExecuteAsync(RestClient client, RestRequest request, CancellationToken ct, bool returnInternalServerError = false)
    {
        var response = await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
            () => HttpRetryHelper.ExecuteArrAsync(client, request, ct, returnInternalServerError), ct: ct);
        await Torrentarr.Infrastructure.Services.ArrActivityTracking.RecordAcceptedAsync(request, response, ConfigMutationGuard.DispatchedActionToken(ct));
        // Arr catalog consumers use the already-decoded text, not the duplicate byte buffer.
        // Release the raw GET body before row validation and object materialization.
        if (request.Method == Method.Get && response.Content != null) response.RawBytes = null;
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
        var response = await Torrentarr.Infrastructure.Services.WorkerHistory.ExecuteAsync(request,
            () => HttpRetryHelper.StartMutation(submission, request, ct), ct: ct);
        if (request.Resource.EndsWith("/command", StringComparison.Ordinal) && IsCandidateRejection(response))
            Torrentarr.Infrastructure.Services.ArrActivityTracking.RecordCandidateRejection();
        return response;
    }

    internal static async Task<bool> DeleteQueueAsync(RestClient client, RestRequest request, int id,
        bool removeFromClient, bool blocklist, bool skipRedownload, bool throwOnFailure, bool singleAttempt, CancellationToken ct)
    {
        request.AddQueryParameter("removeFromClient", removeFromClient.ToString().ToLower());
        request.AddQueryParameter("blocklist", blocklist.ToString().ToLower());
        request.AddQueryParameter("skipRedownload", skipRedownload.ToString().ToLowerInvariant());
        var response = singleAttempt ? await ExecuteOnceAsync(client, request, ct)
            : await ExecuteAsync(client, request, ct);
        if (throwOnFailure) EnsureSuccess(response, $"DELETE queue/{id} (blocklist={blocklist})");
        return response.IsSuccessful;
    }

    // An ordinary proxy/endpoint 400 is not proof this media item alone was rejected.
    internal static bool IsCandidateRejection(RestResponse response)
    {
        if ((int)response.StatusCode is not (400 or 422) || string.IsNullOrEmpty(response.Content))
            return false;
        try
        {
            var errors = JArray.Parse(response.Content);
            return errors.Count > 0 && errors.All(error => error is JObject validation
                && validation.GetValue("propertyName", StringComparison.OrdinalIgnoreCase)?.ToString().ToLowerInvariant()
                    is "movieids" or "episodeids" or "seriesid" or "seasonnumber" or "albumids" or "authorid" or "bookids");
        }
        catch (JsonException) { return false; }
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
