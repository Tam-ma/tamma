/**
 * A moment in the person's own date format, and how long ago it was:
 * "Dec 21, 2026, 11:40 AM (20 minutes ago)".
 */

import type { JSX } from 'react';

/** The calendar day of a moment in the person's time zone, as a number of days. */
function day(date: Date): number {
  return Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()) / 86_400_000;
}

/**
 * "20 minutes ago", "yesterday", "just now", or "in 3 days". Days are the person's own calendar
 * days, not periods of 24 hours: late on the 19th is "2 days ago" all through the 21st.
 */
export function ago(at: string | Date, now: Date = new Date(), locale?: string): string {
  const then = new Date(at);
  const seconds = Math.round((then.getTime() - now.getTime()) / 1000);
  const days = day(then) - day(now);
  // "last week" would again mean a calendar week, so only days get words like "yesterday".
  const say = (value: number, unit: Intl.RelativeTimeFormatUnit): string =>
    new Intl.RelativeTimeFormat(locale, { numeric: unit === 'day' ? 'auto' : 'always' }).format(Math.trunc(value), unit);

  if (Math.abs(seconds) < 60) return 'just now';
  if (Math.abs(seconds) < 3_600) return say(seconds / 60, 'minute');
  if (days === 0 || Math.abs(seconds) < 12 * 3_600) return say(seconds / 3_600, 'hour');
  if (Math.abs(days) < 7) return say(days, 'day');
  if (Math.abs(days) < 30) return say(days / 7, 'week');
  if (Math.abs(days) < 365) return say(days / 30, 'month');
  return say(days / 365, 'year');
}

export function When({
  at,
  dateOnly = false,
  seconds = false,
}: {
  at: string;
  dateOnly?: boolean;
  seconds?: boolean;
}): JSX.Element {
  const date = new Date(at);
  if (Number.isNaN(date.getTime())) return <>—</>;
  const text = date.toLocaleString(undefined, { dateStyle: 'medium', ...(dateOnly ? {} : { timeStyle: seconds ? 'medium' : 'short' }) });
  return (
    <time dateTime={date.toISOString()}>
      {text} <span className="text-gray-500 whitespace-nowrap">({ago(date)})</span>
    </time>
  );
}
