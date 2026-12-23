#!/usr/bin/env bash
# Renders the SaaS VPS `.env` (read by docker compose via --env-file) from
# environment variables of the same name, and writes it to the path in $1.
#
# Both deploy workflows (deploy.yml and docker-publish.yml) call this script,
# so they always write the same set of variables. ci/check-deploy-env.sh fails
# CI when a compose file requires a variable (`${VAR:?...}`) this script does
# not write, or when a deploy workflow does not pass one of these inputs.
#
# The script validates every value BEFORE writing anything, so a missing secret
# fails the deploy without touching the server's existing .env.
#
# Usage:
#   render-prod-env.sh <output-file>   # validate + write
#   render-prod-env.sh --keys          # print every key of the server's .env (for CI)
#   render-prod-env.sh --inputs        # print the env vars it reads (for CI)
#   render-prod-env.sh --fixed         # print the fixed KEY=value lines it writes (for CI)
set -euo pipefail

# Must be non-empty.
REQUIRED=(
  POSTGRES_PASSWORD
  GITHUB_APP_ID
  GITHUB_WEBHOOK_SECRET
  GITHUB_OAUTH_CLIENT_ID
  GITHUB_OAUTH_CLIENT_SECRET
  JWT_SECRET
  OAUTH2_PROXY_COOKIE_SECRET
  ELSA_SIGNING_KEY
  ELSA_ADMIN_PASSWORD
  ELSA_ADMIN_API_KEY
  TAMMA_CONTROL_PLANE_CONNECTION_STRING
  CRANL_ENCRYPTION_KEY
  TAMMA_SECRET_STORE_KEK_PRIMARY
  TAMMA_APP_DB_PASSWORD
)

# May be empty (the compose files default them).
OPTIONAL=(
  TAMMA_GITHUB_INSTALLATION_ID
  TAMMA_GITHUB_OWNER
  TAMMA_GITHUB_REPO
  ANTHROPIC_API_KEY
)

# Same for every production deploy.
FIXED=(
  "API_BASE_URL=https://api.tamma.dev"
  "DASHBOARD_URL=https://admin.tamma.dev"
  "CUSTOMER_DASHBOARD_URL=https://dash.tamma.dev"
  "DASHBOARD_ADDITIONAL_ORIGINS=https://app.tamma.dev"
  # The runner channel: each dispatched run's agent asks the tenant's Orchestrator
  # over it before every tool call, instead of running with bypassPermissions.
  # nginx routes /api/runner/channel on api.tamma.dev with the WebSocket upgrade.
  "TAMMA_RUNNER_CHANNEL_URL=https://api.tamma.dev"
  # The signed flow store the API reads its prompts from (the Brain cells' setting).
  "TAMMA_BRAIN_FLOWS_RELAY_URL=https://brain.tamma.dev/v1/lite/flow-store"
)

# Not in the rendered file: made and kept on the server, which adds them to its
# .env (flow-relay-api-key-server.sh env).
ON_SERVER=(
  TAMMA_BRAIN_FLOWS_RELAY_KEY_ID
  TAMMA_BRAIN_FLOWS_RELAY_KEY
)

# Derived from the secrets above, so no extra GitHub secret is needed.
#   INTELLIGENCE_SERVICE_TOKEN: the shared secret the API sends to the
#   intelligence sidecar (HMAC-SHA256 of a fixed label under JWT_SECRET).
#   TAMMA_ENGINE_API_KEY: the key the workflow engine signs in to the API with
#   (tamma_sk_ and an HMAC of its own label).
DERIVED=(
  INTELLIGENCE_SERVICE_TOKEN
  TAMMA_ENGINE_API_KEY
)

case "${1:-}" in
  --keys)
    printf '%s\n' "${REQUIRED[@]}" "${OPTIONAL[@]}" "${DERIVED[@]}" "${ON_SERVER[@]}"
    for kv in "${FIXED[@]}"; do printf '%s\n' "${kv%%=*}"; done
    exit 0
    ;;
  --inputs)
    printf '%s\n' "${REQUIRED[@]}" "${OPTIONAL[@]}"
    exit 0
    ;;
  --fixed)
    printf '%s\n' "${FIXED[@]}"
    exit 0
    ;;
  ''|-*)
    echo "usage: $0 <output-file> | --keys | --inputs | --fixed" >&2
    exit 2
    ;;
esac

out="$1"
errors=()

for k in "${REQUIRED[@]}"; do
  [ -n "${!k:-}" ] || errors+=("$k is missing or empty")
