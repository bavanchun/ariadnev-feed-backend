#!/usr/bin/env bash
# pre-push: reject a push from a badly named branch. Run by lefthook as a script, because lefthook
# skips pre-push commands (not scripts) when the pushed commits change no files.
set -euo pipefail
exec bash "$(dirname "${BASH_SOURCE[0]}")/../check-branch-name.sh" "$(git rev-parse --abbrev-ref HEAD)"
