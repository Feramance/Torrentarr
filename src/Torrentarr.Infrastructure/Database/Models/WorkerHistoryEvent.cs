using System.ComponentModel.DataAnnotations.Schema;

namespace Torrentarr.Infrastructure.Database.Models;

[Table("torrentarr_worker_history")]
public sealed class WorkerHistoryEvent
{
    [NotMapped]
    public string LogStream => Source == "host" ? "all" : "worker-" + Torrentarr.Infrastructure.Logging.ServiceLogSink.SafeName(Instance);
    public string RunId { get; set; } = "";
    public long Id { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Instance { get; set; } = "";
    // Keep the original instance and log stream; a same-endpoint rename moves only reconciliation.
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string? ReconciliationInstance { get; set; }
    public string Loop { get; set; } = "";
    public string Type { get; set; } = "";
    public string Source { get; set; } = "worker";
    public string SubjectType { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string Details { get; set; } = "{}";
    public string ClientInstance { get; set; } = "";
    public string Server { get; set; } = "";
    // Older history has no verified Arr-family identity; keep it readable without reconciling it.
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string? ArrType { get; set; }
    public int? CommandId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string? SubmissionId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string? CommandName { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public long? NativeQueuedAt { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public long? TorrentAddedOn { get; set; }
    [System.Text.Json.Serialization.JsonIgnore, Newtonsoft.Json.JsonIgnore]
    public string? ClientEndpointBinding { get; set; }
    public long? SubmittedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
