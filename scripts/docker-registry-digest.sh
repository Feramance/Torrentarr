#!/usr/bin/env bash
set -euo pipefail

reference=${1:?image reference required}
if output=$(docker buildx imagetools inspect "$reference" 2>&1); then
    digest=$(awk '/^Digest:/ && !printed {print $2; printed=1}' <<< "$output")
    [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
    printf '%s\n' "$digest"
elif grep -Eqi 'manifest unknown|manifest_unknown|not found|404' <<< "$output"; then
    exit 3
else
    printf '%s\n' "$output" >&2
    exit 1
fi
