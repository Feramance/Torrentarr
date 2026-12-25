using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_timers")]
public sealed class TorrentTimer
{
    public string Client { get; set; } = "";
    public string Hash { get; set; } = "";
    public long AddedOn { get; set; }
    public string Kind { get; set; } = "";
    public string Category { get; set; } = "";
    public string Evidence { get; set; } = "";
    public long ObservedAtUtc { get; set; }
    public long StartedAtUtc { get; set; }
    public long ExpiresAtUtc { get; set; }
}
