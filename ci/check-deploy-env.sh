#!/usr/bin/env bash
# Fails when the production deploy would not write a variable the deployed
# compose files require, or when a deploy workflow does not pass every input
# that scripts/deploy/render-prod-env.sh reads.
set -euo pipefail
cd "$(dirname "$0")/.."

RENDER=scripts/deploy/render-prod-env.sh
COMPOSE_FILES=(docker/docker-compose.yml docker/docker-compose.prod.yml)
# The rollout lives in one reusable workflow; both entry points must call it.
WORKFLOWS=(.github/workflows/deploy-vps.yml)
CALLERS=(.github/workflows/deploy.yml .github/workflows/docker-publish.yml)

keys=$(bash "$RENDER" --keys)
inputs=$(bash "$RENDER" --inputs)
fail=0

required=$(grep -ohE '\$\{[A-Z0-9_]+:\?' "${COMPOSE_FILES[@]}" | sed -E 's/^\$\{//; s/:\?$//' | sort -u)
for v in $required; do
  if ! grep -qx "$v" <<<"$keys"; then
    echo "::error::$v is required by the compose files but $RENDER does not write it"
    fail=1
  fi
done

for wf in "${WORKFLOWS[@]}"; do
  if ! grep -q "$RENDER" "$wf"; then
    echo "::error::$wf does not call $RENDER"
    fail=1
    continue
  fi
  for v in $inputs; do
    # The render step's env block maps each input: `          VAR: ${{ ... }}`
    if ! grep -qE "^[[:space:]]+$v:[[:space:]]" "$wf"; then
      echo "::error::$wf does not pass $v to $RENDER"
      fail=1
    fi
  done
done

for wf in "${CALLERS[@]}"; do
  if ! grep -qE '^[[:space:]]+uses: \./\.github/workflows/deploy-vps\.yml[[:space:]]*$' "$wf"; then
    echo "::error::$wf must deploy through .github/workflows/deploy-vps.yml"
    fail=1
  fi
  if grep -qE 'docker compose|render-prod-env|ssh -i' "$wf"; then
    echo "::error::$wf has its own rollout steps; move them into deploy-vps.yml"
    fail=1
  fi
done

# Features the compose files leave off when a variable is empty (`${VAR:-}`) but
# production must run with: a fix that is off in production is not released.
# Each must be written by the render script with this exact value, exactly once,
# and still be read by a compose file.
ON_IN_PRODUCTION=(
  "TAMMA_RUNNER_CHANNEL_URL=https://api.tamma.dev" # the runner channel (tool approvals over it)
  "TAMMA_BRAIN_FLOWS_RELAY_URL=https://brain.tamma.dev/v1/lite/flow-store" # the API's prompts
)
fixed=$(bash "$RENDER" --fixed)
for kv in "${ON_IN_PRODUCTION[@]}"; do
  k="${kv%%=*}"
  if ! grep -qxF "$kv" <<<"$fixed"; then
    echo "::error::$RENDER must write $kv (production runs with it on)"
    fail=1
  fi
  if [ "$(grep -c "^${k}=" <<<"$fixed")" -ne 1 ] || grep -qx "$k" <<<"$inputs"; then
    echo "::error::$RENDER must write $k exactly once, as a fixed value"
    fail=1
  fi
  if ! grep -qE "\\\$\{${k}[:}?-]" "${COMPOSE_FILES[@]}"; then
    echo "::error::no compose file reads $k, so production would not get it"
    fail=1
  fi
done

# The API's relay key is made on the server, never a GitHub secret. The deploy
# checks it is there, then adds it to the .env; one workflow makes it.
KEY_SCRIPT=scripts/deploy/flow-relay-api-key-server.sh
for cmd in check env; do
  if ! grep -qE "VPS_DEPLOY_PATH \}\} $cmd\" < $KEY_SCRIPT" .github/workflows/deploy-vps.yml; then
    echo "::error::deploy-vps.yml must run '$KEY_SCRIPT $cmd' on the server"
    fail=1
  fi
done
if grep -rnE '(secrets|vars)\.TAMMA_BRAIN_FLOWS_RELAY' .github/workflows; then
  echo "::error::the flow relay settings are not GitHub secrets or variables"
  fail=1
