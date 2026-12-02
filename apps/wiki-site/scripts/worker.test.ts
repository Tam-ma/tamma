import assert from 'node:assert/strict';
import test from 'node:test';
import worker from '../src/worker';

const env = { ASSETS: { fetch: async (input: RequestInfo | URL) => {
  const path = new URL(new Request(input).url).pathname;
  return new Response(null, { status: path === '/' ? 200 : 404 });
} } };

test('serve published routes and preserve missing-asset and private-page 404s', async () => {
  for (const [path, status] of [
    ['/saas/architecture', 200], ['/saas', 200], ['/desktop', 200], ['/saas/workflows', 200],
    ['/desktop/workflows/desktop-issue-cycle', 200], ['/saas/workflows/testing-pipeline/map', 200],
    ['/saas/installation', 404], ['/installation', 404], ['/content/installation.md', 404],
    ['/stories/epic-9', 404], ['/epics/16-auth-admin', 404], ['/workflows/not-a-workflow', 404],
    ['/saas/workflows/desktop-issue-cycle/map', 404], ['/desktop/workflows/testing-pipeline/map', 404],
    ['/saas/workflows/not-a-workflow/map', 404], ['/desktop/workflows/desktop-subtask/map', 200],
  ] as const) {
    const response = await worker.fetch(new Request('https://wiki.tamma.dev' + path), env);
    assert.equal(response.status, status, path);
  }
});

test('redirect pre-split URLs to the SaaS wiki', async () => {
  for (const [path, location] of [
    ['/architecture', '/saas/architecture'],
    ['/workflows', '/saas/workflows'],
    ['/workflows/merge', '/saas/workflows/merge'],
    ['/workflows/merge-complete/map', '/saas/workflows/merge/map'],
    ['/workflows/testing', '/saas/workflows/testing-pipeline'],
    ['/workflows/triage/map?step=x', '/saas/workflows/issue-triage/map?step=x'],
    ['/epics/4-event-sourcing', '/saas/epics/4-event-sourcing'],
  ] as const) {
    const response = await worker.fetch(new Request('https://wiki.tamma.dev' + path), env);
    assert.equal(response.status, 301, path);
    assert.equal(response.headers.get('location'), 'https://wiki.tamma.dev' + location, path);
  }
});
