import { describe, it, expect, afterEach } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { ChatText, safeDashboardHref } from './chatText';

const ORIGIN = window.location.origin;

afterEach(cleanup);

describe('safeDashboardHref', () => {
  it('accepts rooted dashboard paths and same-origin absolute URLs', () => {
    expect(safeDashboardHref('/chat?conversation=abc', ORIGIN)).toBe('/chat?conversation=abc');
    expect(safeDashboardHref(`${ORIGIN}/events/42`, ORIGIN)).toBe('/events/42');
  });

  it.each([
    'https://evil.example/x',
    'http://evil.example/x',
    'javascript:alert(1)',
    'JaVaScRiPt:alert(1)',
    'data:text/html,<script>alert(1)</script>',
    '//evil.example/x',
    '/\\evil.example',
    'mailto:a@b.c',
    '',
    '/a b',
  ])('rejects %j', (target) => {
    expect(safeDashboardHref(target, ORIGIN)).toBeNull();
  });
});

describe('ChatText', () => {
  it('renders **bold** as <strong> without showing asterisks', () => {
    const { container } = render(<ChatText text="**Live status** now" />);
    expect(container.querySelector('strong')?.textContent).toBe('Live status');
    expect(container.textContent).toBe('Live status now');
  });

  it('renders a same-origin link as an anchor with rel=noopener noreferrer', () => {
    const { container } = render(<ChatText text="see [the run](/events/7)." />);
    const a = container.querySelector('a');
    expect(a?.getAttribute('href')).toBe('/events/7');
    expect(a?.getAttribute('rel')).toBe('noopener noreferrer');
    expect(a?.textContent).toBe('the run');
  });

  it('never makes a foreign or script link clickable and keeps its source visible', () => {
    const { container } = render(
      <ChatText text="[x](https://evil.example/p) [y](javascript:alert(1)) [z](//evil.example)" />,
    );
    expect(container.querySelector('a')).toBeNull();
    expect(container.textContent).toContain('https://evil.example/p');
  });

  it('treats raw HTML as literal text', () => {
    const { container } = render(<ChatText text={'<img src=x onerror=alert(1)> <b>hi</b>'} />);
    expect(container.querySelector('img')).toBeNull();
    expect(container.querySelector('b')).toBeNull();
    expect(container.textContent).toContain('<img src=x onerror=alert(1)>');
  });

  it('shows escaped characters literally, so stored text cannot forge a link', () => {
    const { container } = render(<ChatText text={'title \\[click\\]\\(/chat\\) done'} />);
    expect(container.querySelector('a')).toBeNull();
    expect(container.textContent).toBe('title [click](/chat) done');
  });

  it('does not render a stored label that tries to close the bracket early', () => {
    const { container } = render(<ChatText text={'[a\\]\\(https://evil.example\\)b](/chat)'} />);
    const a = container.querySelector('a');
    expect(a?.getAttribute('href')).toBe('/chat');
    expect(a?.textContent).toBe('a](https://evil.example)b');
  });
});
