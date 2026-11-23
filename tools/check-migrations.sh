#!/usr/bin/env bash
set -euo pipefail

dotnet_ef="${DOTNET_EF:-dotnet-ef}"
if [[ "$dotnet_ef" == */* && "$dotnet_ef" != /* ]]; then
  dotnet_ef="$PWD/$dotnet_ef"
fi

cd "$(dirname "$0")/.."

project="src/AriadnevFeed.Infrastructure"

raw_contexts=$("$dotnet_ef" dbcontext list --project "$project" --no-build --json)
contexts=()
while IFS= read -r context_name; do
  if [[ -n "$context_name" ]]; then
    contexts+=("$context_name")
  fi
done < <(printf '%s\n' "$raw_contexts" | python3 -c '
import json
import sys

data = json.load(sys.stdin)
if not isinstance(data, list):
    sys.exit("Expected a JSON list from dotnet-ef dbcontext list.")
for item in data:
    name = item.get("fullName") or item.get("name")
    if name:
        print(name)
')

if (( ${#contexts[@]} == 0 )); then
  echo "No EF Core DbContext types were discovered in ${project}." >&2
  exit 1
fi

for context_name in "${contexts[@]}"; do
  echo "Checking migrations for ${context_name}..."
  "$dotnet_ef" migrations has-pending-model-changes \
    --project "$project" \
    --no-build \
    --context "$context_name"
done
