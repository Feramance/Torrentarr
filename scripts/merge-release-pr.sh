#!/usr/bin/env bash
set -euo pipefail

kind=${1:?version or changelog}
version=${2:?new version required}
source_sha=${3:?source SHA required}
[[ "$kind" == version || "$kind" == changelog ]]
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+-[0-9]+$ ]]
[[ "$source_sha" =~ ^[a-f0-9]{40}$ ]]
branch="automation/release-$GITHUB_RUN_ID-$kind"
subject="chore(release): $kind v$version"
repo=$GITHUB_REPOSITORY
if [[ "$kind" == version ]]; then
    git add .bumpversion.cfg Directory.Build.props Dockerfile docs/index.md src/Torrentarr.Core/Configuration/ConfigurationLoader.cs config.example.toml docs/configuration/config-file.md docs/configuration/maintenance-controls.md webui/src/config/configFields.generated.ts
    expected_tree=$(git write-tree)
else
    git add CHANGELOG.md
fi

pr=$(gh pr list --repo "$repo" --head "$branch" --base master --state all --json number --jq '.[0].number // empty')
if [[ -z "$pr" ]]; then
    if [[ "$kind" == changelog ]] && git diff --cached --quiet -- CHANGELOG.md; then
        echo "value=$source_sha" >> "$GITHUB_OUTPUT"
        exit 0
    fi
    git config user.name "$GITHUB_ACTOR"
    git config user.email "$GITHUB_ACTOR@users.noreply.github.com"
    git checkout -b "$branch"
    git commit -m "$subject"
    if [[ "$kind" == changelog ]]; then
        git fetch origin master
        git rebase origin/master
    fi
    if git ls-remote --exit-code origin "refs/heads/$branch" >/dev/null; then
        # A previous attempt may have pushed the branch but failed to open its PR.
        git fetch origin "$branch"
        test "$(git rev-parse FETCH_HEAD^{tree})" = "$(git rev-parse HEAD^{tree})"
    else
        status=$?
        [[ "$status" == 2 ]] || exit "$status"
        git push origin "$branch"
    fi
    url=$(gh pr create --repo "$repo" --head "$branch" --base master --title "$subject" --body "Release request $GITHUB_RUN_ID; source $source_sha; version $version.")
    pr="${url##*/}"
fi

state=$(gh pr view "$pr" --repo "$repo" --json state --jq .state)
if [[ "$state" == OPEN ]]; then
    expected=$(gh pr view "$pr" --repo "$repo" --json headRefOid --jq .headRefOid)
    git fetch origin "$branch"
    test "$(git rev-parse FETCH_HEAD)" = "$expected"
    if [[ "$kind" == version ]]; then
        test "$(git rev-parse FETCH_HEAD^{tree})" = "$expected_tree"
        test "$(git rev-parse FETCH_HEAD^)" = "$source_sha"
    else
        git fetch origin master
        test "$(git diff --name-only origin/master...$expected)" = "CHANGELOG.md"
        if ! git merge-base --is-ancestor origin/master "$expected"; then
            # Reuse the existing generated PR and advance it with a normal merge.
            git config user.name "$GITHUB_ACTOR"
            git config user.email "$GITHUB_ACTOR@users.noreply.github.com"
            git reset --hard HEAD
            git checkout --detach "$expected"
            git merge --no-edit origin/master
            git push origin "HEAD:refs/heads/$branch"
            expected=$(git rev-parse HEAD)
        fi
    fi
    gh workflow run classify-prs.yml --repo "$repo" --ref master -f "pr_number=$pr"
    merged=false
    for attempt in $(seq 1 "${RELEASE_PR_WAIT_ATTEMPTS:-180}"); do
        if [[ "$kind" == version ]]; then
            current=$(gh api "repos/$repo/git/ref/heads/master" --jq .object.sha)
            test "$current" = "$source_sha" || { echo "Master advanced during version preparation" >&2; exit 1; }
        fi
        if bash scripts/pr-ci-ready.sh "$pr" "$expected"; then
            if gh pr merge "$pr" --repo "$repo" --squash --delete-branch --match-head-commit "$expected" --subject "$subject"; then
                merged=true
                break
            fi
        fi
        echo "Waiting for full CI and classification on #$pr" >&2
        sleep "${RELEASE_PR_WAIT_SECONDS:-30}"
    done
    [[ "$merged" == true ]] || { echo "Timed out waiting for release PR #$pr" >&2; exit 1; }
elif [[ "$state" != MERGED ]]; then
    echo "Release PR #$pr is $state; reopen it or explicitly resolve the incomplete release." >&2
    exit 1
fi

hash=$(gh pr view "$pr" --repo "$repo" --json mergeCommit --jq .mergeCommit.oid)
[[ "$hash" =~ ^[a-f0-9]{40}$ ]]
git fetch origin master
if [[ "$kind" == version ]]; then
    test "$(git rev-parse "$hash^")" = "$source_sha"
    test "$(git rev-parse "$hash^{tree}")" = "$expected_tree"
    test "$(git show "$hash:.bumpversion.cfg" | sed -n 's/^current_version = //p')" = "$version"
fi
echo "value=$hash" >> "$GITHUB_OUTPUT"
