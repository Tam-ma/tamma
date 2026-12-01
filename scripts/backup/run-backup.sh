#!/usr/bin/env bash
# Called by .github/workflows/backup.yml. For each artifact: dump + gzip +
# age-encrypt ON THE SERVER, stream the ciphertext here, upload it to R2, then
# download it again and compare sha256. Any failure fails the run.
#
# Needs: ~/.ssh/deploy_key, VPS_HOST, VPS_USER, VPS_SSH_PORT (optional),
# CLOUDFLARE_API_TOKEN, CLOUDFLARE_ACCOUNT_ID.
set -euo pipefail
cd "$(dirname "$0")/../.."

BUCKET=tamma-backups
WRANGLER=(npx --yes wrangler@4.85.0)
DATE=$(date -u +%F)
PREFIX="saas/$DATE"
RECIPIENT=$(tr -d '[:space:]' < ops/backup/age-recipient.txt)
OUT="${RUNNER_TEMP:-$(mktemp -d)}/backup"
mkdir -p "$OUT"

SSH=(ssh -i "$HOME/.ssh/deploy_key" -p "${VPS_SSH_PORT:-22}" -o BatchMode=yes -o ServerAliveInterval=30 "$VPS_USER@$VPS_HOST")

# name:kind:minimum-bytes
ARTIFACTS=(
  "postgres.sql.gz.age:postgres:2048"
  "rabbitmq-definitions.json.gz.age:rabbitmq:200"
  "chromadb.tar.gz.age:chromadb:200"
)

r2() { "${WRANGLER[@]}" r2 object "$@" --jurisdiction eu --remote; }
sha() { sha256sum "$1" | cut -d' ' -f1; }

manifest="$OUT/manifest.txt"
printf 'created=%s\nrecipient=%s\n' "$(date -u +%FT%TZ)" "$RECIPIENT" > "$manifest"

for entry in "${ARTIFACTS[@]}"; do
  IFS=: read -r name kind min <<<"$entry"
  file="$OUT/$name"
  echo "::group::$kind"
  "${SSH[@]}" "bash -s -- $kind $RECIPIENT" < scripts/backup/remote-dump.sh > "$file"

  size=$(stat -c %s "$file")
  if ! head -c 21 "$file" | grep -q '^age-encryption.org/v1'; then
    echo "::error::$name is not age ciphertext"; exit 1
  fi
  if [ "$size" -lt "$min" ]; then
    echo "::error::$name is only $size bytes (minimum $min)"; exit 1
  fi

  # `wrangler r2 object put` refuses objects over ~300 MiB. Warn well before.
  if [ "$size" -gt $((250 * 1024 * 1024)) ]; then
    echo "::warning::$name is $size bytes; wrangler uploads stop at ~300 MiB. Switch to the S3 API (see docs/runbooks/saas-backup-restore.md)."
  fi

  key="$BUCKET/$PREFIX/$name"
  r2 put "$key" --file "$file" --content-type application/octet-stream
  r2 get "$key" --file "$file.check"
  if [ "$(sha "$file")" != "$(sha "$file.check")" ]; then
    echo "::error::$name: uploaded object does not match ($(stat -c %s "$file.check") bytes vs $size)"; exit 1
  fi
  echo "$name size=$size sha256=$(sha "$file")" | tee -a "$manifest"
  echo "### $name — $size bytes" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
  rm -f "$file" "$file.check"
  echo "::endgroup::"
done

# Pointers for restores: the manifest (sizes + hashes, no secrets) and LATEST.
r2 put "$BUCKET/$PREFIX/manifest.txt" --file "$manifest" --content-type text/plain
printf '%s\n' "$DATE" > "$OUT/LATEST"
r2 put "$BUCKET/saas/LATEST" --file "$OUT/LATEST" --content-type text/plain
echo "Backup complete: r2://$BUCKET/$PREFIX/ (EU jurisdiction)"
