#!/usr/bin/env bash
# pre-push: reject a push whose target is main or develop. Reads the list of refs git sends on stdin.
# Run by lefthook as a script, because lefthook skips pre-push commands (not scripts) when the pushed
# commits change no files.
set -euo pipefail
while read -r _ _ remote_ref _; do
  case "$remote_ref" in
    refs/heads/main | refs/heads/develop)
      echo "push rejected (CORE-04): never push directly to ${remote_ref#refs/heads/}; open a pull request" >&2
      exit 1
      ;;
  esac
done
