using Newtonsoft.Json;

namespace Torrentarr.Core.Configuration;

public sealed record ConfigurationSnapshot(
    [property: JsonProperty(Order = -3)] long Revision,
    TorrentarrConfig Config,
    Dictionary<string, string>? Renames = null,
    List<ConfigurationRename>? RenameHistory = null,
    [property: JsonProperty(Order = -2)] Dictionary<string, ConfigurationComponentRevision>? Components = null);

public sealed record ConfigurationRename(long Revision, string From, string To);
