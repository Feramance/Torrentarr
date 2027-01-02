using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_release_metadata")]
internal sealed class ReleaseMetadataCacheRecord
{
    public string ProviderBinding { get; set; } = "";
    public string MediaType { get; set; } = "";
    public int TmdbId { get; set; }
    public long ReleaseDateUtcTicks { get; set; }
    public int? TvdbId { get; set; }
    public long CachedAtUtcTicks { get; set; }
}
