#!/usr/bin/env bash
# Check branch names against the branching rules.
# Usage: check-branch-name.sh <source-branch> [<target-branch>]
#   With no target, only the source name is validated.
#   Target develop: the source is a working branch, release/*, hotfix/* or main.
#   Target main: the source must be release/x.y.z or hotfix/x.y.z.
# Exit 0 = allowed, 1 = rejected.
set -euo pipefail

if [ "$#" -lt 1 ] || [ "$#" -gt 2 ]; then
  echo "usage: check-branch-name.sh <source-branch> [<target-branch>]" >&2
  exit 2
fi
source_branch=$1
target_branch=${2:-}

fail() {
  printf 'branch rejected (%s): %s\n' "$1" "$2" >&2
  exit 1
}

kebab='[a-z0-9]+(-[a-z0-9]+)*'
semver='[0-9]+\.[0-9]+\.[0-9]+'
is_release=false

case "$source_branch" in
  main | develop) ;;
  feature/* | bugfix/* | chore/* | docs/*)
    rest=${source_branch#*/}
    printf '%s\n' "$rest" | grep -Eq "^${kebab}\$" ||
      fail CORE-02 "'${source_branch}': the part after the prefix must be kebab-case"
    ;;
  release/* | hotfix/*)
    rest=${source_branch#*/}
    printf '%s\n' "$rest" | grep -Eq "^${semver}\$" ||
      fail CORE-02 "'${source_branch}': the part after the prefix must be x.y.z"
    is_release=true
    ;;
  *) fail CORE-02 "'${source_branch}' must be main, develop, feature/*, bugfix/*, chore/*, docs/*, release/x.y.z or hotfix/x.y.z" ;;
esac

case "$target_branch" in
  "") ;;
  develop)
    if [ "$source_branch" = develop ]; then
      fail CORE-02 "develop cannot be merged into itself"
    fi
    ;;
  main)
    [ "$is_release" = true ] ||
      fail CORE-02 "a pull request into main must come from release/x.y.z or hotfix/x.y.z, not '${source_branch}'"
    ;;
  *) fail CORE-02 "pull requests target develop or main, not '${target_branch}'" ;;
esac
exit 0
