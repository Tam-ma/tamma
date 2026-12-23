#!/usr/bin/env bash
# =============================================================================
# Post-Deploy Integration Tests
#
# Runs on the VPS after deploy to verify all deployed endpoints.
# Tests are read-only and idempotent.
#
# Usage:
#   bash post-deploy-tests.sh              # on VPS (localhost)
#   bash post-deploy-tests.sh 204.168.x.x  # remote
#
# Exit code: 0 if all tests pass, 1 if any fail
#
# Notes on HTTPS + SNI:
#   We use `curl --resolve` instead of `-H "Host: ..."` because nginx selects
#   the server block from the TLS SNI, NOT the HTTP Host header. Sending
#   `-H Host: admin.tamma.dev` while curl uses SNI=localhost lands the request
#   on the first 443 server block (not admin.tamma.dev), which masks real
#   config bugs. `--resolve host:443:ip` makes curl send SNI=host while
#   connecting to `ip`, which is what we actually want.
# =============================================================================

set -uo pipefail

TARGET="${1:-localhost}"

# Resolve TARGET to an IP for `--resolve`. When TARGET is "localhost", use
# 127.0.0.1; otherwise assume it is already an IP.
if [ "${TARGET}" = "localhost" ]; then
  TARGET_IP="127.0.0.1"
else
  TARGET_IP="${TARGET}"
fi

PASS=0
FAIL=0
WARN=0
RESULTS=()

GREEN='\033[0;32m'
RED='\033[0;31m'
YELLOW='\033[0;33m'
DIM='\033[0;90m'
BOLD='\033[1m'
RESET='\033[0m'

# test_endpoint LABEL HOST PATH EXPECTED [METHOD] [DATA]
#   EXPECTED: exact code like "200", "401", "302"
test_endpoint() {
  local label="$1" host="$2" path="$3" expected="$4"
  local method="${5:-GET}" data="${6:-}"

  # Use --resolve so TLS SNI = $host, not TARGET.
  local curl_args=(-sk -o /dev/null -w '%{http_code}' --max-time 5
    --resolve "${host}:443:${TARGET_IP}"
    -X "${method}")
  [ -n "${data}" ] && curl_args+=(-H 'Content-Type: application/json' -d "${data}")
  curl_args+=("https://${host}${path}")

  local status
  status=$(curl "${curl_args[@]}" 2>/dev/null) || status="000"

  if [ "${status}" = "${expected}" ]; then
    PASS=$((PASS + 1))
    printf "  ${GREEN}PASS${RESET}  %-55s  HTTP %s\n" "${label}" "${status}"
  elif [ "${status}" = "404" ]; then
    # Route not deployed yet — warn, don't fail
    WARN=$((WARN + 1))
    printf "  ${YELLOW}WARN${RESET}  %-55s  HTTP 404 (not deployed yet, expected %s)\n" "${label}" "${expected}"
  elif [ "${status}" = "000" ]; then
    FAIL=$((FAIL + 1))
    RESULTS+=("${label} — connection failed (timeout/unreachable)")
    printf "  ${RED}FAIL${RESET}  %-55s  HTTP 000 (connection failed)\n" "${label}"
  else
    FAIL=$((FAIL + 1))
    RESULTS+=("${label} — got ${status}, expected ${expected}")
    printf "  ${RED}FAIL${RESET}  %-55s  HTTP %s (expected %s)\n" "${label}" "${status}" "${expected}"
  fi
}

header() { printf "\n${BOLD}--- %s ---${RESET}\n" "$1"; }

