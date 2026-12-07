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
