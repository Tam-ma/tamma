/**
 * A moment in the person's own date format, and how long ago it was:
 * "Dec 21, 2026, 11:40 AM (20 minutes ago)".
 */

import type { JSX } from 'react';

const UNITS: Array<[Intl.RelativeTimeFormatUnit, number]> = [
  ['year', 31_536_000],
  ['month', 2_592_000],
  ['week', 604_800],
  ['day', 86_400],
  ['hour', 3_600],
  ['minute', 60],
];

/** "20 minutes ago", "yesterday", "just now", or "in 3 days". */
export function ago(at: string | Date, now: Date = new Date(), locale?: string): string {
  const seconds = Math.round((new Date(at).getTime() - now.getTime()) / 1000);
  const unit = UNITS.find(([, size]) => Math.abs(seconds) >= size);
  if (unit === undefined) return 'just now';
  return new Intl.RelativeTimeFormat(locale, { numeric: 'auto' }).format(Math.trunc(seconds / unit[1]), unit[0]);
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
