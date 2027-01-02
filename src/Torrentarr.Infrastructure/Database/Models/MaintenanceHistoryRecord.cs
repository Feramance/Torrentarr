using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_maintenance_history")]
public sealed class MaintenanceHistoryRecord
{
    public long Sequence { get; set; }
    public string RunId { get; set; } = "";
    public long StartedAtTicks { get; set; }
    public long CompletedAtTicks { get; set; }
    public string Data { get; set; } = "";
}
