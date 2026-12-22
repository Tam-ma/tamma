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
#   ROTATE=true                                           bring in a new key
#   RELAY_URL, RELAY_WAIT                                 for the test
#
# Keys pass through on stdin and are masked. They are never in argv or a file.
set -euo pipefail
cd "$(dirname "$0")"

WORKER=tamma-brain-lite
RELAY_URL="${RELAY_URL:-https://brain.tamma.dev/v1/lite/flow-store}"
WRANGLER=(npx --yes wrangler@4.169.1)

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

# Also shows the Worker exists: `secret put` would make an empty one.
has FLOW_RELAY_KEYS || { echo "::error::$WORKER is not ready for a relay key; nothing was changed." >&2; exit 1; }

args=(prepare)
if [ "${ROTATE:-}" = true ]; then args+=(rotate); fi
keys="$(server "${args[@]}")"
while IFS= read -r line; do echo "::add-mask::${line#*:}"; done <<<"$keys"
newest="$(head -1 <<<"$keys")"

try() {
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
