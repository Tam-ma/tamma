import assert from 'node:assert/strict';
import test from 'node:test';
import { transformLinks } from './content-links';

test('resolve published routes, including sibling pages and section links', () => {
  const source = 'saas/Epics/Epic-9-Agent-Management';
  const urls = ['Architecture#projects', '../Architecture.md', 'Epics/Epic-4-Event-Sourcing.md',
    'Epic-4-Event-Sourcing.md', 'Workflow-Testing-Pipeline', 'Workflows', 'Home', '../../Contributing'];
  assert.deepEqual(urls.map((url) => transformLinks(`[See](${url})`, source, new Set())), [
    '/saas/architecture#projects', '/saas/architecture', '/saas/epics/4-event-sourcing',
    '/saas/epics/4-event-sourcing', '/saas/workflows/testing-pipeline', '/saas/workflows', '/saas', '/contributing',
  ].map((route) => `[See](${route})`));
});

test('link across the two wikis and to the shared landing page', () => {
  const source = 'desktop/Workflow-Desktop-Issue-Cycle';
  const urls = ['Workflows', '../saas/Workflow-LLM-Call', '../Home', 'Home'];
  assert.deepEqual(urls.map((url) => transformLinks(`[See](${url})`, source, new Set())), [
    '/desktop/workflows', '/saas/workflows/llm-call', '/', '/desktop',
  ].map((route) => `[See](${route})`));
});

test('remove private links, preserve code examples and leave typos for the checker', () => {
  const md = '[Internal](Installation) and `[Example](Home)`\n\n[Typo](Typoo)';
  assert.equal(transformLinks(md, 'saas/Home', new Set(['saas/installation'])),
    'Internal and `[Example](Home)`\n\n[Typo](Typoo)');
});

test('rewrite reference links and leave fenced code intact', () => {
  const source = '[read][guide]\n\n[guide]: Architecture.md\n\n~~~md\n[demo](Home)\n~~~';
  assert.match(transformLinks(source, 'saas/Home', new Set()), /^\[read\]\(\/saas\/architecture\)/);
  assert.ok(transformLinks(source, 'saas/Home', new Set()).endsWith('~~~md\n[demo](Home)\n~~~'));
});
