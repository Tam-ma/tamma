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

# docker-publish runs on every push and PR; only qa-* tags may deploy.
if ! grep -qF "if: startsWith(github.ref, 'refs/tags/qa-')" .github/workflows/docker-publish.yml; then
  echo "::error::docker-publish.yml's deploy job must stay gated to qa-* tags"
  fail=1
fi

if [ "$fail" -eq 0 ]; then
  echo "OK: $(wc -w <<<"$required" | tr -d ' ') required compose variables are all written; deploy-vps.yml passes all $(wc -l <<<"$inputs" | tr -d ' ') inputs."
fi
exit "$fail"