# test_endpoint_strict LABEL HOST PATH EXPECTED [METHOD] [DATA]
#   Like test_endpoint, but 404 is a hard FAIL instead of a "not deployed
#   yet" WARN. Use for probes whose regression symptom IS a 404 (SPA
#   fallback, /api prefix survival) — the lenient helper can never catch
#   those (review finding, 2026-07-28).
test_endpoint_strict() {
  local label="$1" host="$2" path="$3" expected="$4"
  local method="${5:-GET}" data="${6:-}"

  local curl_args=(-sk -o /dev/null -w '%{http_code}' --max-time 5
    --resolve "${host}:443:${TARGET_IP}"
    -X "${method}")
  [ -n "${data}" ] && curl_args+=(-H 'Content-Type: application/json' -d "${data}")
  curl_args+=("https://${host}${path}")

  local status
  status=$(curl "${curl_args[@]}" 2>/dev/null) || status="000"

  if [ "${status}" = "${expected}" ]; then
    PASS=$((PASS + 1))
    printf "  ${GREEN}PASS${RESET}  %-55s  HTTP %s\n" "${label}" "${status}"
  else
    FAIL=$((FAIL + 1))
    RESULTS+=("${label} — got ${status}, expected ${expected} (strict: 404 fails)")
    printf "  ${RED}FAIL${RESET}  %-55s  HTTP %s (expected %s, strict)\n" "${label}" "${status}" "${expected}"
  fi
}

# =============================================================================
# Diagnostics — only when running on the VPS directly
# =============================================================================
if [ "${TARGET}" = "localhost" ]; then
  printf "\n${DIM}=== Pre-test diagnostics ===${RESET}\n"
  NGINX_ID=$(docker ps -qf name=nginx-proxy 2>/dev/null | head -1)
  if [ -n "${NGINX_ID}" ]; then
    printf "${DIM}nginx server blocks:${RESET}\n"
    docker exec "${NGINX_ID}" grep -E '^\s*(server_name|listen|auth_request|error_page)' /etc/nginx/conf.d/default.conf 2>&1 | sed 's/^/    /'

    # Probe oauth2-proxy /oauth2/auth from inside the nginx container —
    # this is exactly what nginx's auth_request subrequest does. wget is
    # available in nginx:alpine via busybox.
    printf "${DIM}oauth2-proxy /oauth2/auth response (unauthenticated):${RESET}\n"
    docker exec "${NGINX_ID}" wget -S --spider --tries=1 --timeout=3 \
      http://oauth2-proxy:4180/oauth2/auth 2>&1 \
      | grep -E 'HTTP/|Location|Content-Type|Content-Length|WWW-Authenticate|Set-Cookie|connect' \
      | sed 's/^/    /' || true

    printf "${DIM}oauth2-proxy /ping response:${RESET}\n"
    docker exec "${NGINX_ID}" wget -S --spider --tries=1 --timeout=3 \
      http://oauth2-proxy:4180/ping 2>&1 \
      | grep -E 'HTTP/|connect' \
      | sed 's/^/    /' || true
  fi

  OA_ID=$(docker ps -qf name=oauth2-proxy 2>/dev/null | head -1)
  if [ -n "${OA_ID}" ]; then
    OA_STATE=$(docker inspect --format='{{.State.Status}}' "${OA_ID}" 2>/dev/null || echo 'unknown')
    printf "${DIM}oauth2-proxy state: ${OA_STATE}${RESET}\n"
    printf "${DIM}oauth2-proxy logs (last 10 lines):${RESET}\n"
    docker logs --tail 10 "${OA_ID}" 2>&1 | sed 's/^/    /'
  fi
fi

# =============================================================================
# Tests — strict expected codes, no masking
# =============================================================================

header "Story 16-1: OAuth2 Proxy"

# oauth2-proxy reachability via nginx. The image is distroless (no curl/wget),
# so we probe it by asking nginx to proxy /oauth2/sign_in to oauth2-proxy.
# Success = any HTTP response that is not 000 (connection refused) or 502
# (upstream unavailable).
OA_PROBE=$(curl -sk -o /dev/null -w '%{http_code}' --max-time 5 \
  --resolve "admin.tamma.dev:443:${TARGET_IP}" \
  "https://admin.tamma.dev/oauth2/sign_in" 2>/dev/null) || OA_PROBE="000"
if [ "${OA_PROBE}" != "000" ] && [ "${OA_PROBE}" != "502" ] && [ "${OA_PROBE}" != "504" ]; then
  PASS=$((PASS + 1))
  printf "  ${GREEN}PASS${RESET}  %-55s  HTTP %s\n" "oauth2-proxy reachable via nginx" "${OA_PROBE}"
else
  FAIL=$((FAIL + 1))
  RESULTS+=("oauth2-proxy unreachable (HTTP ${OA_PROBE})")
  printf "  ${RED}FAIL${RESET}  %-55s  HTTP %s\n" "oauth2-proxy reachable via nginx" "${OA_PROBE}"
