#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet list AriadnevFeed.slnx package --include-transitive --format json --no-restore |
  python3 tools/check-nuget.py packages
