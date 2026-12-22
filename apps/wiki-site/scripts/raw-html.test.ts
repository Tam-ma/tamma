import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import Markdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import rehypeRaw from 'rehype-raw';

// The pages render with these plugins. rehype-raw reaches into parse5's internals, so an upgrade
// of either can break every page that holds HTML while the build stays green.
test('a page with HTML between its Markdown renders', () => {
  const page = 'Before <b>bold</b> and *more*.\n\n<details><summary>Open</summary>\n\n| a |\n|---|\n| 1 |\n\n</details>\n\n<p>One</p>two\n\nAfter.';

  const html = renderToStaticMarkup(
    createElement(Markdown, { remarkPlugins: [remarkGfm], rehypePlugins: [rehypeRaw] }, page),
  );

  assert.match(html, /<p>Before <b>bold<\/b> and <em>more<\/em>\.<\/p>/);
  assert.match(html, /<details><summary>Open<\/summary>[\s\S]*<td>1<\/td>[\s\S]*<\/details>/);
  assert.match(html, /<p>One<\/p>two/);
  assert.match(html, /<p>After\.<\/p>/);
});