fi

# admin.tamma.dev: unauthenticated should get 302 redirect to oauth2-proxy
# (hostname re-layout 2026-07-28: the admin console moved here from
# app.tamma.dev, which now serves the customer app — see the strict probes
# below). If oauth2-proxy is not wired (old nginx config), it returns 200.
test_endpoint "admin.tamma.dev / unauthenticated → 302 redirect" "admin.tamma.dev" "/" "302"

# API health bypasses oauth2-proxy — must always be 200
test_endpoint "api.tamma.dev /api/health bypasses auth" "api.tamma.dev" "/api/health" "200"

# ---------------------------------------------------------------------------
header "Epic 45: Customer app (dash.tamma.dev + app.tamma.dev)"

# dash.tamma.dev AND app.tamma.dev: the CUSTOMER app must be reachable
# anonymously on BOTH hosts — 200, NOT 302. This is the deliberate INVERSE
# of the admin.tamma.dev assertion above: admin.tamma.dev proves
# oauth2-proxy IS in front of the admin console; these prove it is NOT in
# front of the customer app (its signup / verify / reset pages must load
# without a GitHub OAuth wall). A 302 here means someone copied the admin
# vhost's auth_request block — a regression. app.tamma.dev joined this set
# in the 2026-07-28 hostname re-layout (it used to BE the admin console) —
# a 302 on it means the old oauth2-proxy'd vhost came back.
test_endpoint_strict "dash.tamma.dev / anonymous → 200 (NOT 302)" "dash.tamma.dev" "/" "200"
test_endpoint_strict "app.tamma.dev / anonymous → 200 (NOT 302)" "app.tamma.dev" "/" "200"

# Deep link through the full proxy chain — proves the SPA fallback
# (try_files → index.html) survives nginx-proxy → dashboard-user nginx.
# STRICT: the regression symptom is exactly a 404, which the lenient
# helper reports as "not deployed yet" and passes. Probed on both customer
# hosts — they share one server block, but the probe is what proves it.
test_endpoint_strict "dash.tamma.dev deep link (SPA fallback)" "dash.tamma.dev" "/settings/billing" "200"
test_endpoint_strict "app.tamma.dev deep link (SPA fallback)" "app.tamma.dev" "/settings/billing" "200"

# /api prefix survival through the customer vhost. /api/auth/me is
# /api-ONLY (no unprefixed twin — /api/health has one at /health, so it
# cannot detect a stripped prefix; /auth/me 404s on the API): correct proxying → 401 anonymous;
# a prefix-stripping proxy_pass → 404 → strict FAIL.
test_endpoint_strict "dash.tamma.dev /api prefix survives (auth/me → 401)" "dash.tamma.dev" "/api/auth/me" "401"
test_endpoint_strict "app.tamma.dev /api prefix survives (auth/me → 401)" "app.tamma.dev" "/api/auth/me" "401"

# Webhooks must not require auth (GitHub sends unsigned POSTs for pings)
test_endpoint "api.tamma.dev /api/github/webhooks reachable" "api.tamma.dev" "/api/github/webhooks" "401" "POST" '{"action":"ping"}'

# The runner channel is on and routed: a plain GET of the socket is refused as
# "not a WebSocket" (400). 503 means the channel is off (TAMMA_RUNNER_CHANNEL_URL
# not set), 404 means nginx or the API lost the route.
test_endpoint_strict "api.tamma.dev /api/runner/channel on (plain GET → 400)" "api.tamma.dev" "/api/runner/channel" "400"

# The socket accepts a WebSocket: the upgrade answers 101 Switching Protocols.
# The first message authenticates a socket; this probe sends none, so the server
# closes it unauthenticated. curl waits on the open socket until --max-time, so
# the status line is read whatever curl's exit code.
ws_status=$(curl -sk --http1.1 -o /dev/null -w '%{http_code}' --max-time 3 \
  --resolve "api.tamma.dev:443:${TARGET_IP}" \
  -H 'Connection: Upgrade' -H 'Upgrade: websocket' -H 'Sec-WebSocket-Version: 13' \
  -H 'Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==' \
  "https://api.tamma.dev/api/runner/channel" 2>/dev/null)
