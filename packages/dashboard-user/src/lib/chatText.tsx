/**
 * Agent chat replies as React elements: **bold**, and web addresses as links.
 * Everything else, HTML included, stays text.
 *
 * What may be a link:
 *   - http and https only, with no user name or password in the address;
 *   - on this dashboard's own origin, only the pages a status answer links to;
 *   - the text of a link to another site is always its real address, so stored
 *     text cannot make one look like something else.
 */

import type { JSX, ReactNode } from 'react';

const UUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}';

export const UUID_RE = new RegExp(`^${UUID}$`, 'i');

type PageKind = 'event' | 'document' | 'run' | 'work-item' | 'chat' | 'task';

const LABELS: Record<PageKind, { en: string; ar: string }> = {
  event: { en: 'event', ar: 'الحدث' },
  document: { en: 'document', ar: 'المستند' },
  run: { en: 'run', ar: 'التشغيل' },
  'work-item': { en: 'work item', ar: 'المهمة' },
  chat: { en: 'chat', ar: 'المحادثة' },
  task: { en: 'task', ar: 'الموافقة' },
};

const MAX_LABEL = 60;
const TOKEN = /\*\*([^*\n]+)\*\*|https?:\/\/[^\s<>"'`()«»\u200e\u200f\u202a-\u202e\u2066-\u2069]+/gi;
const TRAILING = /[.,;:!?*،؛؟]+$/;

/** The page of this dashboard an address opens, or null when it is not one a status answer links to. */
function pageOf(url: URL): PageKind | null {
  if (new RegExp(`^\\?conversation=${UUID}$`, 'i').test(url.search) && url.pathname === '/chat') return 'chat';
  if (new RegExp(`^\\?session=${UUID}$`, 'i').test(url.search) && url.pathname === '/tasks') return 'task';
  const source = /^\/sources\/(event|document|run|work-item)\/[^/]+$/.exec(url.pathname);
  return source !== null && url.search === '' ? (source[1] as PageKind) : null;
}

export interface SafeLink {
  href: string;
  label: string;
}

/** The link for an address found in a reply, or null when it must stay text. */
export function safeLink(raw: string, origin: string, arabic = false, conversationId?: string): SafeLink | null {
  // Only plain ASCII: a cut or look-alike address is never a link.
  if (!/^https?:\/\/[\x21-\x7e]+$/i.test(raw) || raw.includes('\\')) return null;
  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    return null;
  }
  if (url.username !== '' || url.password !== '') return null;
  if (url.origin === origin) {
    const page = pageOf(url);
    if (page === null) return null;
    // A source page leads back to the conversation it was opened from.
    if (conversationId !== undefined && url.pathname.startsWith('/sources/')) url.searchParams.set('conversation', conversationId);
    return { href: url.href, label: LABELS[page][arabic ? 'ar' : 'en'] };
  }
  const text = `${url.host}${url.pathname === '/' ? '' : url.pathname}${url.search}${url.hash}`;
  // The site is always shown whole; only what follows it is shortened.
  const kept = Math.max(MAX_LABEL - 1, url.host.length);
  return { href: url.href, label: text.length > kept + 1 ? `${text.slice(0, kept)}…` : text };
}

export function ChatText({
  text,
  origin = window.location.origin,
  conversationId,
}: {
  text: string;
  origin?: string;
  conversationId?: string;
}): JSX.Element {
  const arabic = /[\u0600-\u06ff]/.test(text);
  const out: ReactNode[] = [];
  let last = 0;
  for (const match of text.matchAll(TOKEN)) {
    const index = match.index;
    if (match[1] !== undefined) {
      out.push(text.slice(last, index), <strong key={index}>{match[1]}</strong>);
      last = index + match[0].length;
      continue;
    }
    const raw = match[0].replace(TRAILING, '');
    const link = safeLink(raw, origin, arabic, conversationId);
    if (link === null) continue;
    out.push(
      text.slice(last, index),
      // A new tab keeps the conversation and an unsent draft where they are.
      <a
        key={index}
        href={link.href}
        title={link.href}
        target="_blank"
        rel="noopener noreferrer"
        dir="auto"
        className="text-indigo-700 underline hover:text-indigo-900 break-words"
      >
        {link.label}
      </a>,
    );
    last = index + raw.length;
  }
  out.push(text.slice(last));
  return <>{out}</>;
}
