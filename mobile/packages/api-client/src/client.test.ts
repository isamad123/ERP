import { ApiClient, ApiError, OfflineError, fetchTransport } from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, StoredSession } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown, headers: Record<string, string> = {}): HttpResponse => ({ status, headers, body: encoder.encode(JSON.stringify(body)) });
const empty = (status: number): HttpResponse => ({ status, headers: {}, body: new Uint8Array() });

function rig(answers: (HttpResponse | Error)[]) {
  const sent: HttpRequest[] = [];
  let session: StoredSession | null = { accessToken: 'access-1', refreshToken: 'refresh-1', sessionId: 's' };
  const wiped: number[] = [];
  const updates: (string | undefined)[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const next = answers.shift();
      if (next === undefined) throw new Error('no answer left');
      if (next instanceof Error) throw next;
      return next;
    },
    clock: { now: () => new Date('2026-12-14T08:00:00Z') },
    tokens: { read: async () => session, write: async (s) => { session = s; }, clear: async () => { session = null; } },
    device: { installId: 'inst-1', platform: 'android', appVersion: '1.4.0', osVersion: '14', model: 'Test' },
    sha256: async () => 'x',
    onWipe: () => { wiped.push(1); },
    onUpdateRequired: (v) => { updates.push(v); },
  };
  return { api: new ApiClient(env), sent, wiped, updates, session: () => session };
}

describe('API client layer (S1.65a, FR-HRM-API-12)', () => {
  it('FR-HRM-API-01: every request names the API version, and a signed-in request carries the device-bound token', async () => {
    const r = rig([json(200, { ok: true })]);
    await r.api.policy();
    expect(r.sent[0]?.headers['api-version']).toBe('1');
    expect(r.sent[0]?.headers.authorization).toBe('Bearer access-1');
  });

  it('FR-HRM-API-07: a 429 answer carries the limit and the seconds to wait as an ApiError', async () => {
    const r = rig([json(429, { title: 'errors.api.rate_limited', limit: 'device', retryAfterSeconds: 42 }, { 'retry-after': '42' })]);
    const error = await r.api.policy().catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ status: 429, code: 'errors.api.rate_limited', retryAfterSeconds: 42 });
  });

  it('FR-HRM-MOB-28: a wipe order is reported to the app once and is not retried', async () => {
    const r = rig([json(401, { title: 'errors.iam.device.wipe_required' })]);
    await expect(r.api.policy()).rejects.toMatchObject({ status: 401, code: 'errors.iam.device.wipe_required' });
    expect(r.wiped).toHaveLength(1);
    expect(r.sent).toHaveLength(1);
  });

  it('FR-HRM-MOB-08: 426 names the lowest version and tells the app', async () => {
    const r = rig([json(426, { title: 'errors.iam.device.update_required', minVersion: '2.0.0' })]);
    await expect(r.api.policy()).rejects.toMatchObject({ status: 426 });
    expect(r.updates).toEqual(['2.0.0']);
  });

  it('FR-HRM-MSEC-03: an expired access token (a bare 401) is renewed once with the refresh token and the installation, then the request repeats', async () => {
    const r = rig([empty(401), json(200, { accessToken: 'access-2', refreshToken: 'refresh-2', sessionId: 's' }), json(200, { ok: true })]);
    await r.api.policy();
    expect(JSON.parse(r.sent[1]?.body as string)).toMatchObject({ refreshToken: 'refresh-1', device: { installId: 'inst-1' } });
    expect(r.sent[2]?.headers.authorization).toBe('Bearer access-2');
    expect(r.session()?.refreshToken).toBe('refresh-2');
  });

  it('FR-HRM-MSEC-03: a 401 that names a reason (session ended) is not retried', async () => {
    const r = rig([json(401, { title: 'errors.iam.session.ended' })]);
    await expect(r.api.policy()).rejects.toMatchObject({ code: 'errors.iam.session.ended' });
    expect(r.sent).toHaveLength(1);
  });

  it('FR-HRM-OFF-16: a network failure is OfflineError, never a server answer', async () => {
    const r = rig([new Error('socket hang up')]);
    await expect(r.api.policy()).rejects.toBeInstanceOf(OfflineError);
  });

  it('FR-HRM-API-03: a command carries its idempotency key, capture time, the phone clock and the version it read', async () => {
    const receipt = { key: 'k-12345678', command: 'c', outcome: 'accepted', receivedAt: '2026-12-14T08:00:01Z' };
    const r = rig([json(201, receipt)]);
    await r.api.command('PUT', '/api/x/1', { a: 1 }, { idempotencyKey: 'k-12345678', capturedAt: new Date('2026-12-14T07:55:00Z'), ifMatch: 7 });
    expect(r.sent[0]?.headers).toMatchObject({ 'idempotency-key': 'k-12345678', 'x-captured-at': '2026-12-14T07:55:00.000Z', 'x-device-time': '2026-12-14T08:00:00.000Z', 'if-match': '"7"' });
  });

  it('FR-HRM-MSEC-02: sign-out clears the stored tokens', async () => {
    const r = rig([]);
    await r.api.signOut();
    expect(r.session()).toBeNull();
  });

  it('D-02: the transport sends only to its fixed host and refuses a path that names another host', async () => {
    const fetchImpl = jest.fn(async () => new Response('{}', { status: 200 }));
    const transport = fetchTransport('acme.example.com', fetchImpl as unknown as typeof fetch);
    await transport({ method: 'GET', path: '/api/x', headers: {} });
    expect(fetchImpl).toHaveBeenCalledWith('https://acme.example.com/api/x', expect.anything());
    await expect(transport({ method: 'GET', path: '//evil.example.com/x', headers: {} })).rejects.toThrow();
    await expect(transport({ method: 'GET', path: 'http://evil.example.com/x', headers: {} })).rejects.toThrow();
    expect(() => fetchTransport('evil.example.com/path')).toThrow();
  });
});
