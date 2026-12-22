"""Reads the production flow index through the relay, signed as the API signs.

    python3 -I flow-relay-probe.py <relay url> <seconds to keep trying> < key

The key (`<id>:<32 bytes base64url>`) comes on stdin and is never printed.
"""

import base64
import hashlib
import hmac
import json
import sys
import time
import urllib.error
import urllib.parse
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def sign(key_id, key, path, ts):
    text = f"tamma-flow-relay:v1\nGET\n{path}\n{ts}\n{key_id}\n"
    return hmac.new(key, text.encode(), hashlib.sha256).hexdigest()


def read(url, key_id, key):
    """None when the index was read, else what went wrong."""
    ts = str(int(time.time() * 1000))
    request = urllib.request.Request(url, headers={
        "x-tamma-flow-relay-kid": key_id,
        "x-tamma-flow-relay-ts": ts,
        "x-tamma-flow-relay-sig": sign(key_id, key, urllib.parse.urlsplit(url).path, ts),
        "user-agent": "tamma-deploy",
    })
    try:
        with urllib.request.build_opener(NoRedirect).open(request, timeout=10) as reply:
            index = json.loads(reply.read(8 * 1024 * 1024))
        signed = isinstance(index, dict) and index.get("schema") == "tamma.signed-flow-index.v1"
        return None if signed else "not a signed flow index"
    except urllib.error.HTTPError as e:
        return f"HTTP {e.code}"
    except (OSError, ValueError) as e:
        return type(e).__name__


def main():
    url = sys.argv[1].rstrip("/") + "/production/index.json"
    until = time.monotonic() + float(sys.argv[2])
    key_id, _, text = sys.stdin.read().strip().partition(":")
    key = base64.urlsafe_b64decode(text + "=")
    while (why := read(url, key_id, key)) is not None:
        if time.monotonic() >= until:
            sys.exit(f"::warning::The relay did not answer key {key_id} with the index: {why}")
        time.sleep(min(5, max(0, until - time.monotonic())))
    print(f"The relay answered key {key_id} with the index.")


if __name__ == "__main__":
    main()
