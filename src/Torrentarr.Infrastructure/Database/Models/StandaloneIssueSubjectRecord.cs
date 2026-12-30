using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_issue_subject_cache")]
internal sealed class StandaloneIssueSubjectRecord
{
    public string Client { get; set; } = "";
    public string Hash { get; set; } = "";
    public string Session { get; set; } = "";
    public string ConnectionToken { get; set; } = "";
    public long Revision { get; set; }
    public long ExpiresUtcTicks { get; set; }
    public string? Name { get; set; }
    public string? Category { get; set; }
    public bool Found { get; set; }
}
