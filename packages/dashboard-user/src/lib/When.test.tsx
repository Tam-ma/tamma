import { afterEach, describe, expect, it, vi } from 'vitest';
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
    ['2026-12-08T12:00:00Z', '1 week ago'],
    ['2026-10-31T12:00:00Z', '1 month ago'],
  ])('%s is %s', (at, expected) => expect(ago(at, NOW, 'en')).toBe(expected));

  // The person's own calendar days, in New York: the clocks change on 8 March and 1 November 2026.
  it.each([
    ['2026-12-19T23:30:00-05:00', '2026-12-21T23:00:00-05:00', '2 days ago'],
    ['2026-12-20T00:10:00-05:00', '2026-12-21T23:50:00-05:00', 'yesterday'],
    ['2026-12-20T23:50:00-05:00', '2026-12-21T00:10:00-05:00', '20 minutes ago'],
    ['2026-12-21T00:10:00-05:00', '2026-12-21T23:50:00-05:00', '23 hours ago'],
    ['2026-03-07T23:30:00-05:00', '2026-03-09T00:15:00-04:00', '2 days ago'], // 23 h 45 min
    ['2026-11-01T00:10:00-04:00', '2026-11-01T23:50:00-05:00', '24 hours ago'], // one day of 25 h
    ['2026-10-31T23:30:00-04:00', '2026-11-02T00:10:00-05:00', '2 days ago'],
    ['2026-12-21T23:00:00-05:00', '2026-12-23T00:30:00-05:00', '2 days ago'],
    ['2026-12-23T00:30:00-05:00', '2026-12-21T23:00:00-05:00', 'in 2 days'],
  ])('%s seen at %s is %s', (at, now, expected) => {
    vi.stubEnv('TZ', 'America/New_York');
    try {
      expect(ago(at, new Date(now), 'en')).toBe(expected);
    } finally {
      vi.unstubAllEnvs();
    }
  });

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
