/**
 * chatText — a deliberately tiny, SAFE renderer for agent chat replies (D15-26).
 *
 * The status-answer job writes replies with two bits of inline formatting only:
 *   **bold**            and            [label](link)
 * and backslash-escapes every other markdown-significant character in text it
 * took from stored records (so a stored title can never forge a link).
 *
 * Rules (the whole security model):
 *   - Output is React elements only. There is NO raw HTML path: `<` is literal text.
 *   - A link is clickable only when it resolves to the dashboard's OWN origin
 *     (a rooted path such as `/chat?...`, or an absolute http(s) URL on this origin).
 *     Anything else — other hosts, `javascript:`, `data:`, protocol-relative `//x` —
 *     renders as its literal source text, never as an anchor.
 *   - Anchors carry `rel="noopener noreferrer"`.
 */

import type { JSX, ReactNode } from 'react';

const TOKEN = /\*\*((?:\\.|[^*\\])+)\*\*|\[((?:\\.|[^\]\\])+)\]\(([^)\s]+)\)/g;
const ESCAPABLE = /\\([\\`*_{}[\]()<>#+\-.!|~])/g;

function unescapeText(text: string): string {
  return text.replace(ESCAPABLE, '$1');
}

/**
 * Resolve a link target to a same-origin, http(s) URL string, or null when it must not be a link.
 * Exported for tests.
 */
export function safeDashboardHref(target: string, origin: string): string | null {
  const raw = unescapeText(target);
  if (raw.length === 0 || /[\u0000-\u001f\u007f\s\\]/.test(raw)) return null;
  // Protocol-relative and backslash tricks are never same-origin links.
  if (raw.startsWith('//')) return null;
  let url: URL;
  try {
    url = new URL(raw, origin);
  } catch {
    return null;
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
  if (url.origin !== origin) return null;
  return `${url.pathname}${url.search}${url.hash}`;
}

export function renderChatText(text: string, origin: string = window.location.origin): ReactNode[] {
  const out: ReactNode[] = [];
  let last = 0;
  let key = 0;
  for (const match of text.matchAll(TOKEN)) {
    const index = match.index ?? 0;
    if (index > last) out.push(unescapeText(text.slice(last, index)));
    if (match[1] !== undefined) {
      out.push(<strong key={key++}>{unescapeText(match[1])}</strong>);
    } else {
      const href = safeDashboardHref(match[3] ?? '', origin);
      if (href === null) {
        // Not a safe target: show the source text verbatim so nothing is hidden or clickable.
        out.push(unescapeText(match[0]));
      } else {
        out.push(
          <a
            key={key++}
            href={href}
            rel="noopener noreferrer"
            className="text-indigo-700 underline hover:text-indigo-900"
          >
            {unescapeText(match[2] ?? '')}
          </a>,
        );
      }
    }
    last = index + match[0].length;
  }
  if (last < text.length) out.push(unescapeText(text.slice(last)));
  return out;
}

export function ChatText({ text }: { text: string }): JSX.Element {
  return <>{renderChatText(text)}</>;
}
