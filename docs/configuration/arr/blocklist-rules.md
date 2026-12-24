# Arr rejection rules

In **Config → Arr instance → General → Arr Error Codes To Blocklist**, search the checkbox dropdown for the rejection messages that should initiate the existing blocklist and safe torrent-cleanup workflow. Each Sonarr, Radarr, Lidarr and Readarr instance has its own selection. Nothing is selected by default.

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

* Known historical exact entries migrate to the corresponding literal ID. Previously supported Sonarr/Radarr preferred-word and custom-format aliases keep their existing standard score-comparison matching behavior.
* Existing user-specific or dynamic full strings are preserved verbatim as **Legacy exact** choices. Their matching is ordinal and case-sensitive. A specific message does not automatically broaden into a template. It can be unchecked in the dropdown.
* Administrators can still configure an exact string through TOML or the API for upstream wording not yet present in the catalogue. It is not automatically enabled for another instance.
* Template choices represent a complete known upstream shape, with placeholders for paths, dates, scores and names. The supported old and new wording is kept side by side where migration cannot safely broaden literal behavior.
* Newly added catalogue entries are unchecked. An unknown runtime exception is not a wildcard; its exact message can be configured explicitly. The catalogue covers the verified import rejection/queue warning sources, not every possible exception, localized string, or future upstream release.

## Upstream catalogue provenance

The catalogue is shared by configuration schema, WebUI and runtime matching. It is derived from these upstream revisions and their import specifications, import decision engines, approved-import handlers, completed-download services and tracked-download services:

- [Sonarr develop, f8e9c8e](https://github.com/Sonarr/Sonarr/tree/f8e9c8e6c363f4d8a225332f772afcff858f1109/src/NzbDrone.Core/MediaFiles/EpisodeImport); older [3.0.10.1567](https://github.com/Sonarr/Sonarr/tree/3.0.10.1567/src/NzbDrone.Core/MediaFiles/EpisodeImport) literal quality/language variants, [v4.0.20.3014](https://github.com/Sonarr/Sonarr/blob/v4.0.20.3014/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/UpgradeSpecification.cs) and [v5.0.0.3190](https://github.com/Sonarr/Sonarr/blob/v5.0.0.3190/src/NzbDrone.Core/MediaFiles/EpisodeImport/Specifications/UpgradeSpecification.cs) score templates.
- [Radarr develop, 99c855c](https://github.com/Radarr/Radarr/tree/99c855c3b86fa534fce33d0357fd76f5622a09c7/src/NzbDrone.Core/MediaFiles/MovieImport).
- [Lidarr develop, f602526](https://github.com/Lidarr/Lidarr/tree/f6025269321d67784e22215ec97e108a37d8099c/src/NzbDrone.Core/MediaFiles/TrackImport).
- [Readarr develop, 0b79d30](https://github.com/Readarr/Readarr/tree/0b79d3000d4e5f8425f499970b0190e2c421fceb/src/NzbDrone.Core/MediaFiles/BookImport).

Older literal preferred-word and quality messages also retain compatibility with existing qBitrr/Torrentarr configuration. New upstream shapes must be added explicitly; never turn unrecognised text into an implicit deletion rule.
