import { legacyRedirect, siteRoutes } from './public-pages';

export default {
  async fetch(request: Request, env: { ASSETS: { fetch: typeof fetch } }): Promise<Response> {
    const asset = await env.ASSETS.fetch(request);
    if (asset.status !== 404) return asset;

    const url = new URL(request.url);
    const path = url.pathname.replace(/\/$/, '') || '/';
    if (siteRoutes.has(path) || /^\/(?:saas|desktop)\/workflows\/[\w-]+\/map$/.test(path)) {
      return env.ASSETS.fetch(new Request(new URL('/', url.origin), request));
    }
    // Pages that lived at the site root before the SaaS/Desktop split.
    const moved = legacyRedirect(path);
    if (moved) return Response.redirect(new URL(moved + url.search + url.hash, url.origin).toString(), 301);
    return asset;
  },
};
