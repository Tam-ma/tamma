#!/usr/bin/env bash
# Fails when the production deploy would not write a variable the deployed
# compose files require, or when a deploy workflow does not pass every input
# that scripts/deploy/render-prod-env.sh reads.
set -euo pipefail
cd "$(dirname "$0")/.."

RENDER=scripts/deploy/render-prod-env.sh
COMPOSE_FILES=(docker/docker-compose.yml docker/docker-compose.prod.yml)
WORKFLOWS=(.github/workflows/deploy.yml .github/workflows/docker-publish.yml)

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

if [ "$fail" -eq 0 ]; then
  echo "OK: $(wc -w <<<"$required" | tr -d ' ') required compose variables are all written; both deploy workflows pass all $(wc -l <<<"$inputs" | tr -d ' ') inputs."
fi
exit "$fail"
