import { ApiError, OfflineError } from './errors.ts';
import type { Transport } from './types.ts';

// Tenant endpoint setup (slice S1.65b Build item 6; R-622, MSEC-01, MSEC-15; D-02). The phone is told its company's host once: by company code through the
// vendor's public lookup, by a QR code from the company's administrator, or by managed configuration (Android Enterprise). The host is then fixed: every
// request goes to it, and a different host is accepted only after the phone's data was wiped (`mayChangeHost`). Nothing here trusts a host name it was
// given before it passed `checkHost`.

export type HostRefusal = 'empty' | 'scheme' | 'credentials' | 'path' | 'port' | 'ip' | 'local' | 'shape';

export type HostCheck = { ok: true; host: string } | { ok: false; reason: HostRefusal };

const LABEL = /^(?!-)[a-z0-9-]{1,63}(?<!-)$/;

/**
 * Checks a host name the person typed, scanned or was configured with. Accepted: a DNS name of at least two labels (letters, digits and hyphens, so an
 * internationalized name only in its `xn--` form), optionally with `https://` before it, a trailing `/` and a port. Refused: any other scheme (plain
 * `http` above all), a user name or password, a path, query or fragment, an IP address, `localhost` and single-label names (a certificate for them
 * cannot be checked against a public name). The answer is the host in lower case, with its port when one was given.
 */
