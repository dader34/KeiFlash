// Serves the static app; the tune image comes from Cloudflare KV because it is not in the public repo.
export default {
  async fetch(req, env) {
    const {pathname} = new URL(req.url);
    if (pathname.startsWith('/tune/')) {
      const body = await env.TUNE.get(pathname.slice(6), 'arrayBuffer');
      if (!body) return new Response('Not found', {status: 404});
      return new Response(body, {headers: {'content-type': 'application/gzip', 'cache-control': 'no-cache'}});
    }
    return env.ASSETS.fetch(req);
  },
};