fi

# docker-publish runs on every push and PR; only qa-* tags may deploy.
if ! grep -qF "if: startsWith(github.ref, 'refs/tags/qa-')" .github/workflows/docker-publish.yml; then
  echo "::error::docker-publish.yml's deploy job must stay gated to qa-* tags"
  fail=1
fi

# The engine gets the API's address and its key under the names its code reads,
# and the API gets the same key.
# service_env FILE SERVICE: that service's block of the compose file.
service_env() {
  awk -v s="  $2:" '$0 == s { on = 1; next } on && /^  [^ #]/ { exit } on' "$1"
}
expect_env() { # FILE SERVICE LINE
  if ! service_env "$1" "$2" | grep -qF -- "      $3"; then
    echo "::error::$1: $2 must set $3"
    fail=1
  fi
}
for line in 'Engine__CallbackUrl: http://tamma-api:3100' 'Tamma__ApiUrl: http://tamma-api:3100'; do
  expect_env docker/docker-compose.yml elsa-server "$line"
done
for f in "${COMPOSE_FILES[@]}"; do
  # shellcheck disable=SC2016
  expect_env "$f" elsa-server 'Tamma__ApiToken: ${TAMMA_ENGINE_API_KEY:?'
  # shellcheck disable=SC2016
  expect_env "$f" tamma-api 'Tamma__EngineApiKey: ${TAMMA_ENGINE_API_KEY:?'
done
# Production runs with the autonomous loop stopped until SaaS opens.
expect_env docker/docker-compose.prod.yml elsa-server 'Adl__Stopped: "true"'

# The render step derives INTELLIGENCE_SERVICE_TOKEN (the sidecar's service
# auth) and TAMMA_ENGINE_API_KEY (the engine's key for the API) from JWT_SECRET;
# check a dry run with dummy values produces both, from different labels.
dry=$(mktemp -d)
b64=$(head -c 32 /dev/zero | base64)
if env -i PATH="$PATH" POSTGRES_PASSWORD=x GITHUB_APP_ID=1 GITHUB_WEBHOOK_SECRET=x \
    GITHUB_OAUTH_CLIENT_ID=x GITHUB_OAUTH_CLIENT_SECRET=x JWT_SECRET=dummy-jwt-secret-0123456789abcdef0123 \
    OAUTH2_PROXY_COOKIE_SECRET=x ELSA_SIGNING_KEY=dummy-signing-key-0123456789abcdef01 \
    ELSA_ADMIN_PASSWORD=dummy-password-x ELSA_ADMIN_API_KEY=dummy-admin-api-key-0123456789 \
    TAMMA_CONTROL_PLANE_CONNECTION_STRING=x CRANL_ENCRYPTION_KEY="$b64" \
    TAMMA_SECRET_STORE_KEK_PRIMARY="1:$b64" TAMMA_APP_DB_PASSWORD=x \
    bash "$RENDER" "$dry/prod.env" >/dev/null; then
  if ! grep -qE '^INTELLIGENCE_SERVICE_TOKEN=[0-9a-f]{64}$' "$dry/prod.env"; then
    echo "::error::$RENDER did not derive a 64-hex INTELLIGENCE_SERVICE_TOKEN"
    fail=1
  fi
  if ! grep -qE '^TAMMA_ENGINE_API_KEY=tamma_sk_[0-9a-f]{64}$' "$dry/prod.env"; then
    echo "::error::$RENDER did not derive TAMMA_ENGINE_API_KEY"
    fail=1
  fi
  if [ "$(grep -ohE '[0-9a-f]{64}$' "$dry/prod.env" | sort -u | wc -l)" -ne 2 ]; then
    echo "::error::$RENDER must derive two different values"
    fail=1
  fi
else
  echo "::error::$RENDER failed a dry run with valid dummy values"
  fail=1
fi
rm -rf "$dry"

if [ "$fail" -eq 0 ]; then
  echo "OK: $(wc -w <<<"$required" | tr -d ' ') required compose variables are all written; deploy-vps.yml passes all $(wc -l <<<"$inputs" | tr -d ' ') inputs."
fi
exit "$fail"
