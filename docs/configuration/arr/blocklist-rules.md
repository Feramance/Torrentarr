# Arr rejection rules

In **Config → Arr instance → General → Arr Error Codes To Blocklist**, search the checkbox dropdown for the rejection messages verified for the connected Arr version that should initiate the existing blocklist and safe torrent-cleanup workflow. Each Sonarr, Radarr, Lidarr and Readarr instance has its own selection. Nothing is selected by default.

This is an opt-in list, not an instruction to delete every failed import. Even selected rules remain subject to current queue evidence, import state, torrent identity, HnR obligations, configured retirement/cleanup settings and filesystem protection. Only the matching rule is enabled; `Sample` does not mean “Unable to determine if file is a sample”, for example.

TOML uses stable IDs rather than relying on one version's exact English display text:

```toml
[Sonarr-TV]
ArrBlocklistSelectionsVersion = 1
ArrErrorCodesToBlocklist = [
  "arr-rule:custom-format-upgrade",
  "arr-rule:sample",
  "arr-rule:invalid-episode"
]
```

The format marker is written automatically by Torrentarr when migrating or saving a list. A markerless list is treated as legacy literal strings, even if a string equals a new rule ID. In the new format, `arr-exact:arr-rule:sample` explicitly selects the literal message `arr-rule:sample`; use one `arr-exact:` prefix to escape a literal beginning with either reserved prefix. These settings are optional; an empty or omitted list stays disabled. Treat storage, permissions, unpacking, mapping and temporary dependency errors carefully: a matching message does not establish that the payload is bad.

* Known historical exact entries migrate to the corresponding ID. Sonarr and Radarr quality, quality-revision and preferred-word/custom-format selections migrate to the equivalent rule for the configured Arr family, including copied defaults and previously persisted legacy IDs. Sonarr’s full-season rejection also consolidates its old and new wording. Both verified historical and current quality message forms are supported, even when a queued message predates an upgrade or the Arr is downgraded. No version probe is required to match the actual message.
* Existing user-specific or dynamic full strings are preserved verbatim. Their matching is ordinal and case-sensitive. A specific message does not automatically broaden into a template. If a stored selection cannot be presented as a verified choice for the current version, the dropdown reports an unavailable selection count without showing its wording. Those selections remain configured when editing other choices, and can be explicitly cleared when a verified catalogue is available.
* Administrators can still configure an exact string through TOML or the API for upstream wording not yet present in the catalogue. It is not automatically enabled for another instance.
* Template choices represent a complete known upstream shape, with placeholders for paths, dates, scores and names. Distinct decisions remain separate; only verified equivalents are combined. Lidarr and Readarr upgrade decisions include different conditions, so unrelated preferred-word or sample strings are not automatically translated. Prefix any explicitly literal selection with `arr-exact:` to opt out of equivalence migration.
* Newly added catalogue entries are unchecked. An unknown runtime exception is not a wildcard; its exact message can be configured explicitly. The catalogue covers the verified import rejection/queue warning sources, not every possible exception, localized string, or future upstream release.

## Upstream catalogue provenance

The stable rule IDs and matching templates are shared by configuration and runtime matching. The WebUI probes the configured Arr instance for its installed version when editing an instance and refreshes that status while the editor is open. It only presents source-verified wording for that exact application version; an unreachable, unidentified or unverified version shows no rejection choices. Changing a connection cannot reuse the previous instance’s labels. Existing selections are not discarded while a version is unavailable.

