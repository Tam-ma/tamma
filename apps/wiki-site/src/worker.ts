import { pageRoute, publicPages } from './public-pages';

const routes = new Set(['/workflows', ...publicPages.map(pageRoute)]);

export default {
  async fetch(request: Request, env: { ASSETS: { fetch: typeof fetch } }): Promise<Response> {
    const asset = await env.ASSETS.fetch(request);
    if (asset.status !== 404) return asset;

    const url = new URL(request.url);
    const path = url.pathname.replace(/\/$/, '') || '/';
    if (routes.has(path) || /^\/workflows\/[\w-]+\/map$/.test(path)) {
      return env.ASSETS.fetch(new Request(new URL('/', url.origin), request));
    }
    return asset;
  },
};
