#!/usr/bin/env bash
# Gives the API its own read key for the flow relay: made and kept on the
# server (flow-relay-api-key-server.sh), set on the Lite Worker as
# FLOW_RELAY_API_KEYS. Run by .github/workflows/flow-relay-api-key.yml.
#
# The Worker's other secret, FLOW_RELAY_KEYS (the Brain cells' keys), belongs to
# tamma-brain. This script only checks that it is there.
#
#   VPS_TARGET, VPS_PORT, VPS_KEY_FILE, VPS_DEPLOY_PATH   the server
#   CLOUDFLARE_API_TOKEN, CLOUDFLARE_ACCOUNT_ID           used by wrangler, here only
#   GH_TOKEN                                              reads tamma-brain's public workflow runs
#   ROTATE=true                                           bring in a new key
#   RELAY_URL, RELAY_WAIT, LITE_WAIT, LITE_POLL           for the test
#
# Keys pass through on stdin and are masked. They are never in argv or a file.
set -euo pipefail
cd "$(dirname "$0")"

WORKER=tamma-brain-lite
RELAY_URL="${RELAY_URL:-https://brain.tamma.dev/v1/lite/flow-store}"
WRANGLER=(npx --yes wrangler@4.169.1)
LITE_RUNS="repos/Tam-ma/tamma-brain/actions/workflows/deploy-lite.yml/runs?per_page=100"
gh_token="${GH_TOKEN:-}"
unset GH_TOKEN # Only `gh` gets it.

server() {
  env -u CLOUDFLARE_API_TOKEN -u CLOUDFLARE_ACCOUNT_ID \
    ssh -i "$VPS_KEY_FILE" -p "${VPS_PORT:-22}" "$VPS_TARGET" \
    bash -s -- "$(printf '%q' "$VPS_DEPLOY_PATH")" "$@" < flow-relay-api-key-server.sh
}

# has NAME...: whether the Worker has all these secrets. Names only: values cannot be read.
has() {
  local names name
  names="$("${WRANGLER[@]}" secret list --name "$WORKER" --format json </dev/null | jq -r '.[].name')" || return 1
  for name in "$@"; do
    grep -qxF "$name" <<<"$names" || { echo "::warning::$WORKER has no secret $name" >&2; return 1; }
  done
}

# Waits until no Lite deploy is queued or running: a deploy or rollback that
# overlaps the write could undo it. At most LITE_WAIT seconds for the whole run.
wait_for_lite() {
  local open
  while true; do
    open="$(GH_TOKEN="$gh_token" gh api "$LITE_RUNS" \
      | jq -e 'if (.workflow_runs | type) == "array" then [.workflow_runs[] | select(.status != "completed")] | length else error("no runs") end')" \
      && [[ "$open" =~ ^[0-9]+$ ]] \
      || { echo "::error::Could not read tamma-brain's Lite deploy runs; the Worker was not written." >&2; exit 1; }
    [ "$open" -gt 0 ] || return 0
    if [ "$SECONDS" -ge "$lite_until" ]; then
      echo "::error::A Lite deploy in tamma-brain is still queued or running; the Worker was not written. Run this again when it is done." >&2
      exit 1
    fi
    echo "Waiting for $open Lite deploy run(s) in tamma-brain."
    sleep "${LITE_POLL:-15}"
  done
}
lite_until=$((SECONDS + ${LITE_WAIT:-600}))
wait_for_lite

# Also shows the Worker exists: `secret put` would make an empty one.
has FLOW_RELAY_KEYS || { echo "::error::$WORKER is not ready for a relay key; nothing was changed." >&2; exit 1; }

args=(prepare)
if [ "${ROTATE:-}" = true ]; then args+=(rotate); fi
keys="$(server "${args[@]}")"
while IFS= read -r line; do echo "::add-mask::${line#*:}"; done <<<"$keys"
newest="$(head -1 <<<"$keys")"
printf '%s\n' "$keys" | bash flow-relay-api-key-server.sh . verify

# No restore after a failed probe: the list always has the key the API uses, so
# that one keeps working, and the next run brings in the same new key again.
try() {
  wait_for_lite # Again: one may have started since.
  printf '%s' "${keys//$'\n'/,}" | "${WRANGLER[@]}" secret put FLOW_RELAY_API_KEYS --name "$WORKER" >/dev/null || return 1
  has FLOW_RELAY_API_KEYS FLOW_RELAY_KEYS || return 1
  printf '%s' "$newest" | env -u CLOUDFLARE_API_TOKEN -u CLOUDFLARE_ACCOUNT_ID \
    python3 -I flow-relay-probe.py "$RELAY_URL" "${RELAY_WAIT:-60}"
}
if ! try; then
  echo "::warning::The relay did not take the key; trying once more." >&2
  try || { echo "::error::The relay does not take the API's key. The API keeps the key it has." >&2; exit 1; }
fi
server commit
echo "The relay takes key ${newest%%:*}. The next deploy gives it to the API."
