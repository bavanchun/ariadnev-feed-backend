#!/usr/bin/env bash
# Check one workflow file against the CI contract.
# Usage: check-ci-contract.sh <workflow-file> <repo-kind>
#   repo-kind is one of the kinds listed in .policy/ci-required-jobs.txt.
# Needs yq (mikefarah, v4). Exit 0 = contract met, 1 = violations printed, 2 = bad usage.
set -euo pipefail

if [ "$#" -ne 2 ]; then
  echo "usage: check-ci-contract.sh <workflow-file> <repo-kind>" >&2
  exit 2
fi
workflow=$1
kind=$2
policy_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
jobs_list="$policy_dir/ci-required-jobs.txt"

[ -f "$workflow" ] || { echo "workflow file not found: $workflow" >&2; exit 2; }
command -v yq >/dev/null || { echo "yq is required" >&2; exit 2; }

required_jobs=$(awk -v k="$kind" '$1 == k { for (i = 2; i <= NF; i++) print $i }' "$jobs_list")
[ -n "$required_jobs" ] || { echo "unknown repo kind '$kind' (see $jobs_list)" >&2; exit 2; }

errors=0
violation() {
  printf 'CI contract violation (CORE-16) in %s: %s\n' "$workflow" "$1" >&2
  errors=$((errors + 1))
}

# Triggers: pull_request and push, both for develop and main, no paths filter.
for event in pull_request push; do
  for branch in develop main; do
    yq -e ".on.${event}.branches[] | select(. == \"${branch}\")" "$workflow" >/dev/null 2>&1 ||
      violation "on.${event}.branches must include ${branch}"
  done
  if [ "$(yq ".on.${event} | (has(\"paths\") or has(\"paths-ignore\"))" "$workflow" 2>/dev/null)" = "true" ]; then
    violation "on.${event} must not use a paths or paths-ignore filter"
  fi
done

# Every job listed for this repo kind exists.
for job in $required_jobs; do
  [ "$(yq ".jobs | has(\"${job}\")" "$workflow")" = "true" ] || violation "job '${job}' is missing"
done

# The policy job calls the shared workflow at a full SHA (or the local file in the workspace repo).
uses=$(yq '.jobs.policy.uses // ""' "$workflow")
if [ "$kind" = workspace ]; then
  [ "$uses" = "./.github/workflows/policy.yml" ] ||
    violation "job 'policy' must use ./.github/workflows/policy.yml in the workspace repo (found '${uses}')"
else
  printf '%s\n' "$uses" |
    grep -Eq '^bavanchun/ariadnev-feed/\.github/workflows/policy\.yml@[0-9a-f]{40}$' ||
    violation "job 'policy' must use bavanchun/ariadnev-feed/.github/workflows/policy.yml@<40-character SHA> (found '${uses}')"
fi

# The required job gathers every other job and fails unless all of them succeeded.
if [ "$(yq '.jobs | has("required")' "$workflow")" = "true" ]; then
  condition=$(yq '.jobs.required.if // ""' "$workflow")
  case "$condition" in
    "always()" | "\${{ always() }}") ;;
    *) violation "job 'required' must have 'if: always()' (found '${condition}')" ;;
  esac

  # needs is a list, or a single job name written as a string
  needs=$(yq -r '.jobs.required.needs | ((select(tag == "!!seq") | .[]) // .) | select(. != null)' "$workflow" | sort -u)
  others=$(yq -r '.jobs | keys | .[]' "$workflow" | grep -vx 'required' | sort -u || true)
  if [ "$needs" != "$others" ]; then
    violation "job 'required' needs [$(echo "$needs" | paste -sd, -)] but the other jobs are [$(echo "$others" | paste -sd, -)]"
  fi

  steps=$(yq -o=json -I=0 '.jobs.required.steps // []' "$workflow")
  if ! { printf '%s' "$steps" | grep -Fq 'needs.*.result' || printf '%s' "$steps" | grep -Fq 'toJSON(needs'; } ||
    ! printf '%s' "$steps" | grep -Fq 'success'; then
    violation "job 'required' needs a step that fails unless every needs result is success"
  fi
fi

# No job other than required has a job-level condition.
conditional=$(yq -r '.jobs | to_entries | .[] | select(.key != "required") | select(.value | has("if")) | .key' "$workflow")
if [ -n "$conditional" ]; then
  violation "job-level 'if' is only allowed on 'required' (found on: $(echo "$conditional" | paste -sd, -))"
fi

if [ "$errors" -gt 0 ]; then
  exit 1
fi
exit 0
