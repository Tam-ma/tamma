import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { ago, When } from './When';
import { words } from './words';

const NOW = new Date('2026-12-21T12:00:00Z');

afterEach(cleanup);

describe('dates and codes in words', () => {
  it.each([
    ['2026-12-21T11:59:40Z', 'just now'],
    ['2026-12-21T11:40:00Z', '20 minutes ago'],
    ['2026-12-20T11:00:00Z', 'yesterday'],
    ['2026-12-24T12:00:00Z', 'in 3 days'],
  ])('%s is %s', (at, expected) => expect(ago(at, NOW, 'en')).toBe(expected));

  it("uses the person's own date format, and a dash for no date", () => {
    const at = '2026-01-05T10:00:00Z';
    const { container } = render(<When at={at} />);
    const own = new Date(at).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    expect(container.textContent).toContain(own);
    expect(container.querySelector('time')?.getAttribute('datetime')).toBe('2026-01-05T10:00:00.000Z');
    expect(render(<When at="nope" />).container.textContent).toBe('—');
  });

  it('turns a code into words', () => expect(words('acceptance_decision')).toBe('Acceptance decision'));
});