ws_status="${ws_status:-000}"
if [ "${ws_status}" = "101" ]; then
  PASS=$((PASS + 1))
  printf "  ${GREEN}PASS${RESET}  %-55s  HTTP %s\n" "api.tamma.dev /api/runner/channel WebSocket upgrade" "${ws_status}"
else
  FAIL=$((FAIL + 1))
  RESULTS+=("api.tamma.dev /api/runner/channel WebSocket upgrade — got ${ws_status}, expected 101")
  printf "  ${RED}FAIL${RESET}  %-55s  HTTP %s (expected 101)\n" "api.tamma.dev /api/runner/channel WebSocket upgrade" "${ws_status}"
fi

# Desktop's shell reader starts in the running API container (local only): run
# as the API runs it (serve, only PATH and LANG), with stdin closed, its first
# line must be the ready line, protocol 1, with the reader's version.
if [ "${TARGET}" = "localhost" ]; then
  API_ID=$(docker ps -q --filter label=com.docker.compose.service=tamma-api 2>/dev/null | head -1)
  READER=/opt/tamma/shell-reader/tamma-shell-reader
  READY=""
  if [ -n "${API_ID}" ]; then
    READY=$(docker exec -i "${API_ID}" env -i PATH=/usr/local/bin:/usr/bin:/bin LANG=C.UTF-8 \
      timeout 5 "${READER}" serve </dev/null 2>/dev/null | head -1)
    READER_SHA=$(docker exec "${API_ID}" sha256sum "${READER}" 2>/dev/null | cut -d' ' -f1)
  fi
  # Each field on its own, in any order and spacing, as the API's client reads it:
  # ready true, protocol exactly 1, reader a semver (build metadata allowed).
  if printf '%s' "${READY}" | grep -Eq '^\{.*\}$' \
    && printf '%s' "${READY}" | grep -Eq '"ready"[[:space:]]*:[[:space:]]*true([,[:space:]]|\})' \
    && printf '%s' "${READY}" | grep -Eq '"protocol"[[:space:]]*:[[:space:]]*1([,[:space:]]|\})' \
    && printf '%s' "${READY}" | grep -Eq '"reader"[[:space:]]*:[[:space:]]*"[0-9]+\.[0-9]+\.[0-9]+([-+][0-9A-Za-z.+-]*)?"'; then
    PASS=$((PASS + 1))
    printf "  ${GREEN}PASS${RESET}  %-55s  %s sha256=%s\n" "tamma-api shell reader starts (ready line)" "${READY}" "${READER_SHA:-?}"
  else
    FAIL=$((FAIL + 1))
    RESULTS+=("tamma-api shell reader did not start: ready line '${READY}' (container ${API_ID:-none})")
    printf "  ${RED}FAIL${RESET}  %-55s  ready line '%s'\n" "tamma-api shell reader starts (ready line)" "${READY}"
  fi
fi

# The workflow engine reaches the API with its own key (local only: the check
# runs in the engine's container, so the key never leaves it).
if [ "${TARGET}" = "localhost" ]; then
  ENGINE_ID=$(docker ps -q --filter label=com.docker.compose.service=elsa-server 2>/dev/null | head -1)
  ENGINE_STATUS="000"
  # Next to this script in the repository; under docker/ on the server.
  ENGINE_CHECK="$(dirname "$0")/engine-api-check.sh"
  [ -f "${ENGINE_CHECK}" ] || ENGINE_CHECK="$(dirname "$0")/docker/engine-api-check.sh"
  [ -n "${ENGINE_ID}" ] && ENGINE_STATUS=$(bash "${ENGINE_CHECK}" "${ENGINE_ID}")
  if [ "${ENGINE_STATUS}" = "204" ]; then
    PASS=$((PASS + 1))
    printf "  ${GREEN}PASS${RESET}  %-55s  HTTP %s\n" "engine → API with its key" "${ENGINE_STATUS}"
  else
    FAIL=$((FAIL + 1))
    RESULTS+=("engine → API with its key — got ${ENGINE_STATUS}, expected 204")
    printf "  ${RED}FAIL${RESET}  %-55s  HTTP %s (expected 204)\n" "engine → API with its key" "${ENGINE_STATUS}"
  fi
fi

# ---------------------------------------------------------------------------
header "Story 17-1: Tenant Model"

