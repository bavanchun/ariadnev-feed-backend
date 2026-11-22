#!/usr/bin/env bash
# Check that every English document has a current Vietnamese translation.
# Usage: check-docs-parity.sh <repo-root>
#   English sources: every *.md under docs/ except docs/vi/, plus README.md and AGENTS.md at the root.
#   Translation of docs/<path>      : docs/vi/<path>
#   Translation of README.md, AGENTS.md: docs/vi/_root/<name>
#   Each translation starts with a front-matter block holding `source` (the English path) and
#   `source_sha256` (the SHA-256 of that English file).
# Exit 0 = all translations present and current, 1 = problems printed.
set -euo pipefail

if [ "$#" -ne 1 ] || [ ! -d "$1" ]; then
  echo "usage: check-docs-parity.sh <repo-root>" >&2
  exit 2
fi
cd "$1"

sha256_of() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum -- "$1" | cut -d' ' -f1
  else
    shasum -a 256 -- "$1" | cut -d' ' -f1
  fi
}

# header_value <file> <key>: value of a key in the leading front-matter block.
header_value() {
  awk -v key="$2" '
    NR == 1 && $0 != "---" { exit }
    NR > 1 && $0 == "---" { exit }
    NR > 1 {
      i = index($0, ":")
      if (i > 0 && substr($0, 1, i - 1) == key) {
        v = substr($0, i + 1)
        sub(/^[ \t]+/, "", v)
        sub(/[ \t\r]+$/, "", v)
        print v
        exit
      }
    }' "$1"
}

errors=0
problem() {
  printf 'docs parity (CORE-07): %s\n' "$1" >&2
  errors=$((errors + 1))
}

sources=()
if [ -d docs ]; then
  while IFS= read -r file; do sources+=("$file"); done < <(find docs -type f -name '*.md' ! -path 'docs/vi/*' | LC_ALL=C sort)
fi
for file in README.md AGENTS.md; do
  [ -f "$file" ] && sources+=("$file")
done

for source in ${sources[@]+"${sources[@]}"}; do
  case "$source" in
    docs/*) translation="docs/vi/${source#docs/}" ;;
    *) translation="docs/vi/_root/$source" ;;
  esac
  if [ ! -f "$translation" ]; then
    problem "$source has no translation (expected $translation)"
    continue
  fi
  declared_source=$(header_value "$translation" source)
  declared_hash=$(header_value "$translation" source_sha256)
  if [ "$declared_source" != "$source" ]; then
    problem "$translation declares source '${declared_source}', expected '${source}'"
  fi
  actual_hash=$(sha256_of "$source")
  if [ "$declared_hash" != "$actual_hash" ]; then
    problem "$translation is stale: source_sha256 '${declared_hash}' does not match $source (${actual_hash})"
  fi
done

# Translations whose English source is gone, or that translate a file that is never translated.
if [ -d docs/vi ]; then
  while IFS= read -r translation; do
    case "$translation" in
      docs/vi/_root/README.md | docs/vi/_root/AGENTS.md) expected_source="${translation#docs/vi/_root/}" ;;
      docs/vi/_root/*)
        problem "$translation: only README.md and AGENTS.md are translated from the repo root"
        continue
        ;;
      *) expected_source="docs/${translation#docs/vi/}" ;;
    esac
    [ -f "$expected_source" ] || problem "$translation has no English source ($expected_source)"
  done < <(find docs/vi -type f -name '*.md' | LC_ALL=C sort)
fi

if [ "$errors" -gt 0 ]; then
  exit 1
fi
exit 0
