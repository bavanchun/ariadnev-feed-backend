#!/usr/bin/env bash
# Check a commit message or pull request title against the commit rules.
# Usage: check-commit-msg.sh [--allow-git-merge] [<message-file | message text>]   (or the message on stdin)
# A file argument is what the commit-msg git hook passes. Exit 0 = accepted, 1 = rejected.
# --allow-git-merge is for the commit-msg hook only: a subject that git itself writes when it merges
# a branch ("Merge branch 'main' into develop") skips the Conventional Commits format check.
# Every other check still runs on the whole message. Pull request titles and CI never pass the flag.
set -euo pipefail

allow_git_merge=false
if [ "${1:-}" = "--allow-git-merge" ]; then
  allow_git_merge=true
  shift
fi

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

# The subject git writes for a merge, with the optional "of <url>" and "into <branch>" parts.
git_merge_subject="^Merge (remote-tracking )?branch '[^']+'( of [^ ]+)?( into [^ ]+)?$"
git_generated=false
if [ "$allow_git_merge" = true ] && printf '%s\n' "$subject" | grep -Eq "$git_merge_subject"; then
  git_generated=true
fi

types='feat|fix|docs|style|refactor|perf|test|build|ci|chore|revert'
pattern="^(${types})(\\([a-z0-9][a-z0-9._/-]*\\))?!?: .+"
if [ "$git_generated" = false ]; then
  if ! printf '%s\n' "$subject" | grep -Eq "$pattern"; then
    fail CORE-03 "subject must look like 'type(scope): summary' with type one of ${types//|/, }"
  fi
  # Exclude a single trailing GitHub squash suffix (" (#123)") from the length count.
  measured_subject=$(printf '%s\n' "$subject" | sed -E 's/ \(#[0-9]+\)$//')
  if [ "${#measured_subject}" -gt 100 ]; then
    fail CORE-03 "subject is longer than 100 characters"
  fi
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
