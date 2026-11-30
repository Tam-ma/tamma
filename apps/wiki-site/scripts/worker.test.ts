import assert from 'node:assert/strict';
import test from 'node:test';
import worker from '../src/worker';

test('serve published routes and preserve missing-asset and private-page 404s', async () => {
  const env = { ASSETS: { fetch: async (input: RequestInfo | URL) => {
    const path = new URL(new Request(input).url).pathname;
    return new Response(null, { status: path === '/' ? 200 : 404 });
  } } };
  for (const [path, status] of [
    ['/architecture', 200], ['/workflows/testing/map', 200], ['/installation', 404],
    ['/content/installation.md', 404], ['/stories/epic-9', 404], ['/epics/16-auth-admin', 404],
  ] as const) {
    const response = await worker.fetch(new Request('https://wiki.tamma.dev' + path), env);
    assert.equal(response.status, status, path);
  }
});
