#!/bin/sh
# =============================================================================
# Tamma Docker Update Script
#
# Backs up the PostgreSQL database, pulls the latest images from GHCR,
# and restarts all services.
#
# The backup holds every user's personal data, so it is:
#   - written owner-read-only (umask 077) into BACKUP_DIR, never the cwd;
#   - deleted after BACKUP_KEEP_DAYS days (default 7), together with any
#     older backup-*.sql files this script used to leave in the cwd.
#
# Usage:
#   ./tamma-update.sh
#   BACKUP_DIR=/srv/backups BACKUP_KEEP_DAYS=3 ./tamma-update.sh
# =============================================================================
set -eu

BACKUP_DIR="${BACKUP_DIR:-./backups}"
BACKUP_KEEP_DAYS="${BACKUP_KEEP_DAYS:-7}"

case "$BACKUP_KEEP_DAYS" in
  ''|*[!0-9]*) echo "BACKUP_KEEP_DAYS must be a whole number of days" >&2; exit 1 ;;
esac

echo "Tamma Docker Update"
echo ""

# Backup Postgres data (owner-only file permissions)
echo "Creating Postgres backup in ${BACKUP_DIR}..."
umask 077
mkdir -p "$BACKUP_DIR"
backup_file="${BACKUP_DIR}/backup-$(date +%Y%m%d-%H%M%S).sql"
if ! docker compose exec -T postgres pg_dump -U "${POSTGRES_USER:-tamma}" "${POSTGRES_DB:-tamma}" > "$backup_file" 2>/dev/null; then
  rm -f "$backup_file"
  echo "Backup skipped (postgres not running)"
fi

# Delete backups older than the retention period (new location + legacy cwd)
echo "Deleting backups older than ${BACKUP_KEEP_DAYS} days..."
find "$BACKUP_DIR" -maxdepth 1 -type f -name 'backup-*.sql' -mtime +"$BACKUP_KEEP_DAYS" -print -exec rm -f {} \;
find . -maxdepth 1 -type f -name 'backup-*.sql' -mtime +"$BACKUP_KEEP_DAYS" -print -exec rm -f {} \;

# Pull latest images
echo "Pulling latest images..."
docker compose pull

# Restart services
echo "Restarting services..."
docker compose up -d

echo ""
echo "Update complete! Waiting for health checks..."
docker compose ps
