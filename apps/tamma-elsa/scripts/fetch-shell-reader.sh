#!/bin/sh
# Fetch the shell reader pinned in shell-reader.lock into <out-dir>, checking both
# SHA-256s. With no version pinned it creates <out-dir> empty and succeeds.
# Usage: fetch-shell-reader.sh <lock-file> <out-dir> [platform]
#
# The lock's grammar (the API's ShellReaderLock.Parse reads the same): each line is
# empty, a comment starting with '#', or key=value with key [a-z0-9._-]+ and value
# [A-Za-z0-9.:/_+-]*, with no spaces anywhere. Any other line refuses the whole lock.
set -eu
lock="$1"; out="$2"; platform="${3:-}"
mkdir -p "$out"

bad="$(grep -nEv '^(#.*|[a-z0-9._-]+=[A-Za-z0-9.:/_+-]*)?$' "$lock" || true)"
[ -z "$bad" ] || { echo "shell-reader.lock: a line is not key=value (no spaces): $bad" >&2; exit 1; }

# The last value of exactly this key.
value() { awk -v k="$1" 'index($0, "=") > 0 && substr($0, 1, index($0, "=") - 1) == k { v = substr($0, index($0, "=") + 1) } END { print v }' "$lock"; }

[ "$(value protocol)" = "1" ] || { echo "shell-reader.lock: protocol must be 1" >&2; exit 1; }
version="$(value version)"
if [ -z "$version" ]; then
  echo "shell-reader.lock: no version pinned; nothing fetched"
  exit 0
fi
printf '%s' "$version" | grep -Eq '^[0-9A-Za-z][0-9A-Za-z.+-]*$' || { echo "shell-reader.lock: bad version '$version'" >&2; exit 1; }

if [ -z "$platform" ]; then
  case "$(uname -m)" in
    x86_64|amd64) platform=linux-x64 ;;
    aarch64|arm64) platform=linux-arm64 ;;
    *) echo "shell-reader: no asset for $(uname -m)" >&2; exit 1 ;;
  esac
fi
url="$(value "$platform.url")"; sha="$(value "$platform.sha256")"; bin_sha="$(value "$platform.binary_sha256")"
[ -n "$url" ] && [ -n "$sha" ] && [ -n "$bin_sha" ] || { echo "shell-reader.lock: $platform needs url, sha256 and binary_sha256" >&2; exit 1; }
# Exactly a tamma-desktop release asset: one tag segment, one file name, no '..'.
case "$url" in *..*) echo "shell-reader.lock: $platform.url must not hold '..'" >&2; exit 1 ;; esac
printf '%s' "$url" | grep -Eq '^https://github\.com/Tam-ma/tamma-desktop/releases/download/[A-Za-z0-9._+-]+/[A-Za-z0-9._+-]+\.tar\.gz$' \
  || { echo "shell-reader.lock: $platform.url must be a tamma-desktop release asset" >&2; exit 1; }
for h in "$sha" "$bin_sha"; do
  printf '%s' "$h" | grep -Eq '^[0-9a-f]{64}$' || { echo "shell-reader.lock: a SHA-256 must be 64 lower-case hex characters" >&2; exit 1; }
done

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --proto '=https' --proto-redir '=https' --retry 3 -o "$tmp/asset.tar.gz" "$url"
echo "$sha  $tmp/asset.tar.gz" | sha256sum -c - >/dev/null || { echo "shell-reader: the asset's SHA-256 differs from the lock" >&2; exit 1; }
mkdir "$tmp/x"
tar -xzf "$tmp/asset.tar.gz" -C "$tmp/x" tamma-shell-reader
[ -f "$tmp/x/tamma-shell-reader" ] && [ ! -L "$tmp/x/tamma-shell-reader" ] || { echo "shell-reader: the asset holds no plain tamma-shell-reader file" >&2; exit 1; }
echo "$bin_sha  $tmp/x/tamma-shell-reader" | sha256sum -c - >/dev/null || { echo "shell-reader: the binary's SHA-256 differs from the lock" >&2; exit 1; }
install -m 0755 "$tmp/x/tamma-shell-reader" "$out/tamma-shell-reader"
echo "shell-reader: $version ($platform) fetched and checked"
