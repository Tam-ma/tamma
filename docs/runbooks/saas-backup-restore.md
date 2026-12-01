# SaaS backups and restore

This covers the off-box, encrypted backups of the SaaS VPS (Postgres, RabbitMQ
definitions, ChromaDB) and how to restore production from them.

> This repository is public. Keep hostnames, IPs, account IDs and keys out of
> this file. They live in GitHub secrets and the team password manager.

## What is backed up

| Object (`r2://tamma-backups/saas/<yyyy-mm-dd>/`) | Contents |
|---|---|
| `postgres.sql.gz.age` | `pg_dumpall` of the postgres container: every database (`tamma`, `postgres`) and every role, with password hashes |
| `rabbitmq-definitions.json.gz.age` | `rabbitmqctl export_definitions`: users, vhosts, permissions, queues, exchanges, bindings. Messages are not backed up. |
| `chromadb.tar.gz.age` | `/data` of the ChromaDB container (the KB vector store) |
| `manifest.txt` | Size and sha256 of each object. Not secret. |
| `saas/LATEST` | Date of the newest complete set |

- **Not backed up, because it is rebuilt or regenerated:** `.env` (the deploy
  writes it from GitHub secrets), `secrets/*.pem` (GitHub secrets), Ollama
  models, OpenSearch logs, the engine workdir.
- **Schedule:** nightly at 02:17 UTC (`.github/workflows/backup.yml`). The
  on-server 7-day dumps are separate and still apply.