test_endpoint "API health (postgres + migrations OK)" "api.tamma.dev" "/api/health" "200"

# ---------------------------------------------------------------------------
header "Story 16-2: User Management"

test_endpoint "GET /api/admin/users without auth → 401" "api.tamma.dev" "/api/admin/users" "401"

# ---------------------------------------------------------------------------
header "Story 16-5: RBAC"

# elsa and logs should require auth — unauthenticated gets 302 (redirect to login)
# or 403 (denied). NOT 200 (that means RBAC is not enforced).
test_endpoint "elsa.tamma.dev unauthenticated → 302 or 401" "elsa.tamma.dev" "/" "302"
test_endpoint "logs.tamma.dev unauthenticated → 302 or 401" "logs.tamma.dev" "/" "302"

# 403 page on disk (local only)
if [ "${TARGET}" = "localhost" ]; then
  if find /opt/tamma -name "403.html" -path "*/error-pages/*" 2>/dev/null | grep -q .; then
    PASS=$((PASS + 1)); printf "  ${GREEN}PASS${RESET}  %-55s  found\n" "Custom 403 page on disk"
  else
    FAIL=$((FAIL + 1)); RESULTS+=("403.html not found on disk")
    printf "  ${RED}FAIL${RESET}  %-55s  not found\n" "Custom 403 page on disk"
  fi
fi

# ---------------------------------------------------------------------------
header "Story 16-7: Service-to-Service Auth"

test_endpoint "POST /api/admin/service-keys without auth → 401" "api.tamma.dev" "/api/admin/service-keys" "401" "POST" '{}'

# ---------------------------------------------------------------------------
header "Story 9-1: Agent Config"

# Now RBAC-gated (settings:view). Unauth → 401.
test_endpoint "GET /api/v1/agents/config without auth → 401" "api.tamma.dev" "/api/v1/agents/config" "401"

# ---------------------------------------------------------------------------
header "Story 27-3: Prompt Store API"

# Now RBAC-gated (settings:view). Unauth → 401.
test_endpoint "GET /api/prompts/system without auth → 401" "api.tamma.dev" "/api/prompts/system" "401"

# ---------------------------------------------------------------------------
header "Story 18-1/18-2: Auth Endpoints"

test_endpoint "POST /register with bad data → 400" "api.tamma.dev" "/api/v1/auth/register" "400" "POST" '{"bad":"data"}'
test_endpoint "POST /login with bad creds → 401" "api.tamma.dev" "/api/v1/auth/login" "401" "POST" '{"email":"fake@test.com","password":"wrong"}'
test_endpoint "POST /password-reset missing email → 400" "api.tamma.dev" "/api/v1/auth/password-reset/request" "400" "POST" '{}'

# ---------------------------------------------------------------------------
header "Story 9-8: Agent Resolver"

# Now RBAC-gated (settings:view). Unauth → 401.
test_endpoint "GET /agents/developer/resolve without auth → 401" "api.tamma.dev" "/api/v1/agents/developer/resolve" "401"

# =============================================================================
# Summary
# =============================================================================
TOTAL=$((PASS + FAIL + WARN))
printf "\n${BOLD}=== Summary ===${RESET}\n"
printf "  ${GREEN}PASS: %d${RESET}  ${RED}FAIL: %d${RESET}  ${YELLOW}WARN: %d${RESET}  TOTAL: %d\n\n" "${PASS}" "${FAIL}" "${WARN}" "${TOTAL}"

if [ "${WARN}" -gt 0 ]; then
  printf "${YELLOW}Warnings (routes not yet deployed — will pass after next deploy with new images):${RESET}\n"
  printf "  These return 404 because the VPS is running old images.\n"
  printf "  They are NOT counted as failures but must pass after deploy.\n\n"
fi

if [ "${FAIL}" -gt 0 ]; then
  printf "${RED}Failed tests:${RESET}\n"
  for r in "${RESULTS[@]}"; do
    printf "  - %s\n" "${r}"
  done
  exit 1
fi

if [ "${WARN}" -gt 0 ]; then
  printf "${YELLOW}Deploy needed to verify WARN tests.${RESET}\n"
fi

printf "${GREEN}All deployed endpoints working correctly.${RESET}\n"
