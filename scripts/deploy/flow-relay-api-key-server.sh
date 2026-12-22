#!/usr/bin/env bash
# The server's part of the API's flow relay key. Run there by the deploy
# (`ssh ... bash -s -- <deploy path> <command> < this file`).
#
# <deploy path>/flow-relay-api-keys (0600): one `<key id>:<32 bytes base64url>`
# per line, at most two. The first is the API's; the second, after a rotation,
# is the one a running API may still use until the next deploy.
#
#   prepare [rotate]  makes a key when there is none (or on rotate) and prints
#                     the Worker's list, newest first
#   commit            keeps the new key, once the relay has accepted it
#   check             fails when there is no key
#   env               adds the API's key to .env.new and makes that the .env
#   verify            fails when the list on stdin breaks the relay's rules
#                     (flow-relay-api-key.sh runs this one, in the job)
#
# Only `prepare` prints keys, and only for the pipe that sets the Worker.
set -euo pipefail
umask 077
cd "$1"
keys=flow-relay-api-keys
bad() { echo "::error::$1" >&2; exit 1; }

# The relay's own rules (docs/LITE-CLOUDFLARE.md in tamma-brain). It serves
# nobody, the Brain cells included, while a list breaks one: 1 or 2 keys, ids of
# at most 32 of [a-z0-9-] starting with `api-`, no id twice, keys of exactly 32
# bytes. The last of a key's 43 characters holds 4 bits, so only 16 are valid.
valid() {
  ! grep -qvE '^api-[a-z0-9-]{0,28}:[A-Za-z0-9_-]{42}[AEIMQUYcgkosw048]$' <<<"$1" \
    && [ "$(wc -l <<<"$1")" -le 2 ] \
    && [ -z "$(cut -d: -f1 <<<"$1" | sort | uniq -d)" ]
}

# The keys in a file, checked. A damaged file is never replaced: the API may
# hold its key.
read_keys() {
  local list
  list="$(cat "$1")"
  valid "$list" || bad "$1 on the server is damaged; nothing was changed."
  printf '%s\n' "$list"
}

case "${2:-}" in
prepare)
  current=""
  if [ -e "$keys" ]; then current="$(read_keys "$keys")"; fi
  if [ -e "$keys.new" ]; then
    # A run that stopped before the relay accepted its key: use it again.
    read_keys "$keys.new"
    exit 0
  fi
  if [ -n "$current" ] && [ "${3:-}" != rotate ]; then
    printf '%s\n' "$current"
    exit 0
  fi
  first="$(head -1 <<<"$current")"
  used="$(sed -n 's/^TAMMA_BRAIN_FLOWS_RELAY_KEY_ID=//p' .env 2>/dev/null || true)"
  if [ -n "$first" ] && [ -n "$used" ] && [ "$used" != "${first%%:*}" ]; then
    bad "The API still uses the key before the last rotation. Deploy first, then rotate."
  fi
  id="api-$(date -u +%Y%m%d-%H%M%S)-$(od -An -N2 -tx1 /dev/urandom | tr -d ' \n')"
  {
    printf '%s:%s\n' "$id" "$(head -c 32 /dev/urandom | base64 | tr '+/' '-_' | tr -d '=\n')"
    if [ -n "$first" ]; then printf '%s\n' "$first"; fi
  } > "$keys.tmp"
  mv "$keys.tmp" "$keys.new"
  read_keys "$keys.new"
  ;;
commit)
  if [ -e "$keys.new" ]; then mv "$keys.new" "$keys"; fi
  ;;
check | env)
  [ -e "$keys" ] || bad "The server has no flow relay key yet. Run the workflow 'Flow relay API key', then deploy."
  list="$(read_keys "$keys")"
  first="$(head -1 <<<"$list")"
  if [ "$2" = env ]; then
    printf 'TAMMA_BRAIN_FLOWS_RELAY_KEY_ID=%s\nTAMMA_BRAIN_FLOWS_RELAY_KEY=%s\n' "${first%%:*}" "${first#*:}" >> .env.new
    mv .env.new .env
  fi
  ;;
verify) valid "$(cat)" || bad "The key list breaks the relay's rules; the Worker was not changed." ;;
*) bad "unknown command" ;;
esac
