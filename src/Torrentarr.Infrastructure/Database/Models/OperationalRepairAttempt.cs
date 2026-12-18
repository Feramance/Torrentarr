using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_operational_repair_attempts")]
public sealed class OperationalRepairAttempt
{
    public long Id { get; set; }
    public long IssueId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
    public string Outcome { get; set; } = "";
    public string? Detail { get; set; }
}
