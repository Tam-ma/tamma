#!/usr/bin/env bash
# Daily Docker and backup cleanup cron job for Tamma VPS
# Install as root (journald and docker need it): sudo crontab -e → 0 3 * * * /opt/tamma/docker/cleanup-cron.sh >> /var/log/tamma-cleanup.log 2>&1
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
# are kept at most 30 days (privacy policy). journald enforces this itself via
# a drop-in (installed here, idempotently, so it also holds if this cron stops):
# MaxRetentionSec drops entries older than 30 days and MaxFileSec=1day rotates
# daily, so no active journal file keeps lines past the limit.
JOURNALD_DROPIN=/etc/systemd/journald.conf.d/30-tamma-retention.conf
JOURNALD_WANT='[Journal]
Storage=persistent
MaxRetentionSec=30day
MaxFileSec=1day
SystemMaxUse=500M'
# A marker records a restart still owed, so a failed restart is retried on
# the next run without removing the drop-in (journald would otherwise fall
# back to the distro defaults at its next start).
JOURNALD_RESTART_PENDING=/var/lib/tamma-journald-restart-pending
if [ "$(cat "$JOURNALD_DROPIN" 2>/dev/null)" != "$JOURNALD_WANT" ] || [ -e "$JOURNALD_RESTART_PENDING" ]; then
  if mkdir -p "$(dirname "$JOURNALD_DROPIN")" && printf '%s\n' "$JOURNALD_WANT" > "$JOURNALD_DROPIN"; then
    if systemctl restart systemd-journald; then
      rm -f "$JOURNALD_RESTART_PENDING"
      echo "Installed $JOURNALD_DROPIN"
    else
      touch "$JOURNALD_RESTART_PENDING"
      echo "WARNING: could not restart journald; will retry on the next run"
    fi
  else
    echo "WARNING: could not write $JOURNALD_DROPIN (run this script as root)"
  fi
fi
# Belt and braces: rotate the active file, then drop archives past 30 days.
journalctl --rotate || echo "WARNING: journald rotate failed"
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
