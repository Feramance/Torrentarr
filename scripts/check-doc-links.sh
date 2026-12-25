#!/usr/bin/env bash
set -euo pipefail

mode=${1:?internal or external required}
[[ "$mode" == internal || "$mode" == external ]]
site_path=${DOCS_SITE_PATH:-Torrentarr}
[[ "$site_path" =~ ^[A-Za-z0-9._-]+$ && "$site_path" != . && "$site_path" != .. ]]
root=$(mktemp -d)
ln -s "$PWD/site" "$root/$site_path"
python -m http.server 8765 --bind 127.0.0.1 --directory "$root" > "$root/server.log" 2>&1 &
server=$!
trap 'kill "$server" 2>/dev/null || true; rm -rf "$root"' EXIT
preview="http://127.0.0.1:8765/$site_path/"
if ! curl --fail --silent --retry 5 --retry-connrefused "$preview" -o /dev/null; then
    echo "Local documentation server did not start." >&2
    cat "$root/server.log" >&2
    exit 1
fi

args=(--no-status)
urls=("$preview" "${preview}sitemap.xml")
# Seed every generated page, including pages outside the navigation tree.
while IFS= read -r -d '' page; do
    relative=${page#site/}
    relative=${relative%index.html}
    urls+=("$preview$relative")
done < <(find site -type f -name '*.html' -print0)
if [[ "$mode" == external ]]; then
    # Example endpoints and source/edit navigation cannot be reached in PR CI.
    args+=(--check-extern --timeout=10
        --ignore-url='^https?://localhost(?::[0-9]+)?(?:/|$)'
        --ignore-url='^https?://127\.0\.0\.1(?::(?!8765(?:/|$))[0-9]+)?(?:/|$)'
        --ignore-url='^https?://(?:[^/]+\.)?example\.(?:com|net|org)(?::[0-9]+)?(?:/|$)'
        --ignore-url='^https://github\.com/Feramance/Torrentarr/(?:edit|raw)/master/docs/'
        --ignore-url='^https://api\.github\.com(?:/|$)'
        --ignore-url='^https://patreon\.com(?:/|$)'
        --ignore-url='^https://www\.paypal\.me(?:/|$)')
fi
linkchecker "${args[@]}" "${urls[@]}"
