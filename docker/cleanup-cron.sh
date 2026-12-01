#!/usr/bin/env bash
# Daily Docker and backup cleanup cron job for Tamma VPS
# Install: crontab -e → 0 3 * * * /opt/tamma/docker/cleanup-cron.sh >> /var/log/tamma-cleanup.log 2>&1
set -e

echo "=== Tamma cleanup $(date -Is) ==="

# Remove images not used in the last 7 days
docker image prune -a --filter 'until=168h' -f 2>/dev/null || true

# Remove dangling build cache
docker builder prune -a --filter 'until=168h' -f 2>/dev/null || true

# Remove unused volumes (not attached to any container)
docker volume prune -f 2>/dev/null || true

# Remove stopped containers
docker container prune -f 2>/dev/null || true

# Delete database backups older than BACKUP_KEEP_DAYS (default 7). They hold
# every user's personal data; this keeps the retention promise even when the
# scripts that create them (volume-reset workflow, tamma-update.sh) don't run
# again. Install this script daily, not weekly, for a 7-day bound.
BACKUP_KEEP_DAYS="${BACKUP_KEEP_DAYS:-7}"
for dir in /opt/tamma/backups /opt/tamma/docker; do
  if [ -d "$dir" ]; then
    find "$dir" -type f \( -name 'backup-*.sql' -o -name 'pg-dumpall-*.sql.gz' -o -name 'pg-data-*.tar.gz' -o -name 'chroma-data-*.tar.gz' \) \
      -mmin +$((BACKUP_KEEP_DAYS * 1440)) -print -delete \
      || echo "WARNING: could not prune backups in $dir"
  fi
done

# Service logs (journald, incl. every container's stdout/stderr in production)
# are kept at most 30 days (privacy policy), and at most 500MB.
journalctl --vacuum-time=30d --vacuum-size=500M || echo "WARNING: journald vacuum failed"

# Report
USAGE=$(df / --output=pcent | tail -1 | tr -d ' %')
echo "Disk usage after cleanup: ${USAGE}%"

if [ "$USAGE" -gt 80 ]; then
  echo "WARNING: Disk usage still above 80%"
  df -h /
  du -sh /var/lib/docker/ /var/lib/containerd/ /var/log/ 2>/dev/null
fi

echo "=== Done ==="
