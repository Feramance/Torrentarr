#!/usr/bin/env python3
"""Generate conservative exact-release display profiles from official Arr git repositories.

Usage: generate-arr-rejection-versions.py /path/to/arr-repos
The directory must contain Sonarr.git, Radarr.git, Lidarr.git and Readarr.git (bare
clones with release tags, or ordinary clones renamed accordingly). A partial clone
may fetch missing source blobs as needed. Only known runtime rule IDs with a literal
or template proved in a rejection/queue-warning call (including one verified
composed message) are displayed.
"""
import collections
import json
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
CONFIG = ROOT / "src/Torrentarr.Core/Configuration"
RULES = (CONFIG / "ArrBlocklistRules.cs").read_text()
DEST = CONFIG / "ArrBlocklistVersions.generated.json"
APPS = {"Sonarr": "EpisodeImport", "Radarr": "MovieImport", "Lidarr": "TrackImport", "Readarr": "BookImport"}
KINDS = {k: re.findall(r'"([^"\n]+)"', v) for k, v in re.findall(r'private static readonly string\[\] (\w+) = \[(.*?)\];', RULES)}
LITERAL = re.compile(r'//[^\n]*|/\*[\s\S]*?\*/|"(?:\\.|[^"\\])*"')
# Require a rejection or warning call as the immediate surrounding expression, not a log string.
CALL = re.compile(r'(?:\.Reject|new (?:ImportRejection|Rejection|ImportResult|TrackedDownloadStatusMessage)|trackedDownload\.Warn|(?:Unknown\w+|Rejection)Result)\(\s*(?:(?:\w+\.)?\w+\s*,\s*)*(?:string\.Format\(\s*)?[$@]*\s*$')


def shape(message):
    return re.sub(r'\{[^{}]+\}', '{}', message)


def candidates(app):
    """Return normalized shape -> (ID, label, precedence) from the runtime catalogue."""
    result = collections.defaultdict(list)
    arr = app.lower()
    for match in re.finditer(r'^\s*(Exact|Template)\("([^"\n]+)", "((?:\\.|[^"\\])*)", ([^\r\n]+?)\),$', RULES, re.M):
        _, id_, label, kinds = match.groups()
        kind_expression = re.match(r"(\[[^\]]+\]|\w+)(.*)", kinds)
        if not kind_expression:
            raise ValueError(f"Unsupported rule declaration: {id_}")
        kinds, tail = kind_expression.groups()
        extras = re.findall(r'"((?:\\.|[^"\\])*)"', tail)
        if arr not in KINDS.get(kinds, re.findall(r'"([^"]+)"', kinds)):
            continue
        for priority, wording in enumerate([label, *extras]):
            if wording:
                result[shape(wording)].append(("arr-rule:" + id_, wording, priority))
    if arr in ("sonarr", "radarr"):
        media = "episode" if arr == "sonarr" else "movie"
        prefix = f"Not a Custom Format upgrade for existing {media} file(s)."
        wordings = [
            prefix + " New: [{formats}] ({score}) do not improve on Existing: [{formats}] ({score})",
            prefix + " AfterRename: [{formats}] ({score}) do not improve on Existing: [{formats}] ({score}) even though BeforeRename: [{formats}] ({score}) did.",
            prefix,
            prefix[:-1],
            prefix[:-1].replace("Custom Format", "custom format"),
            f"Not a preferred word upgrade for existing {media} file(s)",
        ]
        for priority, wording in enumerate(wordings):
            result[shape(wording)].append(("arr-rule:custom-format-upgrade", wording, priority))
    return result


