// The console's API client (slice S1.17a, review finding 2): one refresh at a time, so two calls that meet an expired access token
// never present the same refresh cookie twice (the server would end the session as a reused token).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { call, refresh, setAccess, supportSessionUrl } from './api';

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
