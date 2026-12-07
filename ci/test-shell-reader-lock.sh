#!/bin/bash
# Tests for apps/tamma-elsa/scripts/fetch-shell-reader.sh: an unpinned lock fetches
# nothing, a malformed pin is refused before anything is downloaded, and a download
# (from a stub curl) is installed only when both SHA-256s match a plain file.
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

# One grammar for the script and the API: spaces, odd keys and stray lines refuse the lock.
expect refused "spaces around =" $'protocol=1\nversion = 1.0.0'
expect refused "leading space" $'protocol=1\n  version=1.0.0'
expect refused "stray line" $'protocol=1\nversion=\nnonsense'
expect refused "space inside a value" $'protocol=1\nversion=1.0.0\nlinux-x64.url='"$url"$'\nlinux-x64.sha256='"${hex:0:32} ${hex:32}"$'\nlinux-x64.binary_sha256='"$hex"
expect refused "a key with _ for ." $'protocol=1\nversion=1.0.0\nlinux-x64.url='"$url"$'\nlinux-x64.sha256='"$hex"$'\nlinux-x64_binary_sha256='"$hex"
expect refused "a URL through .." $'protocol=1\nversion=1.0.0\nlinux-x64.url=https://github.com/Tam-ma/tamma-desktop/releases/download/../../../../x/y/releases/download/v1/a.tar.gz\nlinux-x64.sha256='"$hex"$'\nlinux-x64.binary_sha256='"$hex"
expect refused "a URL with a query" $'protocol=1\nversion=1.0.0\nlinux-x64.url='"$url"$'?x=1\nlinux-x64.sha256='"$hex"$'\nlinux-x64.binary_sha256='"$hex"

# Downloads, through a stub curl that serves $STUB_ASSET.
mkdir -p "$tmp/bin" "$tmp/pkg"
cat > "$tmp/bin/curl" <<'STUB'
#!/bin/sh
while [ $# -gt 0 ]; do case "$1" in -o) cp "$STUB_ASSET" "$2"; shift ;; esac; shift; done
STUB
chmod +x "$tmp/bin/curl"
sum() { sha256sum "$1" | cut -d' ' -f1; }
printf '#!/bin/sh\necho reader\n' > "$tmp/pkg/tamma-shell-reader"
tar -czf "$tmp/good.tar.gz" -C "$tmp/pkg" tamma-shell-reader
rm "$tmp/pkg/tamma-shell-reader"; ln -s /bin/sh "$tmp/pkg/tamma-shell-reader"
tar -czf "$tmp/link.tar.gz" -C "$tmp/pkg" tamma-shell-reader
printf '#!/bin/sh\necho reader\n' > "$tmp/plain"
pinned() { printf 'protocol=1\nversion=1.0.0\nlinux-x64.url=%s\nlinux-x64.sha256=%s\nlinux-x64.binary_sha256=%s' "$url" "$1" "$2"; }
fetched() { # fetched <ok|refused> <name> <asset> <asset sha> <binary sha>
  pinned "$4" "$5" > "$tmp/lock"; rm -rf "$tmp/out"
  if (PATH="$tmp/bin:$PATH" STUB_ASSET="$3" sh "$fetch" "$tmp/lock" "$tmp/out" linux-x64 >"$tmp/log" 2>&1); then got=ok; else got=refused; fi
  if [ "$got" != "$1" ]; then echo "FAIL: $2: expected $1, got $got"; cat "$tmp/log"; fail=1; fi
}
fetched ok "both hashes match" "$tmp/good.tar.gz" "$(sum "$tmp/good.tar.gz")" "$(sum "$tmp/plain")"
[ -x "$tmp/out/tamma-shell-reader" ] || { echo "FAIL: the reader was not installed"; fail=1; }
fetched refused "the asset's hash differs" "$tmp/good.tar.gz" "$hex" "$(sum "$tmp/plain")"
[ ! -e "$tmp/out/tamma-shell-reader" ] || { echo "FAIL: a refused asset was installed"; fail=1; }
fetched refused "the binary's hash differs" "$tmp/good.tar.gz" "$(sum "$tmp/good.tar.gz")" "$hex"
fetched refused "a symlink, not a file" "$tmp/link.tar.gz" "$(sum "$tmp/link.tar.gz")" "$(sum /bin/sh)"

[ "$fail" = 0 ] && echo "shell-reader lock: all checks passed"
exit "$fail"
