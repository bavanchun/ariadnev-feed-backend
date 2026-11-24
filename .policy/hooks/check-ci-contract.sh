#!/usr/bin/env bash
# Check one workflow file against the CI contract.
# Usage: check-ci-contract.sh <workflow-file> <repo-kind>
#        check-ci-contract.sh <workflow-file> --repo <owner/name>
#   repo-kind is one of the kinds listed in .policy/ci-required-jobs.txt. With --repo the kind is
#   read from .policy/repos.txt, so a caller cannot choose a weaker kind for itself.
# Needs yq (mikefarah, v4). Exit 0 = contract met, 1 = violations printed, 2 = bad usage.
set -euo pipefail

usage="usage: check-ci-contract.sh <workflow-file> (<repo-kind> | --repo <owner/name>)"
policy_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
jobs_list="$policy_dir/ci-required-jobs.txt"

if [ "$#" -eq 3 ] && [ "$2" = "--repo" ]; then
  workflow=$1
  kind=$(awk -v repo="$3" '$1 == repo { print $3 }' "$policy_dir/repos.txt")
  [ -n "$kind" ] || { echo "repository '$3' is not listed in $policy_dir/repos.txt" >&2; exit 2; }
elif [ "$#" -eq 2 ]; then
  workflow=$1
  kind=$2
else
  echo "$usage" >&2
  exit 2
fi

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
# A types list on pull_request must keep the three events that carry new commits and reopened work.
if [ "$(yq '.on.pull_request | has("types")' "$workflow" 2>/dev/null)" = "true" ]; then
  for type in opened synchronize reopened; do
    yq -e ".on.pull_request.types[] | select(. == \"${type}\")" "$workflow" >/dev/null 2>&1 ||
      violation "on.pull_request.types must include ${type}"
  done
fi

# A failure must always fail the run: no continue-on-error anywhere, no default shell that hides one.
if [ "$(yq '[.. | select(tag == "!!map") | select(has("continue-on-error"))] | length' "$workflow")" != 0 ]; then
  violation "continue-on-error is not allowed anywhere in the workflow"
fi
if [ "$(yq '[.defaults.run.shell, .jobs.required.defaults.run.shell] | map(select(. != null)) | length' "$workflow")" != 0 ]; then
  violation "defaults.run.shell is not allowed on the workflow or on the 'required' job"
fi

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

draft_gate="github.event_name != 'pull_request' || github.event.pull_request.draft == false"
draft_gate_expr="\${{ ${draft_gate} }}"
required_draft_gate="always() && (${draft_gate})"
required_draft_gate_expr="\${{ ${required_draft_gate} }}"

# The required job gathers every other job and fails unless all of them succeeded.
if [ "$(yq '.jobs | has("required")' "$workflow")" = "true" ]; then
  condition=$(yq -r '.jobs.required.if // ""' "$workflow")
  case "$condition" in
    "always()" | "\${{ always() }}" | "$required_draft_gate" | "$required_draft_gate_expr") ;;
    *) violation "job 'required' must have 'if: always()' or 'if: always() && (github.event_name != '\''pull_request'\'' || github.event.pull_request.draft == false)' (found '${condition}')" ;;
  esac

  # needs is a list, or a single job name written as a string
  needs=$(yq -r '.jobs.required.needs | ((select(tag == "!!seq") | .[]) // .) | select(. != null)' "$workflow" | sort -u)
  others=$(yq -r '.jobs | keys | .[]' "$workflow" | grep -vx 'required' | sort -u || true)
  if [ "$needs" != "$others" ]; then
    violation "job 'required' needs [$(echo "$needs" | paste -sd, -)] but the other jobs are [$(echo "$others" | paste -sd, -)]"
  fi

  # The gate is one step, in one of two accepted forms, reading the needs results through an env var:
  #   echo "$VAR" | jq -e 'all(. == "success")'
  #   printf '%s\n' "$VAR" | jq -e 'all(. == "success")'
  # with VAR set to ${{ toJSON(needs.*.result) }}. The step has only name, env and run keys and VAR is
  # its only env entry, so it has no condition, no shell override, no continue-on-error and no changed PATH.
  read -r gate_form_echo <<'PATTERN'
^echo "\$([A-Za-z_][A-Za-z0-9_]*)" \| jq -e 'all\(\. == "success"\)'$
PATTERN
  read -r gate_form_printf <<'PATTERN'
^printf '%s\\n' "\$([A-Za-z_][A-Za-z0-9_]*)" \| jq -e 'all\(\. == "success"\)'$
PATTERN
  read -r gate_env_value <<'VALUE'
${{ toJSON(needs.*.result) }}
VALUE
  gate_ok=false
  if [ "$(yq '.jobs.required.steps | length' "$workflow")" = 1 ] &&
    [ "$(yq '.jobs.required.steps[0] | keys | map(select(. != "name" and . != "env" and . != "run")) | length' "$workflow")" = 0 ] &&
    [ "$(yq '.jobs.required.steps[0].env | keys | length' "$workflow")" = 1 ]; then
    gate_run=$(yq -r '.jobs.required.steps[0].run // ""' "$workflow")
    gate_var=''
    if [[ $gate_run =~ $gate_form_echo ]] || [[ $gate_run =~ $gate_form_printf ]]; then
      gate_var=${BASH_REMATCH[1]}
    fi
    if [ -n "$gate_var" ] &&
      [ "$(yq -r ".jobs.required.steps[0].env.${gate_var} // \"\"" "$workflow")" = "$gate_env_value" ]; then
      gate_ok=true
    fi
  fi
  if [ "$gate_ok" = false ]; then
    violation "job 'required' must have exactly one step that runs: echo \"\$VAR\" | jq -e 'all(. == \"success\")' with VAR set to \${{ toJSON(needs.*.result) }}"
  fi
fi

# No job other than required has a job-level condition, except the canonical draft-PR gate.
while IFS= read -r job; do
  [ -n "$job" ] || continue
  job_if=$(yq -r ".jobs.\"${job}\".if // \"\"" "$workflow")
  case "$job_if" in
    "$draft_gate" | "$draft_gate_expr") ;;
    *) violation "job-level 'if' on '${job}' must be the canonical draft-PR gate or absent (found '${job_if}')" ;;
  esac
done < <(yq -r '.jobs | to_entries | .[] | select(.key != "required") | select(.value | has("if")) | .key' "$workflow")

if [ "$errors" -gt 0 ]; then
  exit 1
fi
exit 0
