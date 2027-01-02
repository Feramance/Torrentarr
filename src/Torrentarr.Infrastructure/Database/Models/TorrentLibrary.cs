using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Torrentarr.Infrastructure.Database.Models;

/// <summary>
/// Torrent library model matching qBitrr's Peewee schema
/// Tracks torrent state across qBit instances
/// </summary>
[Table("torrentlibrary")]
[Index(nameof(Hash), nameof(QbitInstance), IsUnique = true)]
[Index(nameof(ClientEndpointBinding), nameof(ImportScanPath))]
public class TorrentLibrary
{
    [Key]
    public int Id { get; set; }

    [Column("hash"), ConcurrencyCheck]
    [Required]
    public string Hash { get; set; } = "";

    [Column("category"), ConcurrencyCheck]
    [Required]
    public string Category { get; set; } = "";

    [Column("qbitinstance"), ConcurrencyCheck]
    [Required]
    public string QbitInstance { get; set; } = "default";

    [Column("arrinstance"), ConcurrencyCheck]
    public string ArrInstance { get; set; } = "";

    [Column("allowedseeding")]
    public bool AllowedSeeding { get; set; }

    [Column("imported")]
    public bool Imported { get; set; }

    [Column("torrentaddedon"), ConcurrencyCheck]
    public long? TorrentAddedOn { get; set; }

    [Column("clientendpointbinding"), ConcurrencyCheck]
    public string? ClientEndpointBinding { get; set; }

    [Column("clientcategory"), ConcurrencyCheck]
    public string? ClientCategory { get; set; }

    [Column("arrserverbinding"), ConcurrencyCheck]
    public string? ArrServerBinding { get; set; }

    [Column("importsubmittedat")]
    public long? ImportSubmittedAt { get; set; }

    [Column("importscanpath"), ConcurrencyCheck]
    public string? ImportScanPath { get; set; }

    [Column("importscanatticks"), ConcurrencyCheck]
    public long? ImportScanAtTicks { get; set; }

    [Column("autodeletependingaddedon")]
    public long? AutoDeletePendingAddedOn { get; set; }

    [Column("allowedstalled")]
    public bool AllowedStalled { get; set; }

    [Column("freespacepaused")]
    public bool FreeSpacePaused { get; set; }
}
