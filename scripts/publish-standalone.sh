#!/usr/bin/env bash
set -euo pipefail

rid=${1:?runtime identifier required}
output=${2:?output directory required}
release_build=${3:-false}
mkdir -p "$output"
for project in Host Workers; do
    component="$output/$project"
    dotnet publish "src/Torrentarr.$project/Torrentarr.$project.csproj" \
        -c Release -r "$rid" --self-contained true \
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:TorrentarrReleaseBuild="$release_build" -p:DebugType=embedded \
        -p:DebugSymbols=false -p:CopyOutputSymbolsToPublishDirectory=false \
        -p:IsTransformWebConfigDisabled=true -p:StaticWebAssetsEnabled=false \
        -o "$component"
    suffix=""
    [[ "$rid" != win-* ]] || suffix=.exe
    binary="Torrentarr.$project$suffix"
    test -f "$component/$binary"
    if [[ "$(find "$component" -mindepth 1 -maxdepth 1 | wc -l)" -ne 1 ]]; then
        echo "Expected exactly one published file for $project ($rid)" >&2
        find "$component" -mindepth 1 -maxdepth 1 -print >&2
        exit 1
    fi
    mv "$component/$binary" "$output/$binary"
    rmdir "$component"
done

if [[ "$rid" == linux-arm64 ]]; then
    test "$(uname -m)" = aarch64
    for binary in "$output/Torrentarr.Host" "$output/Torrentarr.Workers"; do
        LC_ALL=C readelf -h "$binary" | grep -Eq 'Machine:[[:space:]]+AArch64[[:space:]]*$'
    done
fi
