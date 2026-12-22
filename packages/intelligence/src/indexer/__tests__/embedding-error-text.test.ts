/**
 * A provider's error answer can repeat the text it was sent, so none of it may reach an error,
 * which callers log and store.
 */

import { describe, it, expect, afterEach, vi } from 'vitest';
import { CohereEmbeddingProvider } from '../embedding/cohere-embedding-provider.js';
import { OllamaEmbeddingProvider } from '../embedding/ollama-embedding-provider.js';
import { OpenAIEmbeddingProvider } from '../embedding/openai-embedding-provider.js';

const MARKER = 'private-text-marker';

/** Everything an error holds, causes included. */
function everythingIn(error: unknown): string {
  const parts: string[] = [];
  for (let at = error; at instanceof Error; at = at.cause) {
    parts.push(at.message, at.stack ?? '', JSON.stringify({ ...at, cause: undefined }));
  }
  return parts.join('\n');
}

async function failureOf(answer: () => Response, Provider: new () => CohereEmbeddingProvider | OllamaEmbeddingProvider | OpenAIEmbeddingProvider): Promise<unknown> {
  vi.useFakeTimers();
  vi.stubGlobal('fetch', vi.fn(async () => answer()));
  const provider = new Provider();
  await provider.initialize({ apiKey: 'test-key', model: 'sample-model' });
  const failure = provider.embed(MARKER).then(
    () => undefined,
    (error: unknown) => error,
  );
  await vi.runAllTimersAsync();
  return failure;
}

describe.each([
  ['cohere', CohereEmbeddingProvider],
  ['openai', OpenAIEmbeddingProvider],
  ['ollama', OllamaEmbeddingProvider],
])('%s error text', (_name, Provider) => {
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it.each([400, 401, 500])('keeps the answer of an HTTP %i out of the error', async (status) => {
    const body = JSON.stringify({ message: MARKER, error: { message: MARKER, type: MARKER } });
    const error = await failureOf(() => new Response(body, { status, statusText: MARKER }), Provider);

    expect(error).toBeInstanceOf(Error);
    expect((error as Error).message).toContain(`HTTP ${status}`);
    expect(everythingIn(error)).not.toContain(MARKER);
  });

  it('keeps an answer that is not JSON out of the error', async () => {
    const error = await failureOf(() => new Response(MARKER, { status: 200 }), Provider);

    expect((error as Error).message).toContain('not valid JSON');
    expect(everythingIn(error)).not.toContain(MARKER);
  });
});
