export class ApiError extends Error {
  constructor(status, title, detail, retryAfter) {
    super(detail || title);
    this.status = status; this.title = title; this.detail = detail; this.retryAfter = retryAfter;
  }
}

async function request(path, options = {}) {
  const res = await fetch(path, {
    ...options,
    headers: { 'content-type': 'application/json', accept: 'application/json', ...(options.headers || {}) },
  });
  if (!res.ok) {
    let p = {};
    try { p = await res.json(); } catch { /* not JSON */ }
    if (res.status === 429) {
      throw new ApiError(429, 'Too many requests', 'Slow down. Retry in ' + (res.headers.get('retry-after') || 'a minute') + ' seconds.', res.headers.get('retry-after'));
    }
    throw new ApiError(res.status, p.title || res.statusText, p.detail || '', res.headers.get('retry-after'));
  }
  return res;
}

const post = (path, body) => request(path, { method: 'POST', body: JSON.stringify(body) });

export const api = {
  catalog: async () => (await request('/api/catalog')).json(),
  repo: async (repo) => (await post('/api/autopsy/repo', { repo })).json(),
  url: async (url) => (await post('/api/autopsy/url', { url })).json(),
  plan: async (reports) => (await post('/api/plan', { reports })).json(),
  verifyInit: async (domain) => (await post('/api/verify/init', { domain })).json(),
  verifyCheck: async (domain) => (await post('/api/verify/check', { domain })).json(),
  bundle: async (req) => (await post('/api/kiro-bundle', req)).blob(),
};