done
for k in "${REQUIRED[@]}" "${OPTIONAL[@]}"; do
  case "${!k:-}" in
    *$'\n'*|*$'\r'*) errors+=("$k contains a newline") ;;
    # docker compose expands $NAME in unquoted .env values, silently
    # corrupting the secret. Refuse rather than deploy a wrong value.
    *'$'*) errors+=("$k contains '\$', which docker compose would expand") ;;
  esac
done

# base64 that decodes to exactly 32 bytes.
is_b64_32() {
  local n
  n=$(printf '%s' "$1" | base64 -d 2>/dev/null | wc -c) || return 1
  [ "$n" -eq 32 ]
}

if [ -n "${CRANL_ENCRYPTION_KEY:-}" ] && ! is_b64_32 "$CRANL_ENCRYPTION_KEY"; then
  errors+=("CRANL_ENCRYPTION_KEY must be base64 of 32 bytes")
fi
if [ -n "${TAMMA_SECRET_STORE_KEK_PRIMARY:-}" ]; then
  kek_id="${TAMMA_SECRET_STORE_KEK_PRIMARY%%:*}"
  kek_key="${TAMMA_SECRET_STORE_KEK_PRIMARY#*:}"
  if ! [[ "$kek_id" =~ ^[0-9]{1,3}$ ]] || [ "$kek_id" -gt 255 ] || ! is_b64_32 "$kek_key"; then
    errors+=("TAMMA_SECRET_STORE_KEK_PRIMARY must be '<slot 0-255>:<base64 of 32 bytes>'")
  fi
fi
if [ -n "${ELSA_SIGNING_KEY:-}" ] && [ "${#ELSA_SIGNING_KEY}" -lt 32 ]; then
  errors+=("ELSA_SIGNING_KEY must be at least 32 characters")
fi
if [ -n "${ELSA_ADMIN_PASSWORD:-}" ] && { [ "$ELSA_ADMIN_PASSWORD" = "password" ] || [ "${#ELSA_ADMIN_PASSWORD}" -lt 12 ]; }; then
  errors+=("ELSA_ADMIN_PASSWORD must be at least 12 characters and not 'password'")
fi
if [ -n "${ELSA_ADMIN_API_KEY:-}" ] && { [ "$ELSA_ADMIN_API_KEY" = "00000000-0000-0000-0000-000000000000" ] || [ "${#ELSA_ADMIN_API_KEY}" -lt 24 ]; }; then
  errors+=("ELSA_ADMIN_API_KEY must be at least 24 characters and not the all-zero GUID")
fi
if [ -n "${JWT_SECRET:-}" ] && [ "${#JWT_SECRET}" -lt 32 ]; then
  errors+=("JWT_SECRET must be at least 32 characters")
fi

if [ "${#errors[@]}" -gt 0 ]; then
  for e in "${errors[@]}"; do echo "::error::$e" >&2; done
  exit 1
fi

# derive LABEL: HMAC-SHA256 of the label under JWT_SECRET, as 64 hex characters.
# The secret goes through the environment, never an argument list.
derive() {
  JWT_SECRET="$JWT_SECRET" python3 -I -c 'import hashlib, hmac, os, sys
print(hmac.new(os.environb[b"JWT_SECRET"], sys.argv[1].encode(), hashlib.sha256).hexdigest())' "$1"
}
INTELLIGENCE_SERVICE_TOKEN=$(derive 'tamma-intelligence-server-v1')
if ! [[ "$INTELLIGENCE_SERVICE_TOKEN" =~ ^[0-9a-f]{64}$ ]]; then
  echo "::error::could not derive INTELLIGENCE_SERVICE_TOKEN" >&2
  exit 1
fi
TAMMA_ENGINE_API_KEY="tamma_sk_$(derive 'tamma-engine-api-key-v1')"
if ! [[ "$TAMMA_ENGINE_API_KEY" =~ ^tamma_sk_[0-9a-f]{64}$ ]]; then
  echo "::error::could not derive TAMMA_ENGINE_API_KEY" >&2
  exit 1
fi

umask 077
{
  for k in "${REQUIRED[@]}" "${OPTIONAL[@]}" "${DERIVED[@]}"; do
    printf '%s=%s\n' "$k" "${!k:-}"
  done
  printf '%s\n' "${FIXED[@]}"
} > "$out"
echo "Rendered $(wc -l < "$out" | tr -d ' ') variables to $out"
