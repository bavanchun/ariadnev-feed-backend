#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/host/lib.sh
source "${SCRIPT_DIR}/lib.sh"

TARGET_PROJECT="${1:-ariadnev-feed-rehearsal}"
refuse_production_teardown "$TARGET_PROJECT"

if [[ "$TARGET_PROJECT" != "ariadnev-feed-rehearsal" ]]; then
  printf 'Refusing teardown for "%s"; only ariadnev-feed-rehearsal is permitted.\n' "$TARGET_PROJECT" >&2
  exit 1
fi

exec docker compose -p "$TARGET_PROJECT" down -v
