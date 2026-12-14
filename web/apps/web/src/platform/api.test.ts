// The console's API client (slice S1.17a, review finding 2): one refresh at a time, so two calls that meet an expired access token
// never present the same refresh cookie twice (the server would end the session as a reused token).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { call, ConsoleProblem, pushRelayApi, refresh, setAccess, supportSessionUrl } from './api';

function answer(status: number, body: unknown): Response {
  return new Response(status === 204 ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

afterEach(() => {
  vi.unstubAllGlobals();
  setAccess(null);
});

describe('platform console API client', () => {
  it('FR-ADM-PLT-10 two calls that both meet an expired token send one refresh and both succeed', async () => {
    let refreshes = 0;
    let release: () => void = () => undefined;
    const gate = new Promise<void>((resolve) => { release = resolve; });
    vi.stubGlobal('fetch', vi.fn(async (path: string, init: RequestInit) => {
      if (path === '/api/platform/auth/refresh') {
        refreshes += 1;
        await gate; // both calls are waiting on the refresh at the same moment
        return answer(200, { accessToken: 'fresh', accessTokenExpiresAt: '2026-12-01T10:05:00Z' });
      }

      const auth = (init.headers as Record<string, string>).Authorization;
      return auth === 'Bearer fresh' ? answer(200, { ok: true }) : answer(401, { title: 'errors.platform.session_ended' });
    }));
    setAccess({ accessToken: 'old', accessTokenExpiresAt: '2026-12-01T10:00:00Z' });

    const both = Promise.all([call<{ ok: boolean }>('/api/platform/users'), call<{ ok: boolean }>('/api/platform/audit')]);
    await vi.waitFor(() => expect(refreshes).toBe(1));
    release();
    expect(await both).toEqual([{ ok: true }, { ok: true }]);
    expect(refreshes).toBe(1);
  });

  it('FR-ADM-PLT-10 a refresh after the first has ended is a new one', async () => {
    const fetch = vi.fn(async () => answer(200, { accessToken: 't', accessTokenExpiresAt: '2026-12-01T10:05:00Z' }));
    vi.stubGlobal('fetch', fetch);
    await refresh();
    await refresh();
    expect(fetch).toHaveBeenCalledTimes(2);
  });
});

describe('FR-KRN-TEN-12 the support session address (S1.63b)', () => {
  it('carries the token only in the fragment of the customer address, so no server or referrer sees it', () => {
    const url = new URL(supportSessionUrl({ host: 'acme.erp.example', token: 'a.b+c/d', expiresAt: '2026-12-13T10:00:00Z' }));
    expect(url.origin).toBe('https://acme.erp.example');
    expect(url.pathname).toBe('/');
    expect(url.search).toBe('');
    const values = new URLSearchParams(url.hash.slice(1));
    expect(values.get('support')).toBe('a.b+c/d');
    expect(values.get('until')).toBe('2026-12-13T10:00:00Z');
  });
});

describe('the push relay client (S1.77a)', () => {
  function record(status = 200, body: unknown = { detail: null, requestId: null }) {
    const sent: { path: string; method: string; body: unknown; auth: string | undefined }[] = [];
    vi.stubGlobal('fetch', vi.fn(async (path: string, init: RequestInit) => {
      sent.push({ path, method: init.method ?? 'GET', body: typeof init.body === 'string' ? JSON.parse(init.body) : undefined, auth: (init.headers as Record<string, string>).Authorization });
      return answer(status, body);
    }));
    setAccess({ accessToken: 'tok', accessTokenExpiresAt: '2026-12-14T10:00:00Z' });
    return sent;
  }

  it('reads the relay and a licence with the platform token', async () => {
    const sent = record(200, { licences: [] });
    await pushRelayApi.overview();
    await pushRelayApi.licence('0193-a');
    expect(sent.map((s) => `${s.method} ${s.path}`)).toEqual(['GET /api/platform/push-relay', 'GET /api/platform/push-relay/licences/0193-a']);
    expect(sent.every((s) => s.auth === 'Bearer tok')).toBe(true);
  });

  it('sends block, the unblock request, limits and a key revocation with their reason', async () => {
    const sent = record();
    await pushRelayApi.block('l1', 'abuse reported');
    await pushRelayApi.askUnblock('l1', 'fixed');
    await pushRelayApi.limits('l1', { ratePerMinute: 120, ratePerDay: null }, 'busy season');
    await pushRelayApi.revokeKey('k1', 'key leaked');
    expect(sent.map((s) => [s.method, s.path, s.body])).toEqual([
      ['POST', '/api/platform/push-relay/licences/l1/block', { reason: 'abuse reported' }],
      ['POST', '/api/platform/push-relay/licences/l1/unblock-request', { reason: 'fixed' }],
      ['POST', '/api/platform/push-relay/licences/l1/limits', { ratePerMinute: 120, ratePerDay: null, reason: 'busy season' }],
      ['POST', '/api/platform/push-relay/keys/k1/revoke', { reason: 'key leaked' }],
    ]);
  });

  it('opens and closes a registration window (review H1)', async () => {
    const sent = record(201, { detail: null, requestId: null, window: null });
    await pushRelayApi.openWindow({ licenceCode: 'ACME-ONPREM', hours: 24, reason: 'new server' });
    await pushRelayApi.closeWindow('w1', 'done');
    expect(sent.map((s) => [s.method, s.path, s.body])).toEqual([
      ['POST', '/api/platform/push-relay/windows', { licenceCode: 'ACME-ONPREM', hours: 24, reason: 'new server' }],
      ['POST', '/api/platform/push-relay/windows/w1/close', { reason: 'done' }],
    ]);
  });

  it('turns a refusal into the server key', async () => {
    record(409, { status: 409, title: 'errors.platform.push_relay.already_blocked' });
    const refused = await pushRelayApi.block('l1', 'again').catch((e: unknown) => e);
    expect(refused).toBeInstanceOf(ConsoleProblem);
    expect((refused as ConsoleProblem).status).toBe(409);
    expect((refused as ConsoleProblem).key).toBe('errors.platform.push_relay.already_blocked');
  });
});
