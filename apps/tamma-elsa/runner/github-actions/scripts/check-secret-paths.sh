#!/usr/bin/env bash
# tamma-runner-version: 1.26.0
#
# Tamma runner — the shared secret-file check (step `hygiene-check` of the
# `git-commit-push` workflow in tamma-desktop docs/spec/REPO-HYGIENE-CONTRACT.md).
#
# Run in the repository root AFTER `git add`. It checks every staged path
# (`git diff --cached --name-only -z`, deletions excluded) against the shared
# list in secret-paths.v1.json, which sits next to this script.
#
# Path and file name only: this script never opens, stats or reads a staged
# file. Its output carries counts only, never paths, so a secret file's name
# does not end up in the Actions log or in result.json.
#
# Writes ${TAMMA_DIR}/hygiene.json:
#   {"workflow_id":"git-commit-push","step_id":"hygiene-check","outcome":"<clean|secret-staged|failed>","counts":{"secret":N}}
#
# Exit: 0 clean · 3 secret staged · 1 the check could not run (treat as blocked).

set -uo pipefail

# The tamma-desktop commit secret-paths.v1.json is copied from. The runner test
# compares the vendored file with the one at this commit.
# shellcheck disable=SC2034
SECRET_PATHS_PIN="924410b9f535ee0c6899cb275fade44fde2f2410"

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SPEC="${SCRIPT_DIR}/secret-paths.v1.json"

# `check-secret-paths.sh --is-secret PATH...` matches the given paths only (the
# runner's secret-file write guard in tamma-channel.sh): exit 0 when any is a
# secret file, 1 when none is, 2 when the check could not run. No receipt.
IS_SECRET_MODE=false
if [ "${1:-}" = "--is-secret" ]; then
  IS_SECRET_MODE=true
  shift
fi

TAMMA_DIR="${TAMMA_DIR:-.tamma}"
RECEIPT="${TAMMA_DIR}/hygiene.json"
if [ "$IS_SECRET_MODE" = false ]; then
  mkdir -p "$TAMMA_DIR" 2>/dev/null || {
    echo "hygiene-check: could not create the receipt directory. Nothing will be committed."
    exit 1
  }
fi

receipt() {
  # $1 = outcome, $2 = secret count. Fixed strings and an integer only.
  printf '{"workflow_id":"git-commit-push","step_id":"hygiene-check","outcome":"%s","counts":{"secret":%d}}\n' \
    "$1" "$2" 2>/dev/null > "$RECEIPT"
}

fail() {
  [ "$IS_SECRET_MODE" = false ] || exit 2
  receipt failed 0
  echo "hygiene-check: failed ($1). Nothing will be committed."
  exit 1
}

lower() { LC_ALL=C tr '[:upper:]' '[:lower:]'; }

command -v jq >/dev/null 2>&1 || fail "jq is not installed"
[ -f "$SPEC" ] || fail "secret-paths.v1.json is missing"
[ "$(jq -r '.version' "$SPEC" 2>/dev/null)" = "1" ] || fail "secret-paths.v1.json is not version 1"

# One rule list per line, lowercased (matching is ASCII case-insensitive).
load() { jq -er "$1 | strings | select(length > 0)" "$SPEC" 2>/dev/null | lower; }
TEMPLATES="$(load '.secret.templates[]')" || fail "bad spec"
NEVER_SUFFIXES="$(load '.secret.never_secret_suffixes[]')" || fail "bad spec"
NAMES="$(load '.secret.names[]')" || fail "bad spec"
PREFIXES="$(load '.secret.prefixes[]')" || fail "bad spec"
SUFFIXES="$(load '.secret.suffixes[]')" || fail "bad spec"
SA_PREFIX="$(load '.secret.service_account.prefix')" || fail "bad spec"
SA_SUFFIX="$(load '.secret.service_account.suffix')" || fail "bad spec"
DIRS="$(load '.secret.dirs[]')" || fail "bad spec"
DIR_FILES="$(load '.secret.dir_files[] | join("/")')" || fail "bad spec"

