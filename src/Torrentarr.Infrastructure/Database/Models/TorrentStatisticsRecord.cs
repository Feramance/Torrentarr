using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_statistics_cache")]
internal sealed class TorrentStatisticsRecord
{
    public string Client { get; set; } = "";
    public string Generation { get; set; } = "";
    public DateTimeOffset? ObservedAt { get; set; }
    public string? Error { get; set; }
    public int Interval { get; set; }
    public byte[] Data { get; set; } = [];
    public byte[] Digest { get; set; } = [];
}
