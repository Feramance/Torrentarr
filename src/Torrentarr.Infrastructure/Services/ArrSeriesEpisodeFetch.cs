using Torrentarr.Infrastructure.ApiClients.Arr;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// qBitrr 5.14.4: per-series Arr HTTP errors skip that series; transport errors abort;
/// all-fail rethrows so ingest is not marked complete.
/// </summary>
internal static class ArrSeriesEpisodeFetch
{
    /// <summary>
    /// Classify a failed episode list fetch. Returns true to skip this series.
    /// Transport errors are rethrown.
    /// </summary>
    public static bool ShouldSkipSeries(Exception ex)
    {
        if (ArrClientResponse.IsArrTransportError(ex))
            throw ex;
        if (ArrClientResponse.IsArrHttpError(ex))
            return true;
        throw ex;
    }
}
