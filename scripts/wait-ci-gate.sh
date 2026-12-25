#!/usr/bin/env bash
set -euo pipefail

sha=${1:?source SHA required}
[[ "$sha" =~ ^[a-f0-9]{40}$ ]]
repo=${GITHUB_REPOSITORY:?repository required}
attempts=${CI_WAIT_ATTEMPTS:-120}
dispatched=false

for ((attempt=0; attempt<attempts; attempt++)); do
    current=$(gh api "repos/$repo/git/ref/heads/master" --jq .object.sha)
    if [[ "$current" != "$sha" ]]; then
        echo "Master moved since release request ($sha); request a release for the new revision." >&2
        exit 1
    fi
    runs=$(gh run list --repo "$repo" --workflow build.yml --branch master --commit "$sha" --limit 100 --json databaseId,headSha,headBranch,event,status,conclusion)
    run=$(jq -r --arg sha "$sha" '[.[] | select(.headSha == $sha and .headBranch == "master" and (.event == "push" or .event == "schedule" or .event == "workflow_dispatch"))] | max_by(.databaseId) // empty | .databaseId' <<< "$runs")
    if [[ -z "$run" ]]; then
        if [[ "$dispatched" == false ]]; then
            gh workflow run build.yml --repo "$repo" --ref master -f validate_only=true
            dispatched=true
        fi
    else
        jobs=$(gh run view "$run" --repo "$repo" --json jobs)
        gate=$(jq -r '[.jobs[] | select(.name == "CI gate")] | last // {} | .conclusion // ""' <<< "$jobs")
        case "$gate" in
            success) echo "CI gate passed for $sha (run $run)"; exit 0 ;;
            failure|cancelled|skipped|timed_out|action_required|neutral|startup_failure)
                echo "CI gate concluded $gate for $sha (run $run)" >&2; exit 1 ;;
        esac
        conclusion=$(jq -r --argjson id "$run" '.[] | select(.databaseId == $id) | .conclusion // ""' <<< "$runs")
        if [[ -n "$conclusion" ]]; then
            echo "CI run $run completed without a successful gate ($conclusion)" >&2
            exit 1
        fi
    fi
    sleep "${CI_WAIT_SECONDS:-30}"
done
echo "Timed out waiting for CI gate for $sha" >&2
exit 1
