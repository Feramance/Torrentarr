using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_inventory_cache")]
internal sealed class AutomationInventoryRecord
{
    public string Client { get; set; } = "";
    public string Hash { get; set; } = "";
    public string Generation { get; set; } = "";
    public byte[] Data { get; set; } = [];
    public byte[] Digest { get; set; } = [];
    public bool HasProtection { get; set; }
}