The APIs do not expose a complete dataset of rejection messages: item-level import rejection reasons are strings, not a catalogue. Torrentarr therefore embeds a catalogue generated from official source tags, including verified Sonarr v3–v5 and Radarr v3–v7 releases, plus Lidarr and Readarr. The generated `ArrBlocklistVersions.generated.json` records exact versions, source commit SHAs and known rule wording; `scripts/generate-arr-rejection-versions.py` regenerates it from bare upstream repositories named `Sonarr.git`, `Radarr.git`, `Lidarr.git` and `Readarr.git` in the supplied directory. The runtime never downloads upstream sources. New or untagged builds are not assumed to retain previous wording. The current profiles include 539 tagged releases and the UI rechecks the version every 30 seconds while editing, with choices hidden during a refresh. The official v3 status compatibility was verified against disposable Sonarr 3.0.10.1567 and Radarr 3.2.2.5080 installations. Older Radarr omits the application name from status, so Torrentarr confirms its identity using the version’s exact movie lookup without requesting the library.

The catalogue includes these upstream revisions and their import specifications, import decision engines, approved-import handlers, completed-download services and tracked-download services:

- [Sonarr develop, f8e9c8e](https://github.com/Sonarr/Sonarr/tree/f8e9c8e6c363f4d8a225332f772afcff858f1109/src/NzbDrone.Core/MediaFiles/EpisodeImport); older [3.0.10.1567](https://github.com/Sonarr/Sonarr/tree/3.0.10.1567/src/NzbDrone.Core/MediaFiles/EpisodeImport) literal quality/language variants, [v4.0.20.3014](https://github.com/Sonarr/Sonarr/blob/v4.0.20.3014/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/UpgradeSpecification.cs) and [v5.0.0.3190](https://github.com/Sonarr/Sonarr/blob/v5.0.0.3190/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/UpgradeSpecification.cs) score templates.
- [Radarr 3.2.2.5080](https://github.com/Radarr/Radarr/blob/v3.2.2.5080/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/UpgradeSpecification.cs) and [4.0.5.5981](https://github.com/Radarr/Radarr/blob/v4.0.5.5981/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/UpgradeSpecification.cs) historical literal quality rejection; [Radarr 7.1.2.11103](https://github.com/Radarr/Radarr/blob/v7.1.2.11103/src/NzbDrone.Core/MediaFiles/MovieImport/Specifications/UpgradeSpecification.cs) and [Radarr develop, 99c855c](https://github.com/Radarr/Radarr/tree/99c855c3b86fa534fce33d0357fd76f5622a09c7/src/NzbDrone.Core/MediaFiles/MovieImport).
- [Lidarr 3.1.6.5079](https://github.com/Lidarr/Lidarr/blob/v3.1.6.5079/src/NzbDrone.Core/MediaFiles/TrackImport/Specifications/UpgradeSpecification.cs) and [Lidarr develop, f602526](https://github.com/Lidarr/Lidarr/tree/f6025269321d67784e22215ec97e108a37d8099c/src/NzbDrone.Core/MediaFiles/TrackImport).
- [Readarr develop, 0b79d30](https://github.com/Readarr/Readarr/tree/0b79d3000d4e5f8425f499970b0190e2c421fceb/src/NzbDrone.Core/MediaFiles/BookImport).

Older literal preferred-word and quality messages also retain compatibility with existing qBitrr/Torrentarr configuration. Historical title-mismatch, series-ID and local-path warnings use the same stable IDs as the equivalent newer wording, verified in [Sonarr v3 completed-download source](https://github.com/Sonarr/Sonarr/blob/3.0.10.1567/src/NzbDrone.Core/Download/CompletedDownloadService.cs) and [Radarr v3 completed-download source](https://github.com/Radarr/Radarr/blob/v3.2.2.5080/src/NzbDrone.Core/Download/CompletedDownloadService.cs). Sonarr’s composed ambiguous-series warning is shown only when its warning call and formatter are both present in the exact release source. New upstream shapes must be added explicitly; never turn unrecognised text into an implicit deletion rule.

The full-season diagnostic wording was verified in [Sonarr 3](https://github.com/Sonarr/Sonarr/blob/3.0.10.1567/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/FullSeasonSpecification.cs) and [Sonarr 5](https://github.com/Sonarr/Sonarr/blob/v5.0.0.3190/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/FullSeasonSpecification.cs).
