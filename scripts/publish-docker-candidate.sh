#!/usr/bin/env bash
set -euo pipefail

repository=${1:?image repository required}
candidate=${2:?candidate tag required}
input=${3:?image artifact directory required}

script_dir=$(cd "$(dirname "$0")" && pwd)
digest_of() {
    bash "$script_dir/docker-registry-digest.sh" "$1"
}

if existing=$(digest_of "$repository:$candidate"); then
    printf '%s\n' "$existing"
    exit 0
else
    status=$?
    [[ "$status" == 3 ]] || exit "$status"
fi

sources=()
for arch in amd64 arm64; do
    docker load -i "$input/image-$arch.tar.gz" >&2
    test "$(docker image inspect --format '{{.Os}}/{{.Architecture}}' torrentarr:permission-smoke)" = "linux/$arch"
    image="$repository:$candidate-$arch"
    docker tag torrentarr:permission-smoke "$image"
    for attempt in 1 2 3; do
        if output=$(docker push "$image" 2>&1); then
            printf '%s\n' "$output" >&2
            break
        else
            status=$?
        fi
        printf '%s\n' "$output" >&2
        # Retry only the registry's transient blob error, against the same tested image tag.
        if [[ "${output##*$'\n'}" != "unknown blob" || "$attempt" == 3 ]]; then
            exit "$status"
        fi
        sleep "$((attempt * 5))"
    done
    digest=$(digest_of "$image")
    [[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
    sources+=("$repository@$digest")
done
docker buildx imagetools create --tag "$repository:$candidate" "${sources[@]}" >&2
digest=$(digest_of "$repository:$candidate")
[[ "$digest" =~ ^sha256:[a-f0-9]{64}$ ]]
printf '%s\n' "$digest"
