import { ApiError, OfflineError, checkHost, fetchTransport, lookupTenantEndpoint, mayChangeHost, normalizeCode, parseSetupQr, readManagedConfig } from './index.ts';
import type { HttpRequest, HttpResponse } from './index.ts';

const encoder = new TextEncoder();
const answer = (status: number, body: unknown, headers: Record<string, string> = {}): HttpResponse => ({ status, headers, body: encoder.encode(typeof body === 'string' ? body : JSON.stringify(body)) });

describe('Tenant endpoint setup (S1.65b item 6, MSEC-01, MSEC-15, R-622)', () => {
  it.each([
    ['acme.erp.example', 'acme.erp.example'],
    ['  HTTPS://Acme.ERP.example/ ', 'acme.erp.example'],
    ['acme.erp.example:443', 'acme.erp.example'],
    ['hr.acme.example:8443', 'hr.acme.example:8443'],
    ['xn--mnchen-3ya.example', 'xn--mnchen-3ya.example'],
  ])('FR-HRM-MSEC-01: %s is accepted as %s', (input, host) => {
    expect(checkHost(input)).toEqual({ ok: true, host });
  });

  it.each([
    ['', 'empty'],
    ['http://acme.erp.example', 'scheme'],
    ['ftp://acme.erp.example', 'scheme'],
    ['javascript:alert(1)', 'scheme'],
    ['https://user:pw@acme.erp.example', 'credentials'],
    ['acme.erp.example@evil.example', 'credentials'],
    ['https://acme.erp.example/api', 'path'],
    ['acme.erp.example?x=1', 'path'],
    ['acme.erp.example#x', 'path'],
    ['acme.erp.example\\evil', 'path'],
    ['192.168.1.10', 'ip'],
    ['[::1]', 'ip'],
    ['::1', 'ip'],
    ['localhost', 'local'],
    ['app.localhost', 'local'],
    ['intranet', 'shape'],
    ['-acme.example', 'shape'],
    ['acme_hr.example', 'shape'],
    ['acmé.example', 'shape'],
    ['acme.example:0', 'port'],
    ['acme.example:99999', 'port'],
    ['acme.example:abc', 'scheme'],
    ['acme.123', 'shape'],
  ])('FR-HRM-MSEC-01: %s is refused (%s): a wrong or unsafe host never receives credentials', (input, reason) => {
    expect(checkHost(input)).toEqual({ ok: false, reason });
  });

  it('FR-HRM-MOB-01: a company code is looked up only in the shape codes have; the answer host passes the same checks', async () => {
    expect(normalizeCode(' ACME7 ')).toBe('acme7');
    expect(normalizeCode('acme-uat')).toBeNull();
    const sent: HttpRequest[] = [];
    const host = await lookupTenantEndpoint(async (r) => { sent.push(r); return answer(200, { host: 'Acme.erp.example' }); }, 'ACME');
    expect(host).toBe('acme.erp.example');
    expect(sent[0]?.path).toBe('/api/public/tenant-endpoint?code=acme');
    expect(sent[0]?.headers.authorization).toBeUndefined();
    await expect(lookupTenantEndpoint(async () => answer(200, { host: 'http://evil.example' }), 'acme')).rejects.toMatchObject({ code: 'errors.tenant_endpoint.bad_answer' });
    await expect(lookupTenantEndpoint(async () => answer(200, { host: '10.0.0.1' }), 'acme')).rejects.toMatchObject({ code: 'errors.tenant_endpoint.bad_answer' });
  });

  it('FR-HRM-MOB-01: unknown, limited, redirected and unreachable lookups are told apart only as the server tells them', async () => {
    let calls = 0;
    await expect(lookupTenantEndpoint(async () => { calls++; return answer(200, {}); }, 'a')).rejects.toMatchObject({ code: 'errors.tenant_endpoint.not_found' });
    expect(calls).toBe(0); // a code that cannot exist is not sent
    await expect(lookupTenantEndpoint(async () => answer(404, { status: 404, title: 'errors.tenant_endpoint.not_found' }), 'nobody')).rejects.toMatchObject({ status: 404, code: 'errors.tenant_endpoint.not_found' });
    const limited = await lookupTenantEndpoint(async () => answer(429, { title: 'errors.api.rate_limited' }, { 'retry-after': '37' }), 'acme').catch((e: unknown) => e);
    expect(limited).toBeInstanceOf(ApiError);
    expect((limited as ApiError).retryAfterSeconds).toBe(37);
    await expect(lookupTenantEndpoint(async () => answer(302, '', { location: 'https://evil.example' }), 'acme')).rejects.toMatchObject({ code: 'errors.client.redirect_refused' });
    await expect(lookupTenantEndpoint(async () => { throw new Error('no route'); }, 'acme')).rejects.toBeInstanceOf(OfflineError);
  });

  it('FR-HRM-MOB-01: a setup QR code is only the documented form; a URL on a sticker is not accepted', () => {
    expect(parseSetupQr('erp-setup:1;host=acme.erp.example')).toEqual({ host: 'acme.erp.example' });
    expect(parseSetupQr('ERP-SETUP:1;code=Acme')).toEqual({ code: 'acme' });
    expect(parseSetupQr('https://acme.erp.example')).toBeNull();
    expect(parseSetupQr('erp-setup:1;host=http://acme.erp.example')).toBeNull();
    expect(parseSetupQr('erp-setup:1;host=acme.erp.example;code=x')).toBeNull();
    expect(parseSetupQr('erp-setup:2;host=acme.erp.example')).toBeNull();
    expect(parseSetupQr(null)).toBeNull();
  });

  it('FR-HRM-MSEC-15: managed configuration sets and locks the endpoint; an unusable value is reported, never used', () => {
    expect(readManagedConfig({ tenant_host: 'acme.erp.example', tenant_code: 'other' })).toEqual({ target: { host: 'acme.erp.example' }, locked: true, unusable: false });
    expect(readManagedConfig({ tenant_code: 'Acme' })).toEqual({ target: { code: 'acme' }, locked: true, unusable: false });
    expect(readManagedConfig({ tenant_host: 'http://acme.erp.example' })).toEqual({ target: null, locked: false, unusable: true });
    expect(readManagedConfig({ tenant_host: 42 })).toEqual({ target: null, locked: false, unusable: false });
    expect(readManagedConfig(null)).toEqual({ target: null, locked: false, unusable: false });
  });

  it('FR-HRM-MOB-28: the host changes only after a wipe', () => {
    expect(mayChangeHost(null, 'a.example', false)).toBe(true);
    expect(mayChangeHost('a.example', 'a.example', false)).toBe(true);
    expect(mayChangeHost('a.example', 'b.example', false)).toBe(false);
    expect(mayChangeHost('a.example', 'b.example', true)).toBe(true);
  });

  it('FR-HRM-MSEC-01: the transport never follows a redirect and the client refuses a 3xx answer', async () => {
    const seen: RequestInit[] = [];
    const fake = (async (_url: string, init: RequestInit) => {
      seen.push(init);
      return new Response(null, { status: 307, headers: { location: 'https://evil.example/api/iam/auth/sign-in' } });
    }) as unknown as typeof fetch;
    const transport = fetchTransport('acme.erp.example', fake);
    const response = await transport({ method: 'POST', path: '/api/iam/auth/sign-in', headers: {}, body: '{}' });
    expect(seen[0]?.redirect).toBe('manual');
    expect(response.status).toBe(307);
    await expect(transport({ method: 'GET', path: '//evil.example/x', headers: {} })).rejects.toThrow();
    expect(() => fetchTransport('https://acme.erp.example')).toThrow();
  });
});
