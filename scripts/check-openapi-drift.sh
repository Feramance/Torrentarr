#!/usr/bin/env bash
set -euo pipefail

QBITRR_REF="${QBITRR_OPENAPI_REF:-v5.14.6-1}"
TORRENTARR_SPEC="${1:-docs/assets/openapi.json}"
TMP_QBITRR="$(mktemp)"
trap 'rm -f "$TMP_QBITRR"' EXIT

if ! curl --retry 3 --connect-timeout 15 --max-time 120 -fsSL "https://raw.githubusercontent.com/Feramance/qBitrr/${QBITRR_REF}/qBitrr/openapi.json" -o "$TMP_QBITRR"; then
    echo "Unable to download qBitrr OpenAPI specification" >&2
    exit 2
fi
python3 scripts/check-openapi-drift.py "$TORRENTARR_SPEC" "$TMP_QBITRR"
