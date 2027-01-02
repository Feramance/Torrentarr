using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_sonarr_search_retries")]
[PrimaryKey(nameof(ArrInstance), nameof(DownloadId), nameof(ActionId))]
public sealed class SonarrSearchRetry
{
    public string ArrInstance { get; set; } = "";
    public string DownloadId { get; set; } = "";
    public string ActionId { get; set; } = "";
    public string? Server { get; set; }
    public string? OwnerCategory { get; set; }
    public string CandidatesJson { get; set; } = "[]";
    // The historical table also holds other Arr replacement searches.
    public bool BlocklistPending { get; set; }
    public int ConsecutiveFailures { get; set; }
    public long? RetryAfterUnixSeconds { get; set; }
}
