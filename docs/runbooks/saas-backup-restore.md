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

Do this from a trusted workstation that has `age`, `wrangler`
(`npx wrangler@4.85.0`) and SSH access to the VPS. The private key is
needed on the workstation only, and only for the duration of the restore.

```bash
set -euo pipefail
DATE=2026-12-01                     # the set to restore
umask 077; W=$(mktemp -d); trap 'rm -rf "$W"' EXIT
export CLOUDFLARE_API_TOKEN=... CLOUDFLARE_ACCOUNT_ID=...   # from the password manager

for f in manifest.txt postgres.sql.gz.age rabbitmq-definitions.json.gz.age chromadb.tar.gz.age; do
  npx wrangler@4.85.0 r2 object get "tamma-backups/saas/$DATE/$f" --file "$W/$f" --jurisdiction eu --remote
done
( cd "$W" && for f in *.age; do
    grep -q "^$f .*sha256=$(shasum -a 256 "$f" | cut -d' ' -f1)" manifest.txt || { echo "$f: hash mismatch"; exit 1; }
  done )

# Paste the private key from the password manager into $W/key (never into shell history).
age -d -i "$W/key" "$W/postgres.sql.gz.age" | gunzip > "$W/postgres.sql"
age -d -i "$W/key" "$W/rabbitmq-definitions.json.gz.age" | gunzip > "$W/rabbitmq.json"
age -d -i "$W/key" "$W/chromadb.tar.gz.age" | gunzip > "$W/chromadb.tar"
rm -f "$W/key"
```

On the VPS (deploy path `/opt/tamma`, compose project in `docker/`):

```bash
cd /opt/tamma/docker
C='docker compose -f docker-compose.yml -f docker-compose.prod.yml -f docker-compose.images.yml --env-file ../.env'

# 1. Stop everything that writes to Postgres.
$C stop tamma-api elsa-server tamma-engine

# 2. Replace the databases. pg_dumpall output recreates roles and databases;
#    drop the app database first so CREATE DATABASE succeeds.
PG=$(docker ps -q --filter label=com.docker.compose.service=postgres)
docker exec "$PG" psql -U tamma -d postgres -c 'DROP DATABASE IF EXISTS tamma WITH (FORCE)'
docker exec -i "$PG" psql -U tamma -d postgres < postgres.sql   # "role tamma already exists" is expected
#    The restored roles keep their old password hashes. If tamma_app's password
#    changed since the backup, set it again from TAMMA_APP_DB_PASSWORD:
#    ALTER ROLE tamma_app PASSWORD '...' (send it on stdin, not argv).

# 3. RabbitMQ definitions.
RMQ=$(docker ps -q --filter label=com.docker.compose.service=rabbitmq)
docker exec -i "$RMQ" rabbitmqctl import_definitions - < rabbitmq.json

# 4. ChromaDB.
CH=$(docker ps -q --filter label=com.docker.compose.service=chromadb)
docker exec -i "$CH" sh -c 'rm -rf /data/* && tar -C /data -xf -' < chromadb.tar
$C restart chromadb

# 5. Start the app WITHOUT the startup wipe, then check health.
grep -q '^TAMMA_PRESERVE_DB=1' ../.env || echo 'TAMMA_PRESERVE_DB=1' >> ../.env
$C up -d tamma-api elsa-server tamma-engine
curl -fsS https://api.tamma.dev/health   # expect: Healthy

# 6. Delete the plaintext copies.
shred -u postgres.sql rabbitmq.json chromadb.tar 2>/dev/null || rm -f postgres.sql rabbitmq.json chromadb.tar
```

`render-prod-env.sh` does not write `TAMMA_PRESERVE_DB`, so the next deploy
rewrites `.env` without it and wipes again. Add it to the render script before
the next deploy if the restored data must survive.

## If the backup workflow fails

- **`expected one running <service> container`**: the stack is down or
  half-deployed. Fix the deploy first, then re-run the backup.
- **`is not age ciphertext` / `minimum` size**: the dump failed on the server.
  The job log shows the server's stderr above the error.
- **`uploaded object does not match`**: R2 upload problem. Re-run. If it
  repeats, check the Cloudflare API token's R2 permissions.
- **Rotating the age key:** generate a new pair, update
  `ops/backup/age-recipient.txt` and `BACKUP_AGE_PRIVATE_KEY` together, and
  keep the old private key until every object encrypted with it has expired
  (30 days).
