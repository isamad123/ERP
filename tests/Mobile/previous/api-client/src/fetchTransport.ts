import type { HttpRequest, HttpResponse, Transport } from './types.ts';

/**
 * The app's transport: `fetch` to the one fixed host (HTTPS only, S1.65b validates and may pin the certificate chain). `host` comes from setup,
 * never from a caller; a request path that tries to name another host is refused.
 */
export function fetchTransport(host: string, fetchImpl: typeof fetch = fetch): Transport {
  if (!/^[a-z0-9.-]+(:\d+)?$/i.test(host)) {
    throw new Error('not a host name');
  }
  return async (request: HttpRequest): Promise<HttpResponse> => {
    if (!request.path.startsWith('/') || request.path.startsWith('//')) {
      throw new Error('a request names a path on the fixed host, never another host');
    }
    const response = await fetchImpl(`https://${host}${request.path}`, {
      method: request.method,
      headers: request.headers,
      body: request.body as never,
    });
    const headers: Record<string, string> = {};
    response.headers.forEach((value, key) => {
      headers[key.toLowerCase()] = value;
    });
    return { status: response.status, headers, body: new Uint8Array(await response.arrayBuffer()) };
  };
}
