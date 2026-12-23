#!/usr/bin/env bash
set -euo pipefail

repo_dir="$PWD"
base="$(git rev-parse HEAD)"
upstream="$(git rev-parse "$UPSTREAM_REF^{commit}")"
if git merge-base --is-ancestor "$upstream" "$base"; then
    echo "$FORK_BRANCH already contains $UPSTREAM_NAME."
    exit 0
fi

# These paths carry the fork's CI, maintenance scripts and Dependabot configuration.
protected_paths=(.github/workflows .github/actions .github/scripts .github/dependabot.yml)
branch_prefix="upstream-conflict/$FORK_BRANCH/"
branch="$branch_prefix${upstream:0:12}-${base:0:12}"
tmp="$(mktemp -d)"
probe="$tmp/probe"
candidate="$tmp/candidate"
cleanup() {
    cd "$repo_dir"
    git worktree remove --force "$tmp/refresh" >/dev/null 2>&1 || true
    git worktree remove --force "$probe" >/dev/null 2>&1 || true
    git worktree remove --force "$candidate" >/dev/null 2>&1 || true
    rm -rf "$tmp"
}
trap cleanup EXIT

# A reviewed PR may contain maintainer resolutions or generated lockfile commits.
# Never replace those commits: merge the new upstream tip into a detached worktree
# and publish only a clean, history-preserving update.
refresh_reviewed_pr() {
    local old="$1" pr="$2" branch="$3" refresh marker previous path
    shift 3
    if git merge-base --is-ancestor "$upstream" "$old"; then
        echo "Existing PR #$pr already contains $upstream."
        return 0
    fi
    refresh="$tmp/refresh"
    git worktree add -q --detach "$refresh" "$old"
    if ! git -C "$refresh" -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" merge --no-edit --no-commit --no-ff "$upstream"; then
        git -C "$refresh" rev-parse --verify -q MERGE_HEAD >/dev/null || return 1
    fi
    # Preserve the reviewed branch's exact fork-owned paths, not upstream CI.
    for path in "$@"; do
        git -C "$refresh" rm -r -q -f --ignore-unmatch -- "$path"
        if git cat-file -e "$old:$path" 2>/dev/null; then
            git -C "$refresh" checkout "$old" -- "$path"
        fi
    done
    if [[ -n "$(git -C "$refresh" diff --name-only --diff-filter=U)" ]]; then
        git -C "$refresh" merge --abort
        marker="Upstream $upstream could not be merged into the reviewed PR without new conflicts."
        previous="$(gh pr view "$pr" --repo "$GH_REPO" --json comments --jq '.comments[].body')"
        if [[ "$previous" != *"$marker"* ]]; then
            gh pr comment "$pr" --repo "$GH_REPO" --body "$marker Existing resolutions were preserved; the sync workflow checks again after this PR merges."
        fi
        echo "::notice::$marker"
        return 0
    fi
    git -C "$refresh" -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" commit -q -m "Merge newer upstream $upstream into reviewed sync PR"
    git -c http.https://github.com/.extraheader= -c credential.helper= \
        -c 'credential.helper=!gh auth git-credential' push origin "$(git -C "$refresh" rev-parse HEAD):refs/heads/$branch"
    gh pr comment "$pr" --repo "$GH_REPO" --body "Synced newer upstream $upstream into this PR without replacing existing resolution commits. Please review the updated diff and checks."
}

# A sync job can pass its in-progress merge after applying repository-specific fixes.
if git rev-parse --verify -q MERGE_HEAD >/dev/null; then
    test "$(git rev-parse MERGE_HEAD)" = "$upstream"
    git diff --name-only --diff-filter=U -z > "$tmp/unmerged"
else
    git worktree add --quiet --detach "$probe" "$base"
    git -C "$probe" -c user.name=github-actions -c user.email=github-actions@users.noreply.github.com \
        merge --no-commit --no-ff "$upstream" || {
            git -C "$probe" rev-parse --verify -q MERGE_HEAD >/dev/null || exit 1
        }
    git -C "$probe" diff --name-only --diff-filter=U -z > "$tmp/unmerged"
fi