def generate(repo, app, import_path):
    def git(*args):
        return subprocess.check_output(["git", f"--git-dir={repo}", *args], text=True)

    profiles = {}
    trees = {}
    objects = set()
    source_paths = ["src/NzbDrone.Core/MediaFiles", "src/NzbDrone.Core/Download"]
    if app == "Sonarr":
        source_paths.append("src/NzbDrone.Core/Parser/Model/AmbiguousSeriesExtensions.cs")
    for tag in git("tag").splitlines():
        if not re.fullmatch(r"v?\d+\.\d+\.\d+\.\d+", tag):
            continue
        version = tag.removeprefix("v")
        if app in ("Sonarr", "Radarr") and int(version.split(".")[0]) < 3:
            continue
        paths = git("ls-tree", "-r", tag, "--", *source_paths).splitlines()
        blobs = {line.split("\t", 1)[1]: line.split()[2] for line in paths if line.endswith(".cs")}
        # Fork histories contain other Arrs' tags; a family-specific import path verifies identity.
        if not any(f"/{import_path}/" in path for path in blobs):
            continue
        commit = git("rev-parse", f"{tag}^{{commit}}").strip()
        if version in trees and trees[version][0] != commit:
            raise ValueError(f"Ambiguous {app} release tag for {version}")
        trees[version] = (commit, set(blobs.values()))
        objects.update(blobs.values())

    # One verified shape set per unique source blob, shared by every tag containing that blob.
    candidates_ = candidates(app)
    matches = {}
    with subprocess.Popen(["git", f"--git-dir={repo}", "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        for oid in sorted(objects):
            proc.stdin.write((oid + "\n").encode())
            proc.stdin.flush()
            head = proc.stdout.readline().split()
            if len(head) != 3 or head[1] != b"blob":
                raise ValueError(f"Missing source: {oid}")
            text = proc.stdout.read(int(head[2])).decode("utf-8-sig", errors="replace")
            proc.stdout.read(1)
            valid = set()
            # Known interpolated extension lists render a comma-separated value in one placeholder;
            # flatten only these exact source expressions so their nested quotes do not split the literal.
            literal_text = re.sub(r'\{string\.Join\(", ", (dangerousExtensions|executableExtensions|rejectedExtensions)\)\}', r'{\1}', text)
            for literal in LITERAL.finditer(literal_text):
                if not literal[0].startswith('"'):
                    continue
                applicable = candidates_.get(shape(literal[0][1:-1]))
                if applicable and CALL.search(literal_text[max(0, literal.start() - 300):literal.start()]):
                    valid.update(applicable)
            for conditional in re.finditer(r'trackedDownload\.Warn\(trackedDownload\.DownloadItem\.IsEncrypted \? "([^"]+)" : "([^"]+)"\);', text):
                for wording in conditional.groups():
                    valid.update(candidates_.get(wording, ()))
            if app == "Sonarr":
                # This known warning is composed from an exact format and an exact helper return value.
                # Keep the two pieces separate until both are proved in the same release tree.
                if 'return $"Matches multiple series: {string.Join(", ", series.Select(s => s.Title))}";' in text:
                    valid.add(("helper:ambiguous-series", "", 0))
                if re.search(r'trackedDownload\.Warn\("Unable to import automatically\. \{0\}", [^;]+\.ToAmbiguousSeriesMessage\(\)\);', text):
                    valid.add(("call:ambiguous-series", "", 0))
            matches[oid] = valid
        proc.stdin.close()
        if proc.wait():
            raise RuntimeError(f"Unable to read {app} sources")

    for version, (commit, blobs) in sorted(trees.items(), key=lambda entry: tuple(map(int, entry[0].split(".")))):
        valid = {}
        observed = set().union(*(matches[oid] for oid in blobs))
        if ("helper:ambiguous-series", "", 0) in observed and ("call:ambiguous-series", "", 0) in observed:
            observed.add(("arr-rule:ambiguous-series-import", "Unable to import automatically. Matches multiple series: {series}", 0))
        for id_, label, priority in observed:
            if not id_.startswith("arr-rule:"):
                continue
            if id_ not in valid or (priority, label) < valid[id_]:
                valid[id_] = (priority, label)
        entries = tuple(sorted((id_, choice[1]) for id_, choice in valid.items()))
        if entries:
            profile = profiles.setdefault(entries, {"versions": {}, "options": dict(entries)})
            profile["versions"][version] = commit
    print(f"{app}: {sum(len(p['versions']) for p in profiles.values())} release versions, {len(profiles)} distinct profiles")
    return list(profiles.values())


if __name__ == "__main__":
    directory = pathlib.Path(sys.argv[1])
    data = {app.lower(): generate(directory / f"{app}.git", app, path) for app, path in APPS.items()}
    # Compact profiles share wording across versions; explicit commit hashes pin provenance.
    DEST.write_text(json.dumps(data, sort_keys=True, indent=2) + "\n")
