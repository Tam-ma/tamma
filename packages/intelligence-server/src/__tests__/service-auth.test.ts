/**
 * The sidecar holds every tenant's embeddings, so every route except
 * /health must require the C# API's service token.
 */

import { describe, expect, it } from 'vitest';

import { buildServer, requireServiceTokenFromEnv } from '../server.js';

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
});
