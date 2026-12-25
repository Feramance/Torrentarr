#!/usr/bin/env bash
set -euo pipefail

number=${1:?pull request number required}
expected=${2:?expected head SHA required}
# Fine-grained PATs do not expose Checks access.
export GH_TOKEN="${CHECKS_TOKEN:-${GH_TOKEN:?GitHub token required}}"
meta=$(gh pr view "$number" --repo "$GITHUB_REPOSITORY" --json headRefOid,baseRefName,state,isDraft,statusCheckRollup)
jq -e --arg sha "$expected" '
    .headRefOid == $sha and .baseRefName == "master" and .state == "OPEN" and .isDraft == false
    and (["CI gate", "automation/classification"] | all(.[]; . as $required |
        ($checks // []) | map(select(.name == $required)) | last | .status == "COMPLETED" and .conclusion == "SUCCESS"))
' --argjson checks "$(jq '.statusCheckRollup' <<< "$meta")" <<< "$meta" >/dev/null
GITHUB_TOKEN="$GH_TOKEN" python3 .github/scripts/classify_work_item.py verify-pr --number "$number"
