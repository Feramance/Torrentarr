using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_free_space_observations")]
internal sealed class FreeSpaceObservationRecord
{
    public string Client { get; set; } = "";
    public string Path { get; set; } = "";
    public string Session { get; set; } = "";
    public long Revision { get; set; }
    public long? CommittedBytes { get; set; }
    public long? RemainingBytes { get; set; }
    public long CompletedAtUtcTicks { get; set; }
    public long? StartedAtUtcTicks { get; set; }
    public string? BlockedReason { get; set; }
    public bool EnforcementFailed { get; set; }
}
