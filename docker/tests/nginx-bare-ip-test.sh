#!/usr/bin/env bash
# Runs the production nginx config in a container and checks that a request
# without a known *.tamma.dev host gets no app content (GDPR audit B9):
#   - plain HTTP to the bare IP: connection closed with no response (444)
#   - HTTPS with an unknown SNI: TLS handshake refused
#   - HTTPS with a known SNI still reaches its server block
# Needs docker and curl. Uses a throwaway self-signed cert.
set -euo pipefail
cd "$(dirname "$0")/.."

work=$(mktemp -d)
name="tamma-nginx-test-$$"
cleanup() { docker rm -f "$name" >/dev/null 2>&1 || true; rm -rf "$work"; }
trap cleanup EXIT

openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj "/CN=*.tamma.dev" \
  -keyout "$work/origin-key.pem" -out "$work/origin-cert.pem" >/dev/null 2>&1
chmod 644 "$work"/*.pem

docker run -d --name "$name" -p 127.0.0.1::80 -p 127.0.0.1::443 \
  -e ELSA_ADMIN_API_KEY=test-key \
  --add-host tamma-api:127.0.0.1 --add-host tamma-dashboard:127.0.0.1 \
  --add-host tamma-dashboard-user:127.0.0.1 --add-host elsa-server:127.0.0.1 \
  -v "$PWD/nginx-proxy.conf.template:/etc/nginx/templates/default.conf.template:ro" \
  -v "$PWD/nav-header:/etc/nginx/nav-header:ro" \
  -v "$PWD/error-pages:/etc/nginx/error-pages:ro" \
  -v "$work/origin-cert.pem:/etc/nginx/certs/origin-cert.pem:ro" \
  -v "$work/origin-key.pem:/etc/nginx/certs/origin-key.pem:ro" \
  nginx:1.27-alpine >/dev/null

http_port=$(docker port "$name" 80/tcp | sed -n '1s/.*://p')
https_port=$(docker port "$name" 443/tcp | sed -n '1s/.*://p')

for _ in $(seq 1 30); do
  if curl -s -o /dev/null --max-time 2 -H 'Host: api.tamma.dev' "http://127.0.0.1:$http_port/" ; then break; fi
  sleep 1
done
docker exec "$name" nginx -t >/dev/null 2>&1 || { docker logs "$name"; echo "FAIL: nginx config invalid"; exit 1; }

fail=0

# 1. Bare IP over HTTP: nginx closes without a response (curl exit 52).
set +e
curl -s -o /dev/null --max-time 5 "http://127.0.0.1:$http_port/api/health"; rc=$?
set -e
if [ "$rc" -ne 52 ]; then echo "FAIL: bare-IP HTTP got a response (curl exit $rc), want 444/no reply"; fail=1
else echo "ok: bare-IP HTTP gets no reply"; fi

# 2. Unknown Host over HTTP: same.
set +e
curl -s -o /dev/null --max-time 5 -H 'Host: evil.example' "http://127.0.0.1:$http_port/"; rc=$?
set -e
if [ "$rc" -ne 52 ]; then echo "FAIL: unknown-Host HTTP got a response (curl exit $rc)"; fail=1
else echo "ok: unknown-Host HTTP gets no reply"; fi

# 3. Named host over HTTP: redirected to HTTPS.
code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 -H 'Host: api.tamma.dev' "http://127.0.0.1:$http_port/api/health" || true)
if [ "$code" != "301" ]; then echo "FAIL: api.tamma.dev over HTTP returned $code, want 301"; fail=1
else echo "ok: named host over HTTP redirects to HTTPS"; fi

# 4. Bare IP over HTTPS: handshake refused (curl exit 35).
set +e
curl -sk -o /dev/null --max-time 5 "https://127.0.0.1:$https_port/"; rc=$?
set -e
if [ "$rc" -ne 35 ]; then echo "FAIL: bare-IP HTTPS was not refused (curl exit $rc)"; fail=1
else echo "ok: bare-IP HTTPS handshake refused"; fi

# 5. Unknown SNI over HTTPS: handshake refused.
set +e
curl -sk -o /dev/null --max-time 5 --resolve "evil.example:$https_port:127.0.0.1" "https://evil.example:$https_port/"; rc=$?
set -e
if [ "$rc" -ne 35 ]; then echo "FAIL: unknown-SNI HTTPS was not refused (curl exit $rc)"; fail=1
else echo "ok: unknown-SNI HTTPS handshake refused"; fi

# 6. Known SNI but unknown Host header: connection closed (444).
set +e
curl -sk -o /dev/null --max-time 5 --resolve "api.tamma.dev:$https_port:127.0.0.1" \
  -H 'Host: evil.example' "https://api.tamma.dev:$https_port/"; rc=$?
set -e
# Closed with no response: curl says 52 (empty reply) or, over TLS on some
# builds, 56 (connection closed while receiving).
if [ "$rc" -ne 52 ] && [ "$rc" -ne 56 ]; then echo "FAIL: known SNI + unknown Host got a response (curl exit $rc)"; fail=1
else echo "ok: known SNI + unknown Host gets no reply"; fi

# 7. Named SNI over HTTPS still reaches its block (upstream is down, so a 5xx, but a real response).
code=$(curl -sk -o /dev/null -w '%{http_code}' --max-time 5 \
  --resolve "api.tamma.dev:$https_port:127.0.0.1" "https://api.tamma.dev:$https_port/api/health" || true)
if ! [[ "$code" =~ ^[1-5][0-9]{2}$ ]]; then echo "FAIL: api.tamma.dev over HTTPS got no response (code=$code)"; fail=1
else echo "ok: api.tamma.dev over HTTPS answers ($code)"; fi

exit "$fail"
