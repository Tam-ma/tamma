#!/usr/bin/env bash
# Tests for the runner's secret-file write guard (port of tamma-desktop #1021):
# the agent never writes a secret file. tamma-channel.sh refuses a file edit
# (Write, Edit, MultiEdit, NotebookEdit) whose path, or whose path with every
# link resolved, is on the shared secret list. It runs before Tamma is asked
# (hook) and on its own when the run has no channel (guard), so no answer from
# Tamma, grant or dial lets the write through.
#
#   bash apps/tamma-elsa/runner/github-actions/tests/secret-write-guard.test.sh

# pass() always succeeds, so `check && pass || fail` is a plain if/else here.
# shellcheck disable=SC2015

set -uo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SCRIPTS="$(cd -- "${HERE}/../scripts" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

failures=0
fail() { echo "FAIL: $*"; failures=$((failures + 1)); }
pass() { echo "ok: $*"; }

REPO="${WORK}/repo"
mkdir -p "$REPO"
REPO="$(cd "$REPO" && pwd -P)"

# $1 = subcommand (hook|guard), $2 = the call. Runs in the repo, with no channel.
call() {
  (cd "$REPO" && GITHUB_WORKSPACE="$REPO" HOME="${WORK}/home" TAMMA_CHANNEL_DIR="${WORK}/none" \
    bash "${SCRIPTS}/tamma-channel.sh" "$1" <<< "$2")
}
decision() { jq -r '.hookSpecificOutput.permissionDecision // empty' <<< "$1" 2>/dev/null; }
reason() { jq -r '.hookSpecificOutput.permissionDecisionReason // empty' <<< "$1" 2>/dev/null; }
edit() { # $1 = tool, $2 = path field, $3 = path
  jq -cn --arg t "$1" --arg f "$2" --arg p "$3" --arg cwd "$REPO" \
    '{tool_name: $t, cwd: $cwd, tool_input: ({($f): $p, content: "X=made-up", old_string: "a", new_string: "b"})}'
}

refused() { # $1 = label, $2 = the call
  local out
  for sub in hook guard; do
    out="$(call "$sub" "$2")"
    if [ "$(decision "$out")" = deny ] && [[ "$(reason "$out")" == *"secret file"* ]]; then
      pass "${sub}: ${1} is refused as a secret file"
    else
      fail "${sub}: ${1} should be refused as a secret file: ${out}"
    fi
  done
}

# ── Plain edits of a secret file ─────────────────────────────────────────
refused "Write .env" "$(edit Write file_path .env)"
refused "Write <repo>/.env" "$(edit Write file_path "${REPO}/.env")"
refused "Edit .kube/config" "$(edit Edit file_path .kube/config)"
refused "MultiEdit .env" "$(edit MultiEdit file_path apps/api/.env)"
refused "NotebookEdit a key" "$(edit NotebookEdit notebook_path certs/server.key)"
# shellcheck disable=SC2088 # the agent's literal ~
refused "Write ~/.ssh/authorized_keys" "$(edit Write file_path '~/.ssh/authorized_keys')"
refused "Write \$HOME/.ssh/authorized_keys" "$(edit Write file_path "${WORK}/home/.ssh/authorized_keys")"
refused "Write ../../.ssh/authorized_keys" "$(edit Write file_path ../../.ssh/authorized_keys)"
refused "a multi-path edit with .env" \
  "$(jq -cn '{tool_name: "MultiEdit", tool_input: {file_path: "src/a.ts", edits: [{file_path: "src/a.ts"}, {file_path: ".env"}]}}')"

# ── Links, resolved before deciding ─────────────────────────────────────
ln -s .env "${REPO}/dangling.txt"
refused "a dangling link to .env" "$(edit Write file_path dangling.txt)"
printf 'X=made-up\n' > "${REPO}/.env.local"
ln -s .env.local "${REPO}/settings.txt"
refused "a relative link to a secret file" "$(edit Edit file_path settings.txt)"
mkdir -p "${REPO}/.kube"
ln -s .kube "${REPO}/cluster"
refused "a parent-folder link into .kube" "$(edit Write file_path cluster/config)"
mkdir -p "${REPO}/sub"
ln -s ../.kube "${REPO}/sub/k"
refused "a link to ../.kube from a subfolder" "$(edit Write file_path sub/k/config)"

# ── Ordinary edits are not the guard's to refuse ────────────────────────
ln -s real.txt "${REPO}/alias.txt"
for args in "Write file_path src/app.ts" "Write file_path .env.example" "Edit file_path alias.txt" \
  "Write file_path keys/deploy.pub"; do
  read -r tool field path <<< "$args"
  out="$(call guard "$(edit "$tool" "$field" "$path")")"; code=$?
  [ "$code" = 0 ] && [ -z "$out" ] && pass "guard leaves ${path} to the permission mode" || fail "guard ${path}: ${code} ${out}"
  # No channel here: past the guard, the hook's own deny says the channel is not running.
  out="$(call hook "$(edit "$tool" "$field" "$path")")"
  [[ "$(reason "$out")" == *"channel to Tamma is not running"* ]] && pass "hook goes on to ask Tamma about ${path}" || fail "hook ${path}: ${out}"
done
out="$(call guard '{"tool_name":"Read","tool_input":{"file_path":".env"}}')"
[ -z "$out" ] && pass "the write guard does not decide reads" || fail "read: ${out}"
out="$(call guard 'not json')"
[ "$(decision "$out")" = deny ] && pass "a call the guard cannot read is refused" || fail "bad input: ${out}"

# ── A checkout under a folder whose name is on the list ─────────────────
ODD="${WORK}/.azure/repo"
mkdir -p "$ODD"
ODD="$(cd "$ODD" && pwd -P)"
guard_in_odd() { # $1 = path
  (cd "$ODD" && GITHUB_WORKSPACE="$ODD" TAMMA_CHANNEL_DIR="${WORK}/none" bash "${SCRIPTS}/tamma-channel.sh" guard \
    <<< "$(jq -cn --arg p "$1" --arg cwd "$ODD" '{tool_name: "Write", cwd: $cwd, tool_input: {file_path: $p}}')")
}
for p in "${ODD}/src/app.ts" src/app.ts; do
  out="$(guard_in_odd "$p")"
  [ -z "$out" ] && pass "a checkout under .azure still writes ${p}" || fail "checkout under .azure, ${p}: ${out}"
done
out="$(guard_in_odd .env)"
[ "$(decision "$out")" = deny ] && pass "and still refuses its .env" || fail "checkout under .azure, .env: ${out}"
out="$(call guard "$(edit Write file_path keys/id_ed25519.pub)")"
[ -z "$out" ] && pass "a public key is never a secret file" || fail ".pub: ${out}"

if [ "$failures" -gt 0 ]; then
  echo "${failures} failure(s)"
  exit 1
fi
echo "All secret-write guard tests passed."
