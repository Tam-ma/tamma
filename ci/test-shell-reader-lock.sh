#!/bin/bash
# Tests for apps/tamma-elsa/scripts/fetch-shell-reader.sh: an unpinned lock fetches
# nothing, and a malformed pin is refused before anything is downloaded.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
fetch="$here/apps/tamma-elsa/scripts/fetch-shell-reader.sh"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
fail=0
hex=$(printf 'a%.0s' $(seq 1 64))
HEX=$(printf 'A%.0s' $(seq 1 64))
url="https://github.com/Tam-ma/tamma-desktop/releases/download/v1.0.0/tamma-shell-reader-1.0.0-linux-x64.tar.gz"

expect() { # expect <ok|refused> <name> <lock text>
  printf '%s\n' "$3" > "$tmp/lock"
  rm -rf "$tmp/out"
  if (sh "$fetch" "$tmp/lock" "$tmp/out" linux-x64 >"$tmp/log" 2>&1); then got=ok; else got=refused; fi
  if [ "$got" != "$1" ]; then echo "FAIL: $2: expected $1, got $got"; cat "$tmp/log"; fail=1; fi
}

expect ok "unpinned" $'protocol=1\nversion='
[ -z "$(ls -A "$tmp/out")" ] || { echo "FAIL: unpinned fetched something"; fail=1; }
expect ok "the checked-in lock" "$(cat "$here/apps/tamma-elsa/shell-reader.lock")"
expect refused "wrong protocol" $'protocol=2\nversion='
expect refused "pinned with no keys" $'protocol=1\nversion=1.0.0'
expect refused "bad version" $'protocol=1\nversion=1.0;rm'
expect refused "not a desktop release" $'protocol=1\nversion=1.0.0\nlinux-x64.url=https://example.com/x.tar.gz\nlinux-x64.sha256='"$hex"$'\nlinux-x64.binary_sha256='"$hex"
expect refused "short hash" $'protocol=1\nversion=1.0.0\nlinux-x64.url='"$url"$'\nlinux-x64.sha256=abc\nlinux-x64.binary_sha256='"$hex"
expect refused "upper-case hash" $'protocol=1\nversion=1.0.0\nlinux-x64.url='"$url"$'\nlinux-x64.sha256='"$HEX"$'\nlinux-x64.binary_sha256='"$hex"

[ "$fail" = 0 ] && echo "shell-reader lock: all checks passed"
exit "$fail"
