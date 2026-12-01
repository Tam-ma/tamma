#!/usr/bin/env bash
# Called by .github/workflows/backup-restore-test.yml. Downloads the latest
# SaaS backup from R2, checks it against its manifest, decrypts it, restores
# the Postgres dump into a THROWAWAY container on this runner and runs sanity
# queries. It never connects to production.
#
# Needs: BACKUP_AGE_PRIVATE_KEY, CLOUDFLARE_API_TOKEN, CLOUDFLARE_ACCOUNT_ID,
# and the `age` binary. Optional: BACKUP_DATE (yyyy-mm-dd) to test an older set.
set -euo pipefail

BUCKET=tamma-backups
WRANGLER=(npx --yes wrangler@4.85.0)
WORK="${RUNNER_TEMP:-$(mktemp -d)}/restore-test"
CONTAINER="tamma-restore-test-$$"
mkdir -p "$WORK"
umask 077

KEY_FILE="$WORK/age.key"
cleanup() {
  rm -f "$KEY_FILE"
  docker rm -f "$CONTAINER" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

r2get() { "${WRANGLER[@]}" r2 object get "$BUCKET/$1" --file "$2" --jurisdiction eu --remote; }
fail() { echo "::error::$*"; exit 1; }

if [ -z "${BACKUP_DATE:-}" ]; then
  r2get saas/LATEST "$WORK/LATEST"
  BACKUP_DATE=$(tr -d '[:space:]' < "$WORK/LATEST")
fi
[[ "$BACKUP_DATE" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] || fail "bad backup date '$BACKUP_DATE'"
echo "Testing backup set saas/$BACKUP_DATE"

r2get "saas/$BACKUP_DATE/manifest.txt" "$WORK/manifest.txt"
cat "$WORK/manifest.txt"

[ -n "${BACKUP_AGE_PRIVATE_KEY:-}" ] || fail "BACKUP_AGE_PRIVATE_KEY is not set"
printf '%s\n' "$BACKUP_AGE_PRIVATE_KEY" > "$KEY_FILE"

# Download, verify against the manifest, decrypt every artifact.
for name in postgres.sql.gz.age rabbitmq-definitions.json.gz.age chromadb.tar.gz.age; do
  f="$WORK/$name"
  r2get "saas/$BACKUP_DATE/$name" "$f"
  want=$(grep "^$name " "$WORK/manifest.txt" | sed -E 's/.*sha256=([0-9a-f]+).*/\1/')
  [ -n "$want" ] || fail "$name missing from manifest"
  [ "$(sha256sum "$f" | cut -d' ' -f1)" = "$want" ] || fail "$name sha256 does not match manifest"
  age -d -i "$KEY_FILE" "$f" | gunzip > "${f%.gz.age}" || fail "$name failed to decrypt/decompress"
  echo "$name: $(stat -c %s "$f") bytes encrypted -> $(stat -c %s "${f%.gz.age}") bytes plain"
done
rm -f "$KEY_FILE"

jq -e '.users | length > 0' "$WORK/rabbitmq-definitions.json" >/dev/null || fail "rabbitmq definitions have no users"
tar -tf "$WORK/chromadb.tar" > "$WORK/chromadb.list" || fail "chromadb archive is not a valid tar"
grep -q "chroma.sqlite3" "$WORK/chromadb.list" || fail "chromadb archive has no chroma.sqlite3"
echo "rabbitmq: $(jq '.users|length' "$WORK/rabbitmq-definitions.json") users, $(jq '.queues|length' "$WORK/rabbitmq-definitions.json") queues; chromadb: $(wc -l < "$WORK/chromadb.list") entries"

# Restore into a throwaway Postgres (same major version as production).
docker run -d --name "$CONTAINER" -e POSTGRES_PASSWORD="$(openssl rand -hex 16)" postgres:17-alpine >/dev/null
for _ in $(seq 1 60); do
  docker exec "$CONTAINER" pg_isready -U postgres -q && break
  sleep 1
done
docker exec "$CONTAINER" pg_isready -U postgres -q || fail "throwaway postgres did not start"
# Wait for the image's init restart to finish.
sleep 3
docker exec "$CONTAINER" pg_isready -U postgres -q || sleep 5

# This repo is public, so its Actions logs are too. psql error output can quote
# row data (COPY context, key DETAIL), so keep it in a file and print only the
# terse first line, which names the failing statement type, not the data.
if ! docker exec -i "$CONTAINER" psql -U postgres -v ON_ERROR_STOP=1 -v VERBOSITY=terse -q -o /dev/null \
     < "$WORK/postgres.sql" 2> "$WORK/restore.err"; then
  fail "restore of postgres.sql failed: $(head -1 "$WORK/restore.err" | cut -c1-120)"
fi

q() { docker exec "$CONTAINER" psql -U postgres -d "$1" -Atc "$2"; }

echo "--- databases"
q postgres "SELECT datname FROM pg_database WHERE NOT datistemplate ORDER BY 1"
q postgres "SELECT 1 FROM pg_database WHERE datname='tamma'" | grep -q 1 || fail "database tamma missing"

tables=$(q tamma "SELECT count(*) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema')")
echo "tamma: $tables tables"
[ "$tables" -ge 50 ] || fail "only $tables tables restored (expected >= 50)"

echo "--- row counts"
summary="${GITHUB_STEP_SUMMARY:-/dev/null}"
echo "| table | rows |" >> "$summary"; echo "|---|---|" >> "$summary"
for t in '"tamma"."__ControlPlaneMigrationsHistory"' tamma.tenants tamma.users tamma.plans tamma.tenant_databases '"Elsa"."WorkflowDefinitions"' '"Elsa"."__EFMigrationsHistory"'; do
  n=$(q tamma "SELECT count(*) FROM $t" 2>/dev/null) || fail "table $t missing"
  echo "$t: $n"
  echo "| $t | $n |" >> "$summary"
done
[ "$(q tamma 'SELECT count(*) FROM "tamma"."__ControlPlaneMigrationsHistory"')" -gt 0 ] || fail "no control-plane migrations recorded"
[ "$(q tamma 'SELECT count(*) FROM "Elsa"."WorkflowDefinitions"')" -gt 0 ] || fail "no Elsa workflow definitions"
[ "$(q tamma 'SELECT count(*) FROM tamma.plans')" -gt 0 ] || fail "no plans (startup seed missing)"

echo "Restore test passed for saas/$BACKUP_DATE"
