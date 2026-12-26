#!/usr/bin/env bash
# Tests for scripts/check-secret-paths.sh, in throwaway git repos.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/check-secret-paths.test.sh
#
# Set TAMMA_CHECK_PIN=1 to also compare the vendored secret-paths.v1.json with
# the file at the pinned tamma-desktop commit (needs network; CI sets it).

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SCRIPTS="$(cd -- "${HERE}/../scripts" && pwd)"
CHECK="${SCRIPTS}/check-secret-paths.sh"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }

new_repo() {
  local repo="${WORK}/$1"
  mkdir -p "$repo"
  git -C "$repo" init -q
  git -C "$repo" config user.email t@example.com
  git -C "$repo" config user.name t
  printf '%s' "$repo"
}

# Stage exactly one file in a fresh repo, run the check, echo the exit code.
check_one() {
  local repo
  repo="$(new_repo "$(basename -- "$(mktemp -d "${WORK}/case.XXXXXX")")")"
  case "$1" in
    (*/*) mkdir -p "${repo}/${1%/*}" || return 1 ;;
  esac
  printf 'x' > "${repo}/$1" || return 1
  git -C "$repo" add -A || return 1
  (cd "$repo" && TAMMA_DIR=.tamma "$CHECK" >/dev/null 2>&1)
  echo $?
}

# ── Matcher cases (same as Tamma.Core SecretPathsTests / tamma-desktop) ──
secret_cases=(
  ".env" "app/.env" ".env.local" ".env.production" "config/prod.env" ".envrc"
  "certs/server.pem" "tls/private.KEY" "store.p12" "store.pfx" "android/release.jks"
  "app.keystore" "vault.kdbx" "db.secret" "id_rsa" "home/id_ed25519"
  "service-account-prod.json" "credentials.json" "credentials" ".npmrc" ".pypirc"
  ".netrc" ".git-credentials" "config/master.key" "secrets.yaml" "kubeconfig"
  ".ssh/known_hosts" "home/.aws/config" ".gnupg/pubring.kbx" ".docker/config.json"
  ".kube/config" ".config/gcloud/application_default_credentials.json"
  ".config/gh/hosts.yml" 'windows\path\.env' "My Docs/Server.PEM"
  $'-directory\nwith a tab\t/key.PEM' $'.ssh/known\nhosts'
)
clean_cases=(
  ".env.example" ".env.sample" "app/.env.template" "id_rsa.pub" "keys/deploy.pub"
  "src/main.rs" "README.md" "package.json" "environment.ts" "keys.ts"
  ".docker/Dockerfile" ".config/other/x.json" "*.env.md"
  $'notes.pem\n' $'.ssh\n/README.md'
)

for p in "${secret_cases[@]}"; do
  rc="$(check_one "$p")"
  [ "$rc" = 3 ] || fail "expected secret (exit 3) for '${p}', got ${rc}"
done
for p in "${clean_cases[@]}"; do
  rc="$(check_one "$p")"
  [ "$rc" = 0 ] || fail "expected clean (exit 0) for '${p}', got ${rc}"
done

# ── Receipt and log: counts only, never paths ──
repo="$(new_repo receipt)"
mkdir -p "${repo}/src"
printf 'placeholder\n' > "${repo}/.env.production"
git -C "$repo" add -- .env.production && git -C "$repo" commit -qm init
printf 'API_KEY=fixture-value\n' > "${repo}/.env.production"
printf 'x' > "${repo}/src/app.ts"
printf 'k' > "${repo}/server.pem"
git -C "$repo" add -A
out="$(cd "$repo" && "$CHECK" 2>&1)"; rc=$?
[ "$rc" = 3 ] || fail "mixed stage: expected exit 3, got ${rc}"
receipt="$(cat "${repo}/.tamma/hygiene.json")"
[ "$(jq -r '.outcome' <<< "$receipt")" = "secret-staged" ] || fail "receipt outcome: ${receipt}"
[ "$(jq -r '.step_id' <<< "$receipt")" = "hygiene-check" ] || fail "receipt step_id: ${receipt}"
[ "$(jq -r '.workflow_id' <<< "$receipt")" = "git-commit-push" ] || fail "receipt workflow_id: ${receipt}"
[ "$(jq -r '.counts.secret' <<< "$receipt")" = "2" ] || fail "receipt count: ${receipt}"
for leak in ".env" "server.pem" "app.ts" "fixture-value"; do
  case "${out}${receipt}" in (*"$leak"*) fail "output or receipt leaks '${leak}'" ;; esac
done

# Model the blocked workflow: reset the index and leave the modified tracked
# file and any agent log in the worktree.
git -C "$repo" reset -q
printf 'Updated .env.production with fixture-value\n' > "${repo}/.tamma/agent.log"
collect_out="$(cd "$repo" && TAMMA_AGENT_OUTCOME=success TAMMA_SAVE_OUTCOME=failure \
  "${SCRIPTS}/collect-results.sh" 2>&1)"
result="${repo}/.tamma/handover/agent-report.json"
[ "$(jq -r '.success' "$result")" = "false" ] || fail "blocked run reported success"
[ "$(jq -r '.hygiene.outcome' "$result")" = "secret-staged" ] || fail "result hygiene: $(jq -c '.hygiene' "$result")"
[ "$(jq -r '.hygiene.counts.secret' "$result")" = "2" ] || fail "result secret count"
case "$(jq -r '.error_message' "$result")" in (blocked-secret:*) : ;; (*) fail "error_message: $(jq -r '.error_message' "$result")" ;; esac
[ "$(jq -r '.agent_log_summary' "$result")" = null ] || fail "blocked result includes workspace details"
case "${collect_out}$(cat "$result")" in
  (*server.pem*|*.env.production*|*fixture-value*) fail "collector leaked secret file details" ;;
esac

# A rename is checked by its destination.
repo="$(new_repo rename)"
printf 'x' > "${repo}/notes.txt"
git -C "$repo" add -A && git -C "$repo" commit -qm init
git -C "$repo" mv notes.txt notes.pem
(cd "$repo" && "$CHECK" >/dev/null 2>&1); rc=$?
[ "$rc" = 3 ] || fail "rename to a secret path: expected exit 3, got ${rc}"

# A submodule commit stages a gitlink, which has a path of its own.
repo="$(new_repo gitlink)"
git -C "$repo" commit -q --allow-empty -m init
sha="$(git -C "$repo" rev-parse HEAD)"
git -C "$repo" update-index --add --cacheinfo "160000,${sha},credentials"
git -C "$repo" config diff.ignoreSubmodules all
(cd "$repo" && "$CHECK" >/dev/null 2>&1); rc=$?
[ "$rc" = 3 ] || fail "staged gitlink: expected exit 3, got ${rc}"

# A deleted secret file is not a new secret: removing one must not be blocked.
repo="$(new_repo delete)"
printf 'x' > "${repo}/.env"
git -C "$repo" add -A && git -C "$repo" commit -qm init
git -C "$repo" rm -q --cached .env
(cd "$repo" && "$CHECK" >/dev/null 2>&1); rc=$?
[ "$rc" = 0 ] || fail "deleting a tracked secret: expected exit 0, got ${rc}"

# Nothing staged is clean.
repo="$(new_repo empty)"
(cd "$repo" && "$CHECK" >/dev/null 2>&1); rc=$?
[ "$rc" = 0 ] || fail "nothing staged: expected exit 0, got ${rc}"
[ "$(jq -r '.outcome' "${repo}/.tamma/hygiene.json")" = "clean" ] || fail "nothing staged: receipt not clean"

# Not a git repo → failed (fail closed), receipt says so.
mkdir -p "${WORK}/not-a-repo"
(cd "${WORK}/not-a-repo" && GIT_CEILING_DIRECTORIES="$WORK" "$CHECK" >/dev/null 2>&1); rc=$?
[ "$rc" = 1 ] || fail "not a repo: expected exit 1, got ${rc}"
[ "$(jq -r '.outcome' "${WORK}/not-a-repo/.tamma/hygiene.json")" = "failed" ] || fail "not a repo: receipt not failed"

# ── The vendored list matches the pinned tamma-desktop file ──
if [ "${TAMMA_CHECK_PIN:-0}" = "1" ]; then
  pin="$(sed -n 's/^SECRET_PATHS_PIN="\([0-9a-f]\{40\}\)"$/\1/p' "$CHECK")"
  [ -n "$pin" ] || fail "SECRET_PATHS_PIN not found in check-secret-paths.sh"
  url="https://raw.githubusercontent.com/Tam-ma/tamma-desktop/${pin}/docs/spec/secret-paths.v1.json"
  if curl -sSfL --retry 5 --retry-all-errors --retry-delay 3 --connect-timeout 20 "$url" -o "${WORK}/pinned.json"; then
    cmp -s "${WORK}/pinned.json" "${SCRIPTS}/secret-paths.v1.json" \
      || fail "scripts/secret-paths.v1.json differs from tamma-desktop@${pin}"
  else
    fail "could not download ${url}"
  fi
fi

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "check-secret-paths: all tests passed"
