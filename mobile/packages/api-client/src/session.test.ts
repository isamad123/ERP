import {
  ApiClient, InactivityLock, approvalPollDelayMs, biometricOffer, compareVersions, confirmPendingWipe, needsApproval, offers, offlineLocked, readPolicy,
  unlockMethod, wipeDevice,
} from './index.ts';
import type { ApiError, ClientEnvironment, HttpRequest, HttpResponse, StoredSession, WipePorts } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown, headers: Record<string, string> = {}): HttpResponse => ({ status, headers, body: encoder.encode(JSON.stringify(body)) });

const PASSWORD = 'Correct-Horse-Battery-9';
const ACCESS = 'eyJhbGciOiJFUzI1NiJ9.access-SECRET-1';
const REFRESH = 'refresh-SECRET-1';

function rig(answers: (HttpResponse | Error)[], start: StoredSession | null = null) {
  const sent: HttpRequest[] = [];
  let session = start;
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
    device: { installId: 'inst-0123456789abcdef', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'Test', riskSignals: { rooted: false, emulator: true } },
    sha256: async () => 'x',
  };
  return { api: new ApiClient(env), sent, session: () => session };
}

describe('Sign-in steps (S1.65b item 7, MOB-20, MOB-22, MOB-27)', () => {
  it('FR-HRM-MOB-22: a second factor is asked for without keeping anything; the code step keeps the tokens and returns none of them', async () => {
    const r = rig([
      json(200, { outcome: 'mfa_required', challengeToken: 'ch-1', mfaMethods: ['totp', 'email'] }),
      json(202, {}),
      json(200, { outcome: 'tokens', accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's-1', idleTimeoutMinutes: 15 }),
    ]);
    const first = await r.api.signIn('E-1001', PASSWORD);
    expect(first).toEqual({ outcome: 'mfa_required', challengeToken: 'ch-1', mfaMethods: ['totp', 'email'], signedIn: false });
    expect(r.session()).toBeNull();
    await r.api.sendEmailCode('ch-1');
    const second = await r.api.verifyMfa('ch-1', '123456');
    expect(second.signedIn).toBe(true);
    expect(JSON.stringify(second)).not.toContain(ACCESS);
    expect(JSON.stringify(second)).not.toContain(REFRESH);
    expect(r.session()).toEqual({ accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's-1' });
    // Every step names the installation (S1.61a: the phone registers after the second factor).
    expect(JSON.parse(r.sent[0]!.body as string).device.installId).toBe('inst-0123456789abcdef');
    expect(JSON.parse(r.sent[2]!.body as string)).toMatchObject({ challengeToken: 'ch-1', code: '123456', device: { installId: 'inst-0123456789abcdef', riskSignals: { emulator: true } } });
    expect(r.sent[1]?.path).toBe('/api/iam/auth/mfa/email-code');
  });

  it('FR-HRM-MOB-22: a recovery code goes as the recovery field, never as a code', async () => {
    const r = rig([json(200, { outcome: 'tokens', accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' })]);
    await r.api.verifyMfa('ch', 'ABCD-EFGH', { recoveryCode: true });
    expect(JSON.parse(r.sent[0]!.body as string)).toMatchObject({ challengeToken: 'ch', recoveryCode: 'ABCD-EFGH' });
    expect(JSON.parse(r.sent[0]!.body as string).code).toBeUndefined();
  });

  it.each([302, 307, 308])('FR-HRM-MSEC-01 (review L3): a %i answer to sign-in or refresh is refused and nothing is kept', async (status) => {
    const r = rig([{ status, headers: { location: 'https://evil.example/api/iam/auth/sign-in' }, body: new Uint8Array() }]);
    await expect(r.api.signIn('E-1001', PASSWORD)).rejects.toMatchObject({ status, code: 'errors.client.redirect_refused' });
    expect(r.session()).toBeNull();
    expect(r.sent).toHaveLength(1);
    const refresh = rig([{ status, headers: { location: 'https://evil.example/' }, body: new Uint8Array() }], { accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' });
    await expect(refresh.api.refresh()).rejects.toMatchObject({ code: 'errors.client.redirect_refused' });
    expect(refresh.session()).toEqual({ accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' });
  });

  it('FR-HRM-MOB-27: a failed sign-in is one answer, whatever the reason', async () => {
    const r = rig([json(401, { title: 'errors.auth.sign_in_failed' })]);
    await expect(r.api.signIn('nobody', 'x')).rejects.toMatchObject({ status: 401, code: 'errors.auth.sign_in_failed' });
    expect(r.session()).toBeNull();
  });

  it('FR-HRM-MOB-26: sign-out ends the server session and forgets the tokens, also offline', async () => {
    const r = rig([{ status: 204, headers: {}, body: new Uint8Array() }], { accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' });
    await r.api.signOut();
    expect(r.sent[0]?.path).toBe('/api/iam/auth/sign-out');
    expect(r.sent[0]?.headers.authorization).toBe(`Bearer ${ACCESS}`);
    expect(r.session()).toBeNull();
    const offline = rig([new Error('no network')], { accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' });
    await offline.api.signOut();
    expect(offline.session()).toBeNull();
  });

  it('FR-HRM-MSEC-09: step-up sends the proof and reports how long the gated functions are open', async () => {
    const r = rig([json(200, { until: '2026-12-14T08:05:00Z', actions: ['hrm.payslip.view'] })], { accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' });
    expect(await r.api.stepUp({ password: PASSWORD })).toEqual({ until: '2026-12-14T08:05:00Z', actions: ['hrm.payslip.view'] });
    expect(JSON.parse(r.sent[0]!.body as string)).toEqual({ currentPassword: PASSWORD, code: null });
  });

  it('FR-HRM-MSEC-02: no token or password appears in a log line, an error, its message or its serialized form', async () => {
    const printed: string[] = [];
    const keep = { log: console.log, warn: console.warn, error: console.error, info: console.info, debug: console.debug };
    for (const name of Object.keys(keep) as (keyof typeof keep)[]) {
      console[name] = (...args: unknown[]) => { printed.push(args.map(String).join(' ')); };
    }
    const errors: unknown[] = [];
    try {
      const r = rig([
        json(200, { outcome: 'tokens', accessToken: ACCESS, refreshToken: REFRESH, sessionId: 's' }),
        { status: 401, headers: {}, body: new Uint8Array() },
        json(401, { title: 'errors.iam.session.ended' }),
        json(401, { title: 'errors.iam.device.wipe_required' }),
        new Error('socket hang up'),
        json(400, { title: 'errors.auth.invalid_request', errors: ['errors.auth.reauthentication_failed'] }),
      ]);
      await r.api.signIn('E-1001', PASSWORD);
      for (const call of [() => r.api.policy(), () => r.api.policy(), () => r.api.policy(), () => r.api.stepUp({ password: PASSWORD })]) {
        await call().catch((e: unknown) => errors.push(e));
      }
    } finally {
      Object.assign(console, keep);
    }
    expect(errors.length).toBeGreaterThanOrEqual(3);
    const surfaces = [...printed, ...errors.flatMap((e) => [String(e), (e as Error).message, (e as Error).stack ?? '', JSON.stringify(e), JSON.stringify((e as ApiError).extensions ?? {})])];
    for (const secret of [PASSWORD, ACCESS, REFRESH]) {
      for (const text of surfaces) {
        expect(text).not.toContain(secret);
      }
    }
  });
});

describe('Policy (S1.65b item 10, MOB-07, MOB-08, OFF-11, GHR-16)', () => {
  const raw = {
    platform: 'android', minVersion: '1.0.0', currentVersion: '1.2.0', updateMode: 'prompt', update: 'prompt', maxOfflineHours: 48, backdatingHours: 72,
    sessionIdleMinutes: 10080, sessionAbsoluteMinutes: 43200, inactivityLockMinutes: 5, biometricUnlock: 'required', stepUpActions: ['hrm.payslip.view'], stepUpMinutes: 5,
    deviceTrust: 'pending', trustedFunctions: ['hrm.payslip.view'], trustRequired: true, features: ['hrm.core', 'mobile.apps'], serverTime: '2026-12-14T08:00:00Z',
  };

  it('FR-HRM-MOB-08: the server\'s advice is read as it is; an unreadable answer never invents a forced update', () => {
    const p = readPolicy(raw);
    expect(p).toMatchObject({ update: 'prompt', biometric: 'required', inactivityLockMinutes: 5, maxOfflineHours: 48, deviceTrust: 'pending', trustRequired: true });
    expect(readPolicy({ ...raw, update: 'later' }).update).toBe('none');
    expect(readPolicy(null)).toMatchObject({ update: 'none', biometric: 'optional', inactivityLockMinutes: 0, maxOfflineHours: null, trustRequired: false });
    expect(compareVersions('1.10.0', '1.9.0')).toBe(1);
    expect(compareVersions('1.0', '1.0.0')).toBeNull();
  });

  it('FR-HRM-GHR-16: an unlicensed feature is not offered; a trusted function waits for the approval', () => {
    const p = readPolicy(raw);
    expect(offers(p, 'hrm.core')).toBe(true);
    expect(offers(p, 'hrm.payroll')).toBe(false);
    expect(offers(p, 'hrm.core', 'hrm.payslip.view')).toBe(false);
    expect(needsApproval(p)).toBe(true);
    const trusted = readPolicy({ ...raw, deviceTrust: 'trusted' });
    expect(offers(trusted, 'hrm.core', 'hrm.payslip.view')).toBe(true);
    expect(needsApproval(trusted)).toBe(false);
    expect([0, 1, 2, 3, 4, 9].map(approvalPollDelayMs)).toEqual([60_000, 120_000, 300_000, 600_000, 900_000, 900_000]);
  });

  it('FR-HRM-OFF-11: the stored data locks after the maximum offline period and never without a limit', () => {
    const p = readPolicy(raw);
    const now = new Date('2026-12-14T08:00:00Z');
    expect(offlineLocked(p, new Date('2026-12-12T08:00:01Z'), now)).toBe(false);
    expect(offlineLocked(p, new Date('2026-12-12T07:59:59Z'), now)).toBe(true);
    expect(offlineLocked(p, null, now)).toBe(true);
    expect(offlineLocked(readPolicy({ ...raw, maxOfflineHours: null }), null, now)).toBe(false);
  });
});

describe('App lock (S1.65b item 9, MOB-23, MOB-26)', () => {
  it('FR-HRM-MOB-26: the app locks after the policy\'s minutes without use, at once with 0, and a clock set back does not keep it open', () => {
    let t = new Date('2026-12-14T08:00:00Z').getTime();
    const clock = { now: () => new Date(t) };
    const lock = new InactivityLock(clock, 5);
    t += 4 * 60_000;
    expect(lock.shouldLock()).toBe(false);
    lock.touch();
    t += 4 * 60_000;
    expect(lock.shouldLock()).toBe(false);
    t += 60_000;
    expect(lock.shouldLock()).toBe(true);
    lock.touch();
    expect(lock.isLocked).toBe(true); // a touch while locked does not open it
    lock.unlocked();
    t -= 3_600_000;
    expect(lock.shouldLock()).toBe(true);
    lock.unlocked();
    lock.setMinutes(0);
    expect(lock.leave()).toBe(true);
  });

  it('FR-HRM-MOB-23: biometric unlock is offered, required or not at all as the policy and the phone allow', () => {
    expect(biometricOffer('required', true)).toBe('require');
    expect(biometricOffer('optional', true)).toBe('offer');
    expect(biometricOffer('required', false)).toBe('none');
    expect(biometricOffer('off', true)).toBe('none');
    expect(unlockMethod('optional', true, true)).toBe('biometric');
    expect(unlockMethod('optional', true, false)).toBe('password');
    expect(unlockMethod('required', true, false)).toBe('biometric');
    expect(unlockMethod('off', true, true)).toBe('password');
    expect(unlockMethod('required', false, true)).toBe('password');
  });
});

describe('Wipe (S1.65b item 10, MOB-28, OFF-12)', () => {
  function ports(confirmAnswer: 'confirmed' | 'offline' | 'refused', failing: string[] = []) {
    const done: string[] = [];
    let pending: string | null = 'old';
    const p: WipePorts = {
      unsynced: async () => 3,
      refreshToken: async () => { done.push('read-token'); return REFRESH; },
      eraseDatabase: async () => { done.push('database'); if (failing.includes('database')) throw new Error('busy'); },
      eraseFiles: async () => { done.push('files'); },
      eraseKeys: async () => { done.push('keys'); },
      confirm: async (token) => { done.push(`confirm:${token === REFRESH}`); return confirmAnswer; },
      keepPendingConfirmation: async (token) => { pending = token; },
    };
    return { p, done, pending: () => pending };
  }

  it('FR-HRM-MOB-28: the token is read first, everything is erased, then the server is told; the unsynced count is reported', async () => {
    const r = ports('confirmed');
    expect(await wipeDevice('revoked', r.p)).toEqual({ cause: 'revoked', discardedUnsynced: 3, confirmed: true, failed: [] });
    expect(r.done).toEqual(['read-token', 'database', 'files', 'keys', 'confirm:true']);
    expect(r.pending()).toBeNull();
  });

  it('FR-HRM-OFF-12: offline at the end, only the confirming token is kept and sent at the next start', async () => {
    const r = ports('offline');
    const outcome = await wipeDevice('revoked', r.p);
    expect(outcome.confirmed).toBe(false);
    expect(r.pending()).toBe(REFRESH);
    expect(await confirmPendingWipe(r.pending(), { confirm: async () => 'confirmed', keepPendingConfirmation: r.p.keepPendingConfirmation })).toBe(true);
    expect(r.pending()).toBeNull();
  });

  it('FR-HRM-MOB-28: a failing step does not stop the others; a host change confirms nothing', async () => {
    const r = ports('confirmed', ['database']);
    const outcome = await wipeDevice('host_change', r.p);
    expect(outcome).toMatchObject({ failed: ['database'], confirmed: false });
    expect(r.done).toEqual(['database', 'files', 'keys']);
  });
});
