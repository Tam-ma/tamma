import assert from 'node:assert/strict';
import test from 'node:test';
import { transformLinks } from './content-links';

test('resolve published routes, including sibling pages and section links', () => {
  const source = 'Epics/Epic-9-Agent-Management';
  const urls = ['Architecture#projects', '../Architecture.md', 'Epics/Epic-4-Event-Sourcing.md',
    'Epic-4-Event-Sourcing.md', 'Workflow-Testing', 'Workflows', 'Home'];
  assert.deepEqual(urls.map((url) => transformLinks(`[See](${url})`, source, new Set())), [
    '/architecture#projects', '/architecture', '/epics/4-event-sourcing', '/epics/4-event-sourcing',
    '/workflows/testing', '/workflows', '/',
  ].map((route) => `[See](${route})`));
});

test('remove private links, preserve code examples and leave typos for the checker', () => {
  const md = '[Internal](Installation) and `[Example](Home)`\n\n[Typo](Typoo)';
  assert.equal(transformLinks(md, 'Home', new Set(['installation'])),
    'Internal and `[Example](Home)`\n\n[Typo](Typoo)');
});

test('rewrite reference links and leave fenced code intact', () => {
  const source = '[read][guide]\n\n[guide]: Architecture.md\n\n~~~md\n[demo](Home)\n~~~';
  assert.match(transformLinks(source, 'Home', new Set()), /^\[read\]\(\/architecture\)/);
  assert.ok(transformLinks(source, 'Home', new Set()).endsWith('~~~md\n[demo](Home)\n~~~'));
});