export function checkHost(input: string | null | undefined): HostCheck {
  let text = (input ?? '').trim();
  if (text.length === 0) {
    return { ok: false, reason: 'empty' };
  }
  const scheme = /^([a-z][a-z0-9+.-]*):\/\//i.exec(text);
  if (scheme) {
    if ((scheme[1] ?? '').toLowerCase() !== 'https') {
      return { ok: false, reason: 'scheme' };
    }
    text = text.slice(scheme[0].length);
  } else if (/^[a-z][a-z0-9+.-]*:(?!\d+(\/)?$)/i.test(text)) {
    return { ok: false, reason: 'scheme' }; // mailto:, javascript:, intent: and the like
  }
  if (text.endsWith('/')) {
    text = text.slice(0, -1);
  }
  if (text.includes('@')) {
    return { ok: false, reason: 'credentials' };
  }
  if (/[/?#\\]/.test(text)) {
    return { ok: false, reason: 'path' };
  }
  if (text.startsWith('[') || /^\d{1,3}(\.\d{1,3}){3}(:\d+)?$/.test(text) || (text.match(/:/g)?.length ?? 0) > 1) {
    return { ok: false, reason: 'ip' };
  }
  let port = '';
  const colon = text.lastIndexOf(':');
  if (colon >= 0) {
    port = text.slice(colon + 1);
    text = text.slice(0, colon);
    const n = Number(port);
    if (!/^\d{1,5}$/.test(port) || n < 1 || n > 65535) {
      return { ok: false, reason: 'port' };
    }
    port = n === 443 ? '' : String(n);
  }
  const host = text.toLowerCase();
  if (host === 'localhost' || host.endsWith('.localhost')) {
    return { ok: false, reason: 'local' };
  }
  const labels = host.split('.');
  if (host.length > 253 || labels.length < 2 || !labels.every((l) => LABEL.test(l)) || /^\d+$/.test(labels[labels.length - 1] ?? '')) {
    return { ok: false, reason: 'shape' };
  }
  return { ok: true, host: port ? `${host}:${port}` : host };
}

/** A company code in the shape the server keeps (2 to 30 letters or digits, starting with a letter); null when it cannot be one. Only the shape. */
export function normalizeCode(input: string | null | undefined): string | null {
  const code = (input ?? '').trim().toLowerCase();
  return /^[a-z][a-z0-9]{1,29}$/.test(code) ? code : null;
}

/**
 * Asks the vendor's control-plane host for the company's host (`GET /api/public/tenant-endpoint?code=`). `transport` is bound to the lookup host of the
 * build (never a host from the person). The answer must itself pass `checkHost`. A code that gives nothing is `errors.tenant_endpoint.not_found`, the same
 * for every reason; a call limit is `errors.api.rate_limited` with the seconds to wait; no network is `OfflineError`.
 */
export async function lookupTenantEndpoint(transport: Transport, code: string): Promise<string> {
  const normalized = normalizeCode(code);
  if (normalized === null) {
    throw new ApiError(404, 'errors.tenant_endpoint.not_found');
  }
  let response;
  try {
    response = await transport({ method: 'GET', path: `/api/public/tenant-endpoint?code=${encodeURIComponent(normalized)}`, headers: { accept: 'application/json', 'api-version': '1' } });
  } catch (error) {
    throw new OfflineError(error);
  }
  const text = new TextDecoder().decode(response.body);
  let body: Record<string, unknown> = {};
  try {
    body = text ? (JSON.parse(text) as Record<string, unknown>) : {};
  } catch {
    body = {};
  }
  if (response.status === 200) {
    const checked = checkHost(typeof body.host === 'string' ? body.host : '');
    if (checked.ok) {
      return checked.host;
    }
    throw new ApiError(502, 'errors.tenant_endpoint.bad_answer');
  }
  if (response.status === 429) {
    const retry = Number(response.headers['retry-after']);
    throw new ApiError(429, 'errors.api.rate_limited', Number.isFinite(retry) ? { retryAfter: retry } : {});
  }
  if (response.status >= 300 && response.status < 400) {
    throw new ApiError(response.status, 'errors.client.redirect_refused');
  }
  throw new ApiError(response.status === 404 ? 404 : response.status, response.status === 404 ? 'errors.tenant_endpoint.not_found' : `errors.http.${response.status}`);
}

/** What a setup source gives: a host to check, or a company code to look up. */
export type SetupTarget = { host: string } | { code: string };

/**
 * Reads a setup QR code. The administrator's screen shows `erp-setup:1;host=<host>` (or `;code=<code>`); nothing else is accepted (a URL on a sticker could
 * send the phone anywhere). The host still passes `checkHost`, the code `normalizeCode`.
 */
export function parseSetupQr(text: string | null | undefined): SetupTarget | null {
  const m = /^erp-setup:1;(host|code)=([^;\s]+)$/i.exec((text ?? '').trim());
  if (!m) {
    return null;
  }
  if ((m[1] ?? '').toLowerCase() === 'host') {
    const checked = checkHost(m[2]);
    return checked.ok ? { host: checked.host } : null;
  }
  const code = normalizeCode(m[2]);
  return code ? { code } : null;
}

/** The keys of the app's managed configuration (Android Enterprise app restrictions, `app_restrictions.xml`; MSEC-15). */
export const ManagedKeys = { host: 'tenant_host', code: 'tenant_code' } as const;

/**
 * Reads the managed configuration the company's device management pushed. A host wins over a code; a value that fails its check is ignored (the person
 * then sets the phone up by hand, and the screen says the configuration was not usable). `locked` is true when the company set an endpoint at all: the
 * person cannot type another one.
 */
export function readManagedConfig(values: Record<string, unknown> | null | undefined): { target: SetupTarget | null; locked: boolean; unusable: boolean } {
  const host = typeof values?.[ManagedKeys.host] === 'string' ? (values[ManagedKeys.host] as string).trim() : '';
  const code = typeof values?.[ManagedKeys.code] === 'string' ? (values[ManagedKeys.code] as string).trim() : '';
  if (host) {
    const checked = checkHost(host);
    return checked.ok ? { target: { host: checked.host }, locked: true, unusable: false } : { target: null, locked: false, unusable: true };
  }
  if (code) {
    const normalized = normalizeCode(code);
    return normalized ? { target: { code: normalized }, locked: true, unusable: false } : { target: null, locked: false, unusable: true };
  }
  return { target: null, locked: false, unusable: false };
}

/**
 * Whether the phone may move to `next`: always when no host is set yet or it is the same host; otherwise only once the phone's data and keys were wiped
 * (S1.65b items 6 and 11): data of one company never stays on a phone pointed at another.
 */
export function mayChangeHost(current: string | null, next: string, wiped: boolean): boolean {
  return current === null || current === next || wiped;
}