- **Encryption:** each object is gzipped and then encrypted **on the server**
  with [age](https://age-encryption.org) to the public key in
  `ops/backup/age-recipient.txt`. Only ciphertext leaves the server.
- **Private key:** only in the GitHub secret `BACKUP_AGE_PRIVATE_KEY`
  (environment `production`), plus the offline copy the owner keeps. It is
  never put on the VPS.
- **Storage:** Cloudflare R2 bucket `tamma-backups`, EU jurisdiction. A bucket
  lifecycle rule deletes objects after 30 days.
- **Restore test:** every Monday, `.github/workflows/backup-restore-test.yml`
  restores the latest set into a throwaway Postgres on a GitHub runner and
  checks table and row counts. A red run means the backups are not trusted
  until someone fixes it.

## Before you restore

1. **Decide what you are restoring.** Production data is wiped and recreated
   on every deploy unless `TAMMA_PRESERVE_DB=1` is set (see the startup
   migration block in `Tamma.Api/Program.cs`). A restore is only durable if
   the next deploy preserves the database.
2. **Take a fresh backup of the current state first.** Run the *Backup
   (SaaS VPS)* workflow by hand. The objects for that day are overwritten, so
   if you need today's earlier set, copy it to another key first.
3. **Run the restore test** against the set you plan to use:
   *Backup restore test* → `backup_date=<yyyy-mm-dd>`.

## Restore production

Run everything from a trusted workstation that has `age`, `npx` and SSH access
to the VPS. The private key and the decrypted data stay on the workstation:
each backup is decrypted locally and **streamed over SSH straight into the
container**, so no plaintext file is written on either machine and the key
never reaches the server.

### 1. Download and verify

```bash
set -euo pipefail
DATE=2026-12-01                     # the set to restore
umask 077; W=$(mktemp -d)           # delete with: rm -rf "$W"  (after step 3)
export CLOUDFLARE_API_TOKEN=... CLOUDFLARE_ACCOUNT_ID=...   # from the password manager

for f in manifest.txt postgres.sql.gz.age rabbitmq-definitions.json.gz.age chromadb.tar.gz.age; do
  npx --yes wrangler@4.85.0 r2 object get "tamma-backups/saas/$DATE/$f" --file "$W/$f" --jurisdiction eu --remote
done
( cd "$W" && for f in *.age; do
    grep -q "^$f .*sha256=$(shasum -a 256 "$f" | cut -d' ' -f1)" manifest.txt || { echo "$f: hash mismatch"; exit 1; }
  done )

# Save the private key from the password manager to "$W/key"
# (an editor or `pbpaste > "$W/key"`, never an argv or shell history).
VPS=root@<vps-host>                 # from the password manager
DC='cd /opt/tamma/docker && docker compose -f docker-compose.yml -f docker-compose.prod.yml -f docker-compose.images.yml --env-file ../.env'
cid() { ssh "$VPS" "docker ps -q --filter label=com.docker.compose.service=$1"; }
```

### 2. Stop writers and turn off the startup wipe

The API wipes Tamma tables on start unless `TAMMA_PRESERVE_DB=1` (see the
startup migration block in `Tamma.Api/Program.cs`). Compose passes it through
from `.env`.

```bash
ssh "$VPS" "$DC stop tamma-api elsa-server tamma-engine"
ssh "$VPS" "grep -q '^TAMMA_PRESERVE_DB=1' /opt/tamma/.env || echo 'TAMMA_PRESERVE_DB=1' >> /opt/tamma/.env"
```

### 3. Restore

```bash
PG=$(cid postgres); RMQ=$(cid rabbitmq); CH=$(cid chromadb)

# Postgres. pg_dumpall output recreates the databases; drop the app database
# first. The roles already exist on the server, so drop the dump's CREATE ROLE
# lines (the ALTER ROLE lines that follow still restore attributes and password
# hashes) and stop at the first real error.
ssh "$VPS" "docker exec $PG psql -U tamma -d postgres -v ON_ERROR_STOP=1 -c 'DROP DATABASE IF EXISTS tamma WITH (FORCE)'"
age -d -i "$W/key" "$W/postgres.sql.gz.age" | gunzip | sed '/^CREATE ROLE [a-z_]*;$/d' \
  | ssh "$VPS" "docker exec -i $PG psql -U tamma -d postgres -v ON_ERROR_STOP=1 -q -o /dev/null"
# If tamma_app's password changed since the backup, set it again from the
# TAMMA_APP_DB_PASSWORD secret (ALTER ROLE ... PASSWORD, sent on stdin).

# RabbitMQ definitions.
age -d -i "$W/key" "$W/rabbitmq-definitions.json.gz.age" | gunzip \
  | ssh "$VPS" "docker exec -i $RMQ rabbitmqctl import_definitions -"

# ChromaDB (persists to /data inside the container).
age -d -i "$W/key" "$W/chromadb.tar.gz.age" | gunzip \
  | ssh "$VPS" "docker exec -i $CH sh -c 'rm -rf /data/* && tar -C /data -xf -'"
ssh "$VPS" "$DC restart chromadb"

rm -rf "$W"
```

### 4. Start and check

```bash
ssh "$VPS" "$DC up -d tamma-api elsa-server tamma-engine"
curl -fsS https://api.tamma.dev/health   # expect: Healthy
```

**Before the next deploy:** the deploy rewrites `.env` from
`scripts/deploy/render-prod-env.sh`, which does not write `TAMMA_PRESERVE_DB`.
The next deploy will therefore wipe the restored data again. If the restored
data must survive, add `TAMMA_PRESERVE_DB=1` to the render script first.

## If the backup workflow fails

- **`expected one running <service> container`**: the stack is down or
  half-deployed. Fix the deploy first, then re-run the backup.
- **`is not age ciphertext` / `minimum` size**: the dump failed on the server.
  The job log shows the server's stderr above the error.
- **`uploaded object does not match`**: R2 upload problem. Re-run. If it
  repeats, check the Cloudflare API token's R2 permissions.
- **Size warning (over 250 MiB)**: `wrangler r2 object put` stops at about
  300 MiB. Before a backup reaches that, switch the upload and download to the
  S3 API (for example `aws s3 cp` against the R2 endpoint, with an R2 access
  key).
- **Rotating the age key:** generate a new pair, update
  `ops/backup/age-recipient.txt` and `BACKUP_AGE_PRIVATE_KEY` together, and
  keep the old private key until every object encrypted with it has expired
  (30 days).
