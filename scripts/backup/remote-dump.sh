#!/usr/bin/env bash
# Runs ON THE SaaS VPS, piped over ssh by scripts/backup/run-backup.sh:
#   ssh host "bash -s -- <kind> <age-recipient>" < remote-dump.sh > out.age
# Writes ONE gzipped, age-encrypted artifact to stdout. Plaintext never leaves
# the server and is never written to its disk. The server holds only the
# public recipient; the private key lives in GitHub (BACKUP_AGE_PRIVATE_KEY).
set -euo pipefail

kind="${1:?kind: postgres | rabbitmq | chromadb}"
recipient="${2:?age recipient}"
[[ "$recipient" =~ ^age1[0-9a-z]{58}$ ]] || { echo "invalid age recipient" >&2; exit 2; }

if ! command -v age >/dev/null 2>&1; then
  echo "installing age (Ubuntu package)" >&2
  DEBIAN_FRONTEND=noninteractive apt-get update -qq >&2
  DEBIAN_FRONTEND=noninteractive apt-get install -y -qq age >&2
fi

# Exactly one running container for a compose service, or fail.
container() {
  local ids
  ids=$(docker ps -q --filter "label=com.docker.compose.service=$1")
  [ "$(printf '%s\n' "$ids" | grep -c .)" -eq 1 ] || { echo "expected one running $1 container, got: ${ids:-none}" >&2; exit 3; }
  printf '%s' "$ids"
}

dump() {
  case "$kind" in
    postgres)
      # Every database + roles (with password hashes) in one plain-SQL stream.
      local c user
      c=$(container postgres)
      user=$(docker exec "$c" printenv POSTGRES_USER)
      docker exec "$c" pg_dumpall -U "$user"
      ;;
    rabbitmq)
      # Users, vhosts, permissions, queues, exchanges, bindings. Messages are
      # transient work items and are not backed up.
      docker exec "$(container rabbitmq)" rabbitmqctl -q export_definitions -
      ;;
    chromadb)
      # KB vector store. Rebuildable by re-indexing, but slow, so keep a copy.
      # Chroma 1.x persists to /data inside the container (the compose volume
      # is mounted at /chroma/chroma, which 1.x no longer uses), so archive
      # /data from the running container.
      docker exec "$(container chromadb)" tar -C /data -cf - .
      ;;
    *) echo "unknown kind: $kind" >&2; exit 2 ;;
  esac
}

dump | gzip -9 | age -r "$recipient"
