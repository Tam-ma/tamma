/**
 * The sidecar holds every tenant's embeddings, so every route except
 * /health must require the C# API's service token.
 */

import { afterEach, describe, expect, it, vi } from 'vitest';

import { buildServer, requireServiceTokenFromEnv, startServer } from '../server.js';

const TOKEN = 'test-service-token-0123456789';

describe('service auth', () => {
  it('rejects KB calls without the token', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    const res = await app.inject({ method: 'POST', url: '/kb/vector-db/search', payload: { collection: 'x', query: 'q' } });
    expect(res.statusCode).toBe(401);
    await app.close();
  });

  it('rejects KB calls with a wrong token', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    const res = await app.inject({
      method: 'DELETE',
      url: '/kb/vector-db/delete',
      headers: { authorization: 'Bearer wrong-token' },
      payload: { collection: 'x', ids: ['a'] },
    });
    expect(res.statusCode).toBe(401);
    await app.close();
  });

  it('rejects an empty bearer and a non-bearer scheme', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    for (const authorization of ['Bearer ', `Basic ${TOKEN}`, TOKEN]) {
      const res = await app.inject({ method: 'GET', url: '/kb/vector-db/status', headers: { authorization } });
      expect(res.statusCode).toBe(401);
    }
    await app.close();
  });

  it('keeps /health open even with a query string, and only for GET', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    expect((await app.inject({ method: 'GET', url: '/health?t=1' })).statusCode).toBe(200);
    expect((await app.inject({ method: 'POST', url: '/health' })).statusCode).toBe(401);
    await app.close();
  });

  it('accepts KB calls with the token', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    const res = await app.inject({
      method: 'GET',
      url: '/kb/vector-db/status',
      headers: { authorization: `Bearer ${TOKEN}` },
    });
    expect(res.statusCode).toBe(200);
    await app.close();
  });

  it('leaves /health open for the container health check', async () => {
    const app = await buildServer({ logger: false, services: {}, serviceToken: TOKEN });
    const res = await app.inject({ method: 'GET', url: '/health' });
    expect(res.statusCode).toBe(200);
    await app.close();
  });

  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it('startServer refuses to boot without a token', async () => {
    vi.stubEnv('INTELLIGENCE_SERVICE_TOKEN', '');
    await expect(startServer({ port: 0, host: '127.0.0.1', services: {} })).rejects.toThrow(
      /INTELLIGENCE_SERVICE_TOKEN/,
    );
  });

  it('refuses to start without a token', () => {
    expect(() => requireServiceTokenFromEnv({})).toThrow(/INTELLIGENCE_SERVICE_TOKEN/);
    expect(() => requireServiceTokenFromEnv({ INTELLIGENCE_SERVICE_TOKEN: 'short' })).toThrow();
    expect(requireServiceTokenFromEnv({ INTELLIGENCE_SERVICE_TOKEN: TOKEN })).toBe(TOKEN);
  });
});

describe('DELETE /kb/vector-db/collections/:name (tenant purge)', () => {
  it('deletes an existing collection and treats a missing one as done', async () => {
    const names = ['tenant_abc'];
    const vectorStore = {
      listCollections: async () => [...names],
      deleteCollection: async (name: string) => {
        names.splice(names.indexOf(name), 1);
      },
      createCollection: async () => undefined,
      upsert: async () => undefined,
      delete: async () => undefined,
      search: async () => [],
    };
    const app = await buildServer({ logger: false, services: { vectorStore }, serviceToken: TOKEN });
    const auth = { authorization: `Bearer ${TOKEN}` };

    const first = await app.inject({ method: 'DELETE', url: '/kb/vector-db/collections/tenant_abc', headers: auth });
    expect(first.statusCode).toBe(200);
    expect(first.json()).toEqual({ deleted: true });
    expect(names).toEqual([]);

    const again = await app.inject({ method: 'DELETE', url: '/kb/vector-db/collections/tenant_abc', headers: auth });
    expect(again.json()).toEqual({ deleted: false });

    const noAuth = await app.inject({ method: 'DELETE', url: '/kb/vector-db/collections/tenant_abc' });
    expect(noAuth.statusCode).toBe(401);
    await app.close();
  });

  it('answers 503 for a collection delete when the configured store failed to start', async () => {
    const app = await buildServer({
      logger: false,
      services: {},
      serviceToken: TOKEN,
      vectorStoreExpected: true,
    });
    const res = await app.inject({
      method: 'DELETE',
      url: '/kb/vector-db/collections/tenant_abc',
      headers: { authorization: `Bearer ${TOKEN}` },
    });
    expect(res.statusCode).toBe(503);
    await app.close();
  });
});
