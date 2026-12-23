#!/usr/bin/env bash
set -euo pipefail

repository=${1:?image repository required}
digest=${2:?verified digest required}
mode=${3:?immutable or mutable required}
shift 3
[[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
[[ "$mode" == immutable || "$mode" == mutable ]]

script_dir=$(cd "$(dirname "$0")" && pwd)
for tag in "$@"; do
    target="$repository:$tag"
    if current=$(bash "$script_dir/docker-registry-digest.sh" "$target"); then
        :
    else
        status=$?
        [[ "$status" == 3 ]] || exit "$status"
        current=""
    fi
    if [[ "$current" == "$digest" ]]; then
        continue
    fi
    if [[ "$mode" == immutable && -n "$current" ]]; then
        echo "Version tag $target already points at another digest" >&2
        exit 1
    fi
    docker buildx imagetools create --tag "$target" "$repository@$digest"
    actual=$(bash "$script_dir/docker-registry-digest.sh" "$target")
    test "$actual" = "$digest"
done
