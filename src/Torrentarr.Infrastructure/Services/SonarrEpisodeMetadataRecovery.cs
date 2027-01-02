using System.Net;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;

namespace Torrentarr.Infrastructure.Services;

/// <summary>One catalog cycle's bounded, read-only fallback for installed Sonarr files.</summary>
internal sealed class SonarrEpisodeMetadataRecovery(SonarrClient client, SonarrEpisodeMetadataRecovery.Cursor cursor, ILogger logger, string instance, bool legacyApp)
{
    // Large healthy batches take one read; the cursor rotates even when a bad batch exhausts the split budget.
    internal const int RequestLimit = 15;
    private const int BatchSize = 32;
    private int _remaining = RequestLimit;

    internal sealed class Cursor
    {
        public string Server { get; set; } = "";
        public int Series { get; set; }
        public Dictionary<int, int> Files { get; set; } = [];
    }

    internal bool Verified(EpisodeFile? file, int series, int id)
        => id > 0 && file?.Id == id && file.SeriesId == series && file.Quality?.QualityDefinition?.Id is > 0
            && file.QualityCutoffNotMet.HasValue
            && (legacyApp || (file.CustomFormatScore.HasValue
                && file.CustomFormats is { } formats && formats.All(format => !string.IsNullOrWhiteSpace(format?.Name))));

    internal async Task FillAsync(int series, IEnumerable<int> missing, Dictionary<int, EpisodeFile> files, CancellationToken ct)
    {
        if (_remaining == 0) return;
        var after = cursor.Files.GetValueOrDefault(series);
        var ids = missing.Where(id => id > 0).Distinct().OrderBy(id => id <= after).ThenBy(id => id).ToArray();
        for (var offset = 0; offset < ids.Length && _remaining > 0;)
        {
            var size = Math.Min(ids.Length - offset, BatchSize);
            var batch = ids[offset..(offset + size)];
            cursor.Series = series;
            if (!await ReadAsync(batch)) break;
            offset += size;
        }

        async Task<bool> ReadAsync(int[] batch)
        {
            if (_remaining == 0) return false;
            _remaining--;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var rows = await client.GetEpisodeFilesByIdsAsync(batch, deadline.Token);
                foreach (var file in rows)
                    if (batch.Contains(file.Id) && Verified(file, series, file.Id))
                        files[file.Id] = file;
                cursor.Files[series] = batch[^1];
                return true;
            }
            catch (ArrApiException ex) when (ex.StatusCode == HttpStatusCode.InternalServerError)
            {
                if (batch.Length == 1)
                {
                    cursor.Files[series] = batch[0];
                    return true;
                }
                var middle = batch.Length / 2;
                return await ReadAsync(batch[..middle]) && await ReadAsync(batch[middle..]);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is ArrApiException or HttpRequestException or JsonException or OperationCanceledException)
            {
                logger.LogDebug("Sonarr file metadata isolation stopped for {Instance}/{SeriesId}: {Reason}",
                    instance, series, DiagnosticText.Error(ex));
                // No reason to probe other IDs on this connection after a non-record-specific failure.
                _remaining = 0;
                return false;
            }
        }
    }
}
