#!/bin/sh
# Fetch the shell reader pinned in shell-reader.lock into <out-dir>, checking both
# SHA-256s. With no version pinned it creates <out-dir> empty and succeeds.
# Usage: fetch-shell-reader.sh <lock-file> <out-dir> [platform]
set -eu
lock="$1"; out="$2"; platform="${3:-}"
mkdir -p "$out"

value() { sed -n "s/^$1=//p" "$lock" | tail -n 1 | tr -d '[:space:]'; }

[ "$(value protocol)" = "1" ] || { echo "shell-reader.lock: protocol must be 1" >&2; exit 1; }
version="$(value version)"
if [ -z "$version" ]; then
  echo "shell-reader.lock: no version pinned; nothing fetched"
  exit 0
fi
case "$version" in *[!0-9A-Za-z.+-]*) echo "shell-reader.lock: bad version '$version'" >&2; exit 1 ;; esac

if [ -z "$platform" ]; then
  case "$(uname -m)" in
    x86_64|amd64) platform=linux-x64 ;;
    aarch64|arm64) platform=linux-arm64 ;;
    *) echo "shell-reader: no asset for $(uname -m)" >&2; exit 1 ;;
  esac
fi
url="$(value "$platform.url")"; sha="$(value "$platform.sha256")"; bin_sha="$(value "$platform.binary_sha256")"
[ -n "$url" ] && [ -n "$sha" ] && [ -n "$bin_sha" ] || { echo "shell-reader.lock: $platform needs url, sha256 and binary_sha256" >&2; exit 1; }
case "$url" in https://github.com/Tam-ma/tamma-desktop/releases/download/*) ;; *) echo "shell-reader.lock: $platform.url must be a tamma-desktop release asset" >&2; exit 1 ;; esac
for h in "$sha" "$bin_sha"; do
  printf '%s' "$h" | grep -Eq '^[0-9a-f]{64}$' || { echo "shell-reader.lock: a SHA-256 must be 64 lower-case hex characters" >&2; exit 1; }
done

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --retry 3 -o "$tmp/asset.tar.gz" "$url"
echo "$sha  $tmp/asset.tar.gz" | sha256sum -c - >/dev/null || { echo "shell-reader: the asset's SHA-256 differs from the lock" >&2; exit 1; }
tar -xzf "$tmp/asset.tar.gz" -C "$tmp" tamma-shell-reader
echo "$bin_sha  $tmp/tamma-shell-reader" | sha256sum -c - >/dev/null || { echo "shell-reader: the binary's SHA-256 differs from the lock" >&2; exit 1; }
install -m 0755 "$tmp/tamma-shell-reader" "$out/tamma-shell-reader"
echo "shell-reader: $version ($platform) fetched and checked"
