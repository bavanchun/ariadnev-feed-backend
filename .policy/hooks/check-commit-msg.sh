#!/usr/bin/env bash
# Check a commit message or pull request title against the commit rules.
# Usage: check-commit-msg.sh <message-file | message text>   (or the message on stdin)
# A file argument is what the commit-msg git hook passes. Exit 0 = accepted, 1 = rejected.
set -euo pipefail

if [ "$#" -ge 1 ]; then
  if [ -f "$1" ]; then
    message=$(cat -- "$1")
  else
    message=$1
  fi
else
  message=$(cat)
fi

fail() {
  printf 'commit message rejected (%s): %s\n' "$1" "$2" >&2
  exit 1
}

# Drop comment lines git adds in the editor, then take the subject line.
message=$(printf '%s\n' "$message" | grep -v '^#' || true)
subject=$(printf '%s\n' "$message" | sed -n '1p')

# Messages git writes itself.
case "$subject" in
  "Merge "* | "Revert \""*) exit 0 ;;
esac

types='feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert'
pattern="^(${types})(\\([a-z0-9][a-z0-9._/-]*\\))?!?: .+"
if ! printf '%s\n' "$subject" | grep -Eq "$pattern"; then
  fail CORE-03 "subject must look like 'type(scope): summary' with type one of ${types//|/, }"
fi
if [ "${#subject}" -gt 100 ]; then
  fail CORE-03 "subject is longer than 100 characters"
fi

# No attribution to AI tools. A plain mention of a provider name is allowed.
ai='claude|anthropic|copilot|codex|gemini|chatgpt|openai|cursor|\bai\b|\bllm\b'
if printf '%s\n' "$message" | grep -Eiq "^co-authored-by:.*(${ai})"; then
  fail CORE-03 "no co-author trailer naming an AI tool"
fi
if printf '%s\n' "$message" | grep -Eiq "(generated|written|created|authored|assisted|made)[[:space:]]+(with|by)[^.]{0,40}(${ai})"; then
  fail CORE-03 "no statement that an AI tool produced the change"
fi
if printf '%s\n' "$message" | grep -q '🤖'; then
  fail CORE-03 "no robot marker"
fi

# No plan IDs, phase numbers or rule codes.
if printf '%s\n' "$message" | grep -Eq '\b(CORE|GIT|BE|API|DATA|FE|TEST|SEC|OBS|DEP|DOC|AGENT)-[0-9]{2}\b'; then
  fail CORE-08 "no rule codes in commit messages"
fi
if printf '%s\n' "$message" | grep -Eiq '\bphase[ -]?[0-9]+\b'; then
  fail CORE-08 "no phase numbers in commit messages"
fi
exit 0
