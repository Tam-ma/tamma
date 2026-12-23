#!/usr/bin/env bash
# Calls the API from inside the workflow engine's container, with the engine's own
# address and key, and prints only the HTTP status (204 = signed in, 000 = no answer).
# Usage: engine-api-check.sh <elsa-server container id>
set -uo pipefail
# curl reads the header from stdin, so the key is not in any process's arguments.
# shellcheck disable=SC2016
status=$(docker exec "$1" sh -c '
  printf "header = \"Authorization: Bearer %s\"\n" "$Tamma__ApiToken" \
    | curl -sS -K - -o /dev/null -w "%{http_code}" --max-time 5 "$Tamma__ApiUrl/api/engine/service-check"
' 2>/dev/null) || status="000"
printf '%s\n' "${status:-000}"
