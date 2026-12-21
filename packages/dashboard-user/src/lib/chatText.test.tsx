import { describe, it, expect, afterEach } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { ChatText, safeLink } from './chatText';

const ORIGIN = 'https://dash.example';
const ID = '11111111-1111-4111-8111-111111111111';

function show(text: string): HTMLElement {
  return render(<ChatText text={text} origin={ORIGIN} />).container;
}

afterEach(cleanup);

describe('chat text', () => {
  it.each([
    [`/sources/event/${ID}`, 'event'],
    [`/sources/document/${ID}`, 'document'],
    ['/sources/run/wf%201%2Fa', 'run'],
    [`/sources/work-item/${ID}`, 'work item'],
    [`/chat?conversation=${ID}`, 'chat'],
    [`/tasks?session=${ID}`, 'task'],
  ])('links %s, a page of this dashboard', (path, label) => {
    const a = show(`- Checkout: done (source: ${ORIGIN}${path})`).querySelector('a')!;
    expect(a.getAttribute('href')).toBe(`${ORIGIN}${path}`);
    expect(a.textContent).toBe(label);
    expect(a.getAttribute('rel')).toBe('noopener noreferrer');
    expect(a.getAttribute('target')).toBe('_blank');
  });

  it('links another site under its real address', () => {
    const box = show('**Done**\n- PR #42: merged (source: https://github.com/acme/shop/pull/42).');
    expect(box.querySelector('strong')?.textContent).toBe('Done');
    expect(box.querySelector('a')?.getAttribute('href')).toBe('https://github.com/acme/shop/pull/42');
    expect(box.textContent).toBe('Done\n- PR #42: merged (source: github.com/acme/shop/pull/42).');
  });

  it.each([
    'javascript:alert(1)',
    'data:text/html,x',
    'ftp://files.example/x',
    '//evil.example/x',
    '/api/engine/events/query',
    `${ORIGIN}/api/documents/${ID}`,
    `${ORIGIN}/settings/platforms`,
    `${ORIGIN}/sources/secret/${ID}`,
    `${ORIGIN}/sources/event/..%2f..%2fapi/x`,
    `${ORIGIN}/chat?conversation=${ID}&next=https:evil`,
    'https://github.com@evil.example/acme',
    'https://user:pass@evil.example/',
    'https://exаmple.com/look-alike',
    'https://evil.example\\@github.com/',
    'https://',
  ])('keeps %s as text', (text) => {
    const box = show(`see ${text} now`);
    expect(box.querySelector('a')).toBeNull();
    expect(box.textContent).toBe(`see ${text} now`);
  });

  it('never turns stored text into markup or a disguised link', () => {
    const box = show('<img src=x onerror=alert(1)> [github.com](https://evil.example/x) <a href="https://evil.example">ok</a>');
    expect(box.querySelector('img')).toBeNull();
    for (const a of box.querySelectorAll('a')) expect(a.textContent).toContain('evil.example');
  });

  it('shortens a long address but keeps its site first', () => {
    const link = safeLink(`https://github.com/${'a'.repeat(200)}`, ORIGIN)!;
    expect(link.label).toHaveLength(60);
    expect(link.label.startsWith('github.com/')).toBe(true);
  });

  it('never cuts the site itself, however long', () => {
    const host = `github.com.${'a'.repeat(60)}.evil.example`;
    expect(safeLink(`https://${host}/acme/shop`, ORIGIN)!.label).toBe(`${host}…`);
    expect(safeLink(`https://${host}/`, ORIGIN)!.label).toBe(host);
  });

  it('names the page in Arabic in an Arabic reply', () => {
    const box = show(`- الدفع: مكتمل (المصدر: ${ORIGIN}/sources/event/${ID})، ثم`);
    expect(box.querySelector('a')?.textContent).toBe('الحدث');
    expect(box.textContent).toBe('- الدفع: مكتمل (المصدر: الحدث)، ثم');
  });
});