conflicts=()
while IFS= read -r -d '' path; do
    case "$path" in
        .github/workflows|.github/workflows/*|.github/actions|.github/actions/*|.github/scripts|.github/scripts/*|.github/dependabot.yml)
            ;;
        *)
            conflicts+=("$path")
            ;;
    esac
done < "$tmp/unmerged"

# Keep one open PR per target branch. Update its existing head, not its identity.
existing="$(gh pr list --repo "$GH_REPO" --state open --base "$FORK_BRANCH" --limit 100 \
    --json headRefName,number | jq -r --arg prefix "$branch_prefix" \
    '[.[] | select(.headRefName | startswith($prefix))][0] // empty | [.number,.headRefName] | @tsv')"
pr=""
old=""
if [[ -n "$existing" ]]; then
    IFS=$'\t' read -r pr branch <<< "$existing"
    git fetch -q origin "refs/heads/$branch"
    old="$(git rev-parse FETCH_HEAD)"
    reviewed=false
    while IFS=$'\t' read -r email subject; do
        [[ -z "$email" ]] && continue
        if [[ "$email" != "41898282+github-actions[bot]@users.noreply.github.com" || "$subject" != "Preserve fork automation for $FORK_BRANCH" ]]; then
            reviewed=true
        fi
    done < <(git log --format='%ae%x09%s' "$old" --not "$upstream" "$base")
    if [[ "$reviewed" == true ]]; then
        refresh_reviewed_pr "$old" "$pr" "$branch" "${protected_paths[@]}"
        exit 0
    fi
else
    if (( ${#conflicts[@]} == 0 )); then
        echo "No upstream source conflicts against $FORK_BRANCH."
        exit 0
    fi
    # A previous attempt may have pushed the deterministic branch before creating the PR.
    remote="$(git ls-remote --heads origin "refs/heads/$branch")"
    if [[ -n "$remote" ]]; then
        git fetch -q origin "refs/heads/$branch"
        old="$(git rev-parse FETCH_HEAD)"
    fi
fi

# Check out upstream afresh. Switching an aborted merge in place can leave files
# dirty when the two branches use different Git attributes.
git worktree add --quiet --detach "$candidate" "$upstream"
cd "$candidate"
for path in "${protected_paths[@]}"; do
    git rm -r -q -f --ignore-unmatch -- "$path"
    if git cat-file -e "$base:$path" 2>/dev/null; then
        git checkout "$base" -- "$path"
    fi
done
if ! git diff --cached --quiet; then
    # Reuse the same commit after a partial failure so the branch push is retryable.
    timestamp="$(git show -s --format=%cI "$upstream")"
    GIT_AUTHOR_DATE="$timestamp" GIT_COMMITTER_DATE="$timestamp" \
        git -c user.name='github-actions[bot]' \
        -c user.email=41898282+github-actions[bot]@users.noreply.github.com \
        -c commit.gpgsign=false commit --quiet -m "Preserve fork automation for $FORK_BRANCH"
fi
git diff --exit-code "$base" HEAD -- "${protected_paths[@]}"
head="$(git rev-parse HEAD)"
if [[ -n "$old" && -z "$pr" && "$old" != "$head" ]]; then
    echo "::error::Existing deterministic branch differs; refusing to overwrite it."
    exit 1
fi
if [[ "$head" != "$old" ]]; then
    git -c http.https://github.com/.extraheader= -c credential.helper= \
        -c 'credential.helper=!gh auth git-credential' push \
        --force-with-lease="refs/heads/$branch:$old" origin "HEAD:refs/heads/$branch"
fi

{
    printf 'Review upstream %s (%s) into %s.\n\n' \
        "$UPSTREAM_NAME" "$upstream" "$FORK_BRANCH"
    printf 'Conflicting paths (shell-escaped):\n\n'
    for path in "${conflicts[@]}"; do
        printf '    %q\n' "$path"
    done
    printf '\nResolve the merge on this branch. Use a merge commit when merging the PR to retain upstream ancestry.\n'
} > "$tmp/pr.md"
if [[ -n "$pr" ]]; then
    gh pr edit "$pr" --repo "$GH_REPO" --body-file "$tmp/pr.md"
else
    gh pr create --repo "$GH_REPO" --base "$FORK_BRANCH" --head "$branch" \
        --title "Resolve upstream merge conflicts on $FORK_BRANCH" --body-file "$tmp/pr.md"
fi