in_list() {
  # $1 = value, $2 = newline-separated list
  local item
  while IFS= read -r item; do [ "$item" = "$1" ] && return 0; done <<< "$2"
  return 1
}

starts_with_any() {
  local item
  while IFS= read -r item; do [ -n "$item" ] && [ "${1#"$item"}" != "$1" ] && return 0; done <<< "$2"
  return 1
}

ends_with_any() {
  local item
  while IFS= read -r item; do [ -n "$item" ] && [ "${1%"$item"}" != "$1" ] && return 0; done <<< "$2"
  return 1
}

# Same rules as Tamma.Core SecretPaths.IsSecret and tamma-desktop's matcher.
is_secret() {
  local LC_ALL=C path raw=() parts=() part name i j rule rule_parts hit
  # Keep newlines as filename bytes. The appended slash protects a final
  # newline from command substitution and is ignored when splitting the path.
  path="$(printf '%s/' "${1//\\//}" | lower)" || return 2
  IFS='/' read -r -d '' -a raw < <(printf '%s\0' "$path") || return 2
  for ((i = 0; i < ${#raw[@]}; i++)); do
    part="${raw[i]}"
    [ -z "$part" ] || [ "$part" = "." ] || parts+=("$part")
  done
  [ "${#parts[@]}" -gt 0 ] || return 1

  name="${parts[${#parts[@]}-1]}"
  ends_with_any "$name" "$NEVER_SUFFIXES" && return 1
  in_list "$name" "$TEMPLATES" && return 1

  in_list "$name" "$NAMES" && return 0
  starts_with_any "$name" "$PREFIXES" && return 0
  ends_with_any "$name" "$SUFFIXES" && return 0
  [ "${name#"$SA_PREFIX"}" != "$name" ] && [ "${name%"$SA_SUFFIX"}" != "$name" ] && return 0

  for ((i = 0; i < ${#parts[@]}; i++)); do
    in_list "${parts[i]}" "$DIRS" && return 0
    while IFS= read -r rule; do
      [ -n "$rule" ] || continue
      IFS='/' read -r -a rule_parts <<< "$rule"
      (( i + ${#rule_parts[@]} <= ${#parts[@]} )) || continue
      hit=1
      for ((j = 0; j < ${#rule_parts[@]}; j++)); do
        if [ "${rule_parts[j]}" != "*" ] && [ "${rule_parts[j]}" != "${parts[i + j]}" ]; then hit=0; break; fi
      done
      [ "$hit" = 1 ] && return 0
    done <<< "$DIR_FILES"
  done
  return 1
}

if [ "$IS_SECRET_MODE" = true ]; then
  for path in "$@"; do
    is_secret "$path"
    case "$?" in 0) exit 0 ;; 1) ;; *) exit 2 ;; esac
  done
  exit 1
fi

STAGED="$(mktemp)" || fail "mktemp"
trap 'rm -f "$STAGED"' EXIT
# Check destination paths as additions and include gitlinks even when
# diff.ignoreSubmodules or .gitmodules would otherwise hide their changes.
git diff --cached --name-only -z --diff-filter=d --no-renames --ignore-submodules=none \
  > "$STAGED" 2>/dev/null || fail "git diff --cached failed"

total=0
secret=0
while IFS= read -r -d '' path; do
  total=$((total + 1))
  if is_secret "$path"; then
    secret=$((secret + 1))
  elif [ "$?" -ne 1 ]; then
    fail "could not match a staged path"
  fi
done < "$STAGED" || fail "could not read staged paths"
[ -z "$path" ] || fail "incomplete staged path"

if [ "$secret" -gt 0 ]; then
  receipt secret-staged "$secret"
  echo "hygiene-check: secret-staged — ${secret} of ${total} staged file(s) match the secret list. Nothing will be committed."
  exit 3
fi

receipt clean 0 || fail "could not write the receipt"
echo "hygiene-check: clean — ${total} staged file(s) checked."
exit 0
