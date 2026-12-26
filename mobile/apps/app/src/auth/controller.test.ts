import { randomBytes } from 'node:crypto';
import { subjectOf } from '@erp/mobile-api-client';
import type { HttpRequest, HttpResponse, Transport } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import { DatabaseKeeper } from '../offline/keeper';
import { NOTES } from '../offline/trail';
import { ShellRuntime } from '../shell/runtime';
import { SessionController, StoreKeys } from './controller';
import { gcmCipher } from './crypto';
import { SessionVault } from './vault';
import type { PhonePlatform, SecureKeyStore } from './ports';

const encoder = new TextEncoder();
const reply = (status: number, body?: unknown): HttpResponse => ({ status, headers: {}, body: body === undefined ? new Uint8Array() : encoder.encode(JSON.stringify(body)) });
/** An access token of the server's shape (three base64url parts); only its `sub` matters to the phone. */
const accessToken = (user: string, n: number) => ['{"alg":"ES256"}', JSON.stringify({ sub: user, sid: 'sid', n }), 'signature'].map((part) => Buffer.from(part).toString('base64url')).join('.');
const random = (n: number) => new Uint8Array(randomBytes(n));

/** A scripted server of the customer's host and the vendor's lookup host, with the answers of docs/runbooks/mobile-api.md and S1.61a. */
function server() {
  const s = {
    mfa: false, trust: 'trusted', trustRequired: false, update: 'none', biometric: 'optional', lockMinutes: 5, maxOffline: 48 as number | null,
    wipe: false, refreshValid: true, down: false, confirmDown: false, signInStatus: 200, signInProblem: '', minVersion: '',
    user: 'user-1', n: 0, requests: [] as { path: string; body: Record<string, unknown>; auth?: string }[], confirms: [] as string[],
    /** The next request of a path waits for this promise; what it answers (if anything) is the server's answer. */
    hold: new Map<string, Promise<HttpResponse | undefined>>(),
    /** The server turns these paths away before it looks at them (a customer that is shut, a blocked phone). */
    turnedAway: null as { status: number; code: string; paths: string[] } | null,
  };
  const tokens = () => {
    s.n += 1;
    return reply(200, { outcome: 'tokens', accessToken: accessToken(s.user, s.n), refreshToken: `refresh-${s.n}`, sessionId: 'sid' });
  };
  const host: Transport = async (r: HttpRequest) => {
    if (s.down || (s.confirmDown && r.path === '/api/iam/auth/device-wipe')) throw new Error('offline');
    const body = r.body ? (JSON.parse(String(r.body)) as Record<string, unknown>) : {};
    s.requests.push({ path: r.path, body, auth: r.headers.authorization });
    if (r.path === '/api/iam/auth/device-wipe') {
      s.confirms.push(String(body.refreshToken));
      return reply(204);
    }
    const held = s.hold.get(r.path);
    if (held) {
      s.hold.delete(r.path);
      const answer = await held;
      if (answer) return answer;
    }
    if (s.turnedAway?.paths.includes(r.path)) return reply(s.turnedAway.status, { title: s.turnedAway.code });
    if (s.wipe) return reply(401, { title: 'errors.iam.device.wipe_required' });
    switch (r.path) {
      case '/api/iam/auth/sign-in':
        if (s.signInStatus !== 200) return reply(s.signInStatus, { title: s.signInProblem, minVersion: s.minVersion || undefined });
        if (body.password !== 'pw') return reply(401, { title: 'errors.auth.sign_in_failed' });
        return s.mfa ? reply(200, { outcome: 'mfa_required', challengeToken: 'ch', mfaMethods: ['totp', 'email'] }) : tokens();
      case '/api/iam/auth/mfa':
        return body.code === '123456' && body.challengeToken === 'ch' ? tokens() : reply(401, { title: 'errors.auth.sign_in_failed' });
      case '/api/iam/auth/refresh':
        return s.refreshValid && body.refreshToken === `refresh-${s.n}` ? tokens() : reply(401, { title: 'errors.auth.sign_in_failed' });
      case '/api/kernel/mobile/policy':
        return reply(200, {
          platform: 'android', update: s.update, minVersion: s.minVersion || null, biometricUnlock: s.biometric, inactivityLockMinutes: s.lockMinutes, maxOfflineHours: s.maxOffline,
          deviceTrust: s.trust, trustRequired: s.trustRequired, trustedFunctions: ['hrm.payslip.view'], features: ['mobile.apps'], stepUpActions: [], stepUpMinutes: 5, serverTime: '2026-12-14T08:00:00Z',
        });
      case '/api/iam/step-up':
        return body.currentPassword === 'pw' ? reply(200, { until: '2026-12-14T08:05:00Z', actions: [] }) : reply(400, { title: 'errors.auth.invalid_request', errors: ['errors.auth.reauthentication_failed'] });
      case '/api/iam/auth/sign-out':
        return reply(204);
      default:
        return reply(404, { title: 'errors.data.not_found' });
    }
  };
  const lookup: Transport = async (r) => {
    if (s.down) throw new Error('offline');
    return r.path === '/api/public/tenant-endpoint?code=acme' ? reply(200, { host: 'acme.erp.example' }) : reply(404, { status: 404, title: 'errors.tenant_endpoint.not_found' });
  };
  return { s, host, lookup, tokens };
}

function phone(managed: Record<string, string> = {}) {
  const store = new Map<string, string>();
  const guarded = new Map<string, string>();
  const keys: SecureKeyStore = {
    get: async (k, o) => ((o?.auth ? guarded : store).get(k) ?? null),
    set: async (k, v, o) => { (o?.auth ? guarded : store).set(k, v); },
    remove: async (k, o) => { (o?.auth ? guarded : store).delete(k); },
  };
  const log: string[] = [];
  const platform: PhonePlatform = {
    appVersion: '1.1.0', osVersion: '14', model: 'Test phone', randomBytes: random,
    biometricAvailable: async () => true, managedConfig: () => managed, riskSignals: () => ({ rooted: false, emulator: true }),
    setSecureWindow: async (on) => { log.push(`secure:${on}`); return true; },
    openUrl: async (url) => { log.push(`open:${url}`); },
    eraseDatabase: async () => { log.push('erase:database'); },
    eraseFiles: async () => { log.push('erase:files'); },
    endAlerts: () => { log.push('alerts:end'); },
    unsynced: async () => 2,
    mayErase: async () => true,
  };
  return { store, guarded, keys, platform, log };
}

/** `over`: the app started again on the same phone, against the same server (new memory, old storage). */
function rig(options: { managed?: Record<string, string>; lookup?: boolean; over?: { srv: ReturnType<typeof server>; p: ReturnType<typeof phone> } } = {}) {
  const srv = options.over?.srv ?? server();
  const p = options.over?.p ?? phone(options.managed);
  let t = new Date('2026-12-14T08:00:00Z').getTime();
  const clock = { now: () => new Date(t) };
  const timers: { ms: number; run: () => void }[] = [];
  const vault = new SessionVault(p.keys, gcmCipher(random), random, () => 'Unlock');
  const hosts: string[] = [];
  const controller = new SessionController({
    store: p.keys, vault, platform: p.platform, clock,
    network: { transportFor: (h) => { hosts.push(h); return srv.host; }, lookup: options.lookup === false ? null : srv.lookup },
    schedule: (ms, run) => { const timer = { ms, run }; timers.push(timer); return () => { timers.splice(timers.indexOf(timer), 1); }; },
  });
  return { srv, p, controller, vault, timers, hosts, advance: (ms: number) => { t += ms; } };
}

async function signedIn(options: Parameters<typeof rig>[0] = {}) {
  const r = rig(options);
  await r.controller.start();
  await r.controller.submitSetup('acme');
  await r.controller.signIn('E-1001', 'pw');
  if (r.controller.state.name === 'biometric') await r.controller.chooseBiometric(false);
  return r;
}

describe('Session controller (S1.65b items 6 to 10)', () => {
  it('FR-HRM-MOB-01: a company code is looked up at the vendor, the host is fixed, and sign-in goes only to that host', async () => {
    const r = rig();
    expect((await r.controller.start()).name).toBe('setup');
    expect(await r.controller.submitSetup('nobody')).toMatchObject({ name: 'setup', error: 'errors.tenant_endpoint.not_found' });
    expect(await r.controller.submitSetup('ACME')).toMatchObject({ name: 'sign_in', host: 'acme.erp.example' });
    expect(r.p.store.get(StoreKeys.host)).toBe('acme.erp.example');
    expect(r.hosts).toEqual(['acme.erp.example']);
    expect(await r.controller.submitSetup('http://evil.example')).toMatchObject({ name: 'sign_in' }); // only the setup screen takes a host
  });

  it('FR-HRM-MSEC-01: an unsafe typed host is refused before anything is sent; a scanned code must be the documented form', async () => {
    const r = rig();
    await r.controller.start();
    expect(await r.controller.submitSetup('http://acme.erp.example')).toMatchObject({ name: 'setup', error: 'setup.host_scheme' });
    expect(await r.controller.submitSetup('https://u:p@acme.erp.example')).toMatchObject({ name: 'setup', error: 'setup.host_credentials' });
    expect(await r.controller.submitQr('https://acme.erp.example')).toMatchObject({ name: 'setup', error: 'setup.qr_unknown' });
    expect(r.srv.s.requests).toHaveLength(0);
    expect(await r.controller.submitQr('erp-setup:1;host=hr.acme.example')).toMatchObject({ name: 'sign_in', host: 'hr.acme.example' });
  });

  it('FR-HRM-MSEC-15: managed configuration sets and locks the host; a new managed host wipes the old company first', async () => {
    const r = rig({ managed: { tenant_host: 'acme.erp.example' } });
    expect(await r.controller.start()).toMatchObject({ name: 'sign_in', host: 'acme.erp.example', managedLocked: true });
    expect(await r.controller.changeHost()).toMatchObject({ name: 'sign_in' }); // a managed phone cannot be moved by the person
    r.p.store.set(StoreKeys.host, 'old.example.com');
    r.p.store.set('erp.session.refresh', 'refresh-old');
    const moved = new SessionController({ ...(r.controller as unknown as { d: ConstructorParameters<typeof SessionController>[0] }).d });
    expect(await moved.start()).toMatchObject({ name: 'sign_in', host: 'acme.erp.example' });
    expect(r.p.store.get('erp.session.refresh')).toBeUndefined();
    expect(r.p.log).toContain('erase:database');
  });

  it('FR-HRM-MOB-22, FR-HRM-MOB-24: a second factor completes the sign-in; every step names the random installation and the risk signals', async () => {
    const r = rig();
    r.srv.s.mfa = true;
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect(await r.controller.signIn('E-1001', 'pw')).toMatchObject({ name: 'mfa', methods: ['totp', 'email'] });
    expect(await r.controller.verifyMfa('000000')).toMatchObject({ name: 'sign_in', error: 'errors.auth.sign_in_failed' });
    await r.controller.signIn('E-1001', 'pw');
    expect((await r.controller.verifyMfa('123456')).name).toBe('biometric');
    const steps = r.srv.s.requests.filter((q) => q.path.startsWith('/api/iam/auth/'));
    const ids = new Set(steps.map((q) => (q.body.device as { installId: string }).installId));
    expect(ids.size).toBe(1);
    expect([...ids][0]).toMatch(/^[0-9a-f]{32}$/);
    expect(steps[0]?.body.device).toMatchObject({ platform: 'android', appVersion: '1.1.0', riskSignals: { rooted: false, emulator: true } });
  });

  it('FR-HRM-MOB-27: a wrong password shows one message whatever the reason; forgotten passwords open the web page', async () => {
    const r = rig();
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect(await r.controller.signIn('E-1001', 'wrong')).toMatchObject({ name: 'sign_in', error: 'errors.auth.sign_in_failed' });
    await r.controller.forgotPassword();
    expect(r.p.log).toContain('open:https://acme.erp.example/forgot-password');
  });

  it('FR-HRM-MOB-08: an old app gets the update screen at sign-in (426) or from the policy', async () => {
    const r = rig();
    r.srv.s.signInStatus = 426;
    r.srv.s.signInProblem = 'errors.iam.device.update_required';
    r.srv.s.minVersion = '2.0.0';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect(await r.controller.signIn('E-1001', 'pw')).toEqual({ name: 'update', mode: 'refused', minVersion: '2.0.0' });
    const f = rig();
    f.srv.s.update = 'force';
    await f.controller.start();
    await f.controller.submitSetup('acme');
    expect(await f.controller.signIn('E-1001', 'pw')).toMatchObject({ name: 'update', mode: 'force' });
    const p = await signedIn();
    expect(p.controller.state).toMatchObject({ name: 'ready', updatePrompt: false });
  });

  it('FR-HRM-MOB-25: a phone waiting for approval says so and asks again politely until trusted', async () => {
    const r = rig();
    r.srv.s.trust = 'pending';
    r.srv.s.trustRequired = true;
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect(await r.controller.signIn('E-1001', 'pw')).toMatchObject({ name: 'approval', attempt: 0 });
    expect(r.timers.map((x) => x.ms)).toEqual([60_000]);
    r.timers[0]?.run();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(r.controller.state).toMatchObject({ name: 'approval', attempt: 1 });
    expect(r.timers.map((x) => x.ms)).toEqual([120_000]);
    r.srv.s.trust = 'trusted';
    expect((await r.controller.checkApproval(1)).name).toBe('biometric');
    expect(r.timers).toHaveLength(0);
  });

  it('FR-HRM-MOB-23: biometric unlock is required when the policy says so (no "not now"); once on, unlocking asks the device prompt', async () => {
    const r = rig();
    r.srv.s.biometric = 'required';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect(await r.controller.signIn('E-1001', 'pw')).toEqual({ name: 'biometric', required: true });
    expect((await r.controller.chooseBiometric(false)).name).toBe('biometric');
    expect((await r.controller.chooseBiometric(true)).name).toBe('ready');
    expect(r.p.guarded.size).toBe(1);
    expect(r.controller.lockNow()).toEqual({ name: 'locked', method: 'biometric' });
    expect(await r.vault.read()).toBeNull();
    expect((await r.controller.unlockWithBiometric()).name).toBe('ready');
  });

  it('FR-HRM-MOB-26: the app locks after the policy minutes without use; the password unlocks it through the server', async () => {
    const r = await signedIn();
    expect(r.controller.state.name).toBe('ready');
    r.advance(4 * 60_000);
    r.controller.foreground();
    expect(r.controller.state.name).toBe('ready');
    r.advance(60_000);
    r.controller.foreground();
    expect(r.controller.state).toEqual({ name: 'locked', method: 'password' });
    expect(await r.vault.read()).toBeNull();
    expect(await r.controller.unlockWithPassword('nope')).toMatchObject({ name: 'locked', error: 'errors.auth.reauthentication_failed' });
    expect(await r.vault.read()).toBeNull();
    expect((await r.controller.unlockWithPassword('pw')).name).toBe('ready');
    expect(r.p.log).toContain('secure:true'); // company screens hide from screenshots and the task switcher (MSEC-10)
  });

  it('FR-HRM-MOB-26: a session the server ended signs the person out and forgets the tokens', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    expect(await r.controller.unlockWithPassword('pw')).toEqual({ name: 'signed_out', reason: 'errors.auth.sign_in_failed' });
    expect(r.p.store.has('erp.session.refresh')).toBe(false);
  });

  // What the real server refuses in each state (docs/reviews/S1.76a-assurance-review.md, M1): a read-only customer still answers reads.
  const POLICY = '/api/kernel/mobile/policy';
  const STEP_UP = '/api/iam/step-up';
  const REFRESH = '/api/iam/auth/refresh';
  const shutStates = [
    { status: 403, code: 'errors.tenant.locked', paths: [POLICY, STEP_UP] },
    { status: 403, code: 'errors.licence.locked', paths: [POLICY, STEP_UP] },
    { status: 403, code: 'errors.tenant.read_only', paths: [STEP_UP] },
    { status: 503, code: 'errors.tenant.maintenance', paths: [POLICY, STEP_UP, REFRESH] },
    { status: 404, code: 'errors.tenant.not_found', paths: [POLICY, STEP_UP, REFRESH] },
  ];

  it.each(shutStates.filter((s) => s.code !== 'errors.tenant.read_only'))('S1.76a R-1976: $code at a password unlock says so and stays closed; the session and the data stay, and the next unlock after the customer opens works', async (state) => {
    const r = await signedIn();
    r.controller.lockNow();
    r.p.log.length = 0;
    r.srv.s.turnedAway = state;
    expect(await r.controller.unlockWithPassword('pw')).toEqual({ name: 'locked', method: 'password', error: state.code });
    expect(r.vault.isOpen).toBe(false);
    expect((await r.vault.stored()).present).toBe(true);
    const again = rig({ over: { srv: r.srv, p: r.p } }); // the app is closed and started again meanwhile
    expect(await again.controller.start()).toMatchObject({ name: 'locked' });
    expect(await again.controller.unlockWithPassword('pw')).toMatchObject({ name: 'locked', error: state.code });
    r.srv.s.turnedAway = null;
    expect(await again.controller.unlockWithPassword('pw')).toMatchObject({ name: 'ready' });
    expect(r.p.log.filter((l) => l.startsWith('erase'))).toEqual([]);
  });

  it('S1.76a R-1976 (re-check RM1): a read-only customer refuses the password check but takes a sign-in: the person signs in again and is let in, and nothing that waits is erased or asked about', async () => {
    const r = await signedIn();
    let asked = 0;
    r.p.platform.mayErase = async () => { asked += 1; return false; };
    r.p.log.length = 0;
    r.srv.s.turnedAway = shutStates.find((s) => s.code === 'errors.tenant.read_only')!;
    for (let lock = 0; lock < 2; lock += 1) { // at every inactivity lock again
      r.controller.lockNow();
      expect(await r.controller.unlockWithPassword('pw')).toEqual({ name: 'signed_out', reason: 'errors.tenant.read_only' });
      expect(await r.controller.start()).toMatchObject({ name: 'sign_in' });
      expect(await r.controller.signIn('E-1001', 'pw')).toMatchObject({ name: 'ready' });
    }
    expect([asked, r.p.log.filter((l) => l.startsWith('erase')), r.p.store.get(StoreKeys.owner)]).toEqual([0, [], 'user-1']);
  });

  it.each(shutStates)('S1.76a R-1976: $code at a biometric unlock opens the app on its stored data like offline, only within the offline limit', async (state) => {
    const r = rig();
    r.srv.s.biometric = 'required';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    await r.controller.signIn('E-1001', 'pw');
    await r.controller.chooseBiometric(true);
    r.controller.lockNow();
    r.srv.s.turnedAway = state;
    expect(await r.controller.unlockWithBiometric()).toMatchObject({ name: 'ready', policy: { inactivityLockMinutes: 5 } });
    if (state.paths.includes(POLICY)) {
      r.controller.lockNow();
      r.advance(49 * 3_600_000);
      expect(await r.controller.unlockWithBiometric()).toEqual({ name: 'offline_locked', error: state.code });
      expect(await r.vault.read()).toBeNull();
    }
    r.srv.s.turnedAway = null;
    r.controller.lockNow();
    expect((await r.controller.unlockWithBiometric()).name).toBe('ready');
  });

  it('S1.76a R-1976: a customer shut while the phone waits for approval keeps it waiting; a blocked phone is still signed out', async () => {
    const r = rig();
    r.srv.s.trust = 'pending';
    r.srv.s.trustRequired = true;
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect((await r.controller.signIn('E-1001', 'pw')).name).toBe('approval');
    r.srv.s.turnedAway = shutStates[0]!;
    expect(await r.controller.checkApproval(1)).toEqual({ name: 'approval', attempt: 1, error: 'errors.tenant.locked' });
    expect(r.timers.length).toBeGreaterThan(0);
    r.srv.s.turnedAway = { status: 403, code: 'errors.iam.device.blocked', paths: [POLICY] };
    expect(await r.controller.checkApproval(1)).toEqual({ name: 'signed_out', reason: 'errors.iam.device.blocked' });
    expect((await r.vault.stored()).present).toBe(false);
  });

  it('FR-HRM-OFF-11: past the maximum offline period the stored data stays locked until the server answers', async () => {
    const r = rig();
    r.srv.s.biometric = 'required';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    await r.controller.signIn('E-1001', 'pw');
    await r.controller.chooseBiometric(true);
    r.controller.lockNow();
    r.srv.s.down = true;
    r.advance(47 * 3_600_000);
    expect((await r.controller.unlockWithBiometric()).name).toBe('ready'); // offline within the limit: opens on stored data
    r.controller.lockNow();
    r.advance(2 * 3_600_000);
    expect((await r.controller.unlockWithBiometric()).name).toBe('offline_locked');
    expect(await r.vault.read()).toBeNull();
  });

  it('FR-HRM-MOB-28, FR-HRM-OFF-12: a revoked phone erases everything, then confirms with the ended session\'s token; offline, it confirms at the next start', async () => {
    const r = await signedIn();
    r.srv.s.wipe = true;
    r.srv.s.confirmDown = true;
    await r.controller.checkApproval();
    r.controller.lockNow();
    await r.controller.unlockWithPassword('pw');
    expect(r.controller.state).toEqual({ name: 'wiped', discarded: 2, failed: [] });
    expect([...r.p.store.keys()]).toEqual([StoreKeys.pendingWipe]);
    expect(r.p.guarded.size).toBe(0);
    expect(r.p.log).toEqual(expect.arrayContaining(['erase:database', 'erase:files']));
    r.srv.s.confirmDown = false;
    expect((await r.controller.acknowledgeWipe()).name).toBe('setup');
    expect(r.srv.s.confirms).toEqual([`refresh-${r.srv.s.n}`]);
    expect(r.p.store.size).toBe(0);
  });

  it('FR-HRM-MOB-28: moving to another company wipes this one first; sign-out ends the session on the server', async () => {
    const r = await signedIn();
    expect((await r.controller.signOut()).name).toBe('sign_in');
    expect(r.srv.s.requests.some((q) => q.path === '/api/iam/auth/sign-out')).toBe(true);
    expect(r.p.store.has('erp.session.refresh')).toBe(false);
    expect((await r.controller.changeHost()).name).toBe('setup');
    expect(r.p.store.has(StoreKeys.host)).toBe(false);
    expect(r.p.store.has(StoreKeys.installId)).toBe(false);
    expect(await r.controller.submitSetup('other.example.com')).toMatchObject({ name: 'sign_in', host: 'other.example.com' });
  });

  it('FR-HRM-MOB-26 (review M1): a phone left on the approval screen locks before it shows company screens once approved', async () => {
    const r = rig();
    r.srv.s.trust = 'pending';
    r.srv.s.trustRequired = true;
    r.srv.s.biometric = 'off';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect((await r.controller.signIn('E-1001', 'pw')).name).toBe('approval');
    r.controller.background();
    r.advance(6 * 3_600_000);
    r.controller.foreground();
    expect(r.controller.state).toEqual({ name: 'locked', method: 'password' });
    // Also when the poll itself is what finds the approval (the app never left the screen): the poll goes through the lock.
    const p = rig();
    p.srv.s.trust = 'pending';
    p.srv.s.trustRequired = true;
    p.srv.s.biometric = 'off';
    await p.controller.start();
    await p.controller.submitSetup('acme');
    await p.controller.signIn('E-1001', 'pw');
    p.advance(6 * 3_600_000);
    p.srv.s.trust = 'trusted';
    expect((await p.controller.checkApproval(4)).name).toBe('locked');
    expect(await p.vault.read()).toBeNull();
  });

  it('FR-HRM-MOB-23 (review M1): an idle biometric offer does not open the app with "Not now"', async () => {
    const r = rig();
    await r.controller.start();
    await r.controller.submitSetup('acme');
    expect((await r.controller.signIn('E-1001', 'pw')).name).toBe('biometric');
    r.advance(60 * 60_000);
    expect((await r.controller.chooseBiometric(false)).name).toBe('locked');
  });

  it('FR-HRM-OFF-11 (review M2): a phone clock set earlier than the last contact does not reopen the stored data', async () => {
    const r = rig();
    r.srv.s.biometric = 'required';
    await r.controller.start();
    await r.controller.submitSetup('acme');
    await r.controller.signIn('E-1001', 'pw');
    await r.controller.chooseBiometric(true);
    r.controller.lockNow();
    r.srv.s.down = true;
    r.advance(-60_000);
    expect((await r.controller.unlockWithBiometric()).name).toBe('offline_locked');
  });

  it('S1.81e review L8, R-2276: a wipe takes what the trail remembered too, but for a yes taken back that the company has not heard', async () => {
    const wipedWith = async (notes: object) => {
      const r = await signedIn();
      r.p.store.set(NOTES, JSON.stringify(notes));
      await r.controller.wipe('revoked');
      expect(r.controller.state.name).toBe('wiped');
      return r.p.store.get(NOTES);
    };
    const withdrawn = { companyId: 'c1', versionNo: 2 };
    expect(JSON.parse((await wipedWith({ a: { out: 'k1' }, b: { out: 'k2', withdrawn } }))!)).toEqual({ b: { withdrawn } });
    expect(await wipedWith({ a: { out: 'k1' } })).toBeUndefined();
  });

  it('FR-HRM-MOB-28 (review M3): an erase step that failed keeps the app on the wiped screen until a retry succeeds, also after a restart', async () => {
    const r = await signedIn();
    let failFiles = true;
    r.p.platform.eraseFiles = async () => { if (failFiles) throw new Error('file in use'); r.p.log.push('erase:files'); };
    r.srv.s.wipe = true;
    r.controller.lockNow();
    await r.controller.unlockWithPassword('pw');
    expect(r.controller.state).toMatchObject({ name: 'wiped', failed: ['files'] });
    expect(await r.controller.acknowledgeWipe()).toMatchObject({ name: 'wiped', failed: ['files'] });
    expect(await r.controller.start()).toMatchObject({ name: 'wiped', failed: ['files'] }); // a restart does not skip it
    failFiles = false;
    expect((await r.controller.acknowledgeWipe()).name).toBe('setup');
    expect(r.p.store.has(StoreKeys.erasePending)).toBe(false);
  });

  it('FR-HRM-MOB-08 (review L2): the policy is read again on resume; a forced update reaches an open app', async () => {
    const r = await signedIn();
    expect(r.controller.state.name).toBe('ready');
    r.srv.s.update = 'force';
    r.controller.foreground();
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(r.controller.state).toMatchObject({ name: 'update', mode: 'force' });
  });

  // ------------------------------------------------------------------ R-1802: the data on the phone belongs to one person
  const erased = (r: { p: { log: string[] } }) => r.p.log.filter((l) => l.startsWith('erase:'));

  it('FR-HRM-MSEC-03, FR-HRM-OFF-12 (R-1802): another person signing in on the phone never meets the first person\'s data or unsent actions; the same person keeps theirs', async () => {
    const r = await signedIn();
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-1');
    r.p.log.length = 0;
    // the session ends by itself (time, an administrator): the data waits for its owner
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    expect((await r.controller.unlockWithPassword('pw')).name).toBe('signed_out');
    r.srv.s.refreshValid = true;
    await r.controller.start();
    expect((await r.controller.signIn('E-1001', 'pw')).name).toBe('ready');
    expect(erased(r)).toEqual([]);
    // the same again, but somebody else signs in: everything goes before their session shows anything
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    r.srv.s.refreshValid = true;
    r.srv.s.user = 'user-2';
    await r.controller.start();
    const states: string[] = [];
    r.controller.subscribe((x) => states.push(`${x.name}:${erased(r).length}`));
    await r.controller.signIn('E-2002', 'pw');
    expect(erased(r)).toEqual(['erase:database', 'erase:files']);
    expect(states.filter((x) => /^(ready|biometric|approval|update)/.test(x)).every((x) => x.endsWith(':2'))).toBe(true);
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-2');
  });

  it('FR-HRM-OFF-12 (S1.76a R-1980): a colleague\'s sign-in erases unsent work only after a yes; after a no it waits for its owner, also when the app was closed at the question', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    Object.assign(r.srv.s, { refreshValid: true, user: 'user-2' });
    r.p.log.length = 0;
    let asked = 0;
    let answer: () => Promise<boolean> = () => new Promise(() => undefined);
    r.p.platform.mayErase = () => { asked += 1; return answer(); };
    await r.controller.start();
    const shown: string[] = [];
    r.controller.subscribe((x) => shown.push(x.name));
    void r.controller.signIn('E-2002', 'pw');
    await turns();
    expect([asked, shown.every((x) => x === 'sign_in'), erased(r)]).toEqual([1, true, []]); // the question is open: nothing of the company shows, nothing is erased
    // The app is closed at the question. The colleague's session is on the phone, but the unlock asks again.
    const again = rig({ over: { srv: r.srv, p: r.p } });
    await again.controller.start();
    answer = async () => false;
    r.srv.s.requests.length = 0;
    expect((await again.controller.unlockWithPassword('pw')).name).toBe('sign_in');
    await turns();
    expect(asked).toBe(2);
    expect(r.srv.s.requests.map((q) => q.path)).toContain('/api/iam/auth/sign-out'); // the colleague's session ends on the server too
    expect((await again.vault.stored()).present).toBe(false);
    expect([erased(r), r.p.store.get(StoreKeys.owner)]).toEqual([[], 'user-1']);
    // the owner signs in: nobody is asked, the work is there
    r.srv.s.user = 'user-1';
    expect((await again.controller.signIn('E-1001', 'pw')).name).toBe('ready');
    expect([asked, erased(r)]).toEqual([2, []]);
    // the colleague again, now with a yes
    r.srv.s.user = 'user-2';
    answer = async () => true;
    expect((await again.controller.signIn('E-2002', 'pw')).name).toBe('biometric');
    expect([asked, erased(r), r.p.store.get(StoreKeys.owner)]).toEqual([3, ['erase:database', 'erase:files'], 'user-2']);
  });

  it('FR-HRM-OFF-12 (S1.76a R-1980, re-check RL2): a yes that comes after that sign-in is over erases nothing', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    Object.assign(r.srv.s, { refreshValid: true, user: 'user-2' });
    r.p.log.length = 0;
    let yes: (value: boolean) => void = () => undefined;
    r.p.platform.mayErase = () => new Promise((resolve) => { yes = resolve; });
    await r.controller.start();
    void r.controller.signIn('E-2002', 'pw');
    await turns();
    r.srv.s.user = 'user-1'; // the owner signs in while the question to the colleague is still open
    expect(await r.controller.signIn('E-1001', 'pw')).toMatchObject({ name: 'ready' });
    yes(true);
    await turns();
    expect([erased(r), r.p.store.get(StoreKeys.owner), r.controller.state.name]).toEqual([[], 'user-1', 'ready']);
  });

  it('FR-HRM-OFF-12 (R-1802): when the first person\'s data cannot be erased the other person is not let in, and the app tries again until it is gone', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    r.srv.s.refreshValid = true;
    r.srv.s.user = 'user-2';
    let fail = true;
    r.p.platform.eraseDatabase = async () => { if (fail) throw new Error('file in use'); r.p.log.push('erase:database'); };
    await r.controller.start();
    expect(await r.controller.signIn('E-2002', 'pw')).toMatchObject({ name: 'wiped', failed: ['database'] });
    expect(r.p.store.has('erp.session.refresh')).toBe(false);
    expect(await r.vault.read()).toBeNull();
    expect(await r.controller.start()).toMatchObject({ name: 'wiped', failed: ['database'] });
    fail = false;
    expect(await r.controller.acknowledgeWipe()).toMatchObject({ name: 'sign_in', host: 'acme.erp.example' });
    expect((await r.controller.signIn('E-2002', 'pw')).name).toBe('biometric');
  });

  it('FR-HRM-OFF-12, FR-HRM-MSEC-12 (R-1802): signing out from the lock screen erases the data like signing out from the settings; going back from the web enrolment erases nothing', async () => {
    const r = await signedIn();
    r.p.log.length = 0;
    r.controller.lockNow();
    expect((await r.controller.signOut()).name).toBe('sign_in');
    expect(erased(r)).toEqual(['erase:database', 'erase:files']);
    expect([...r.p.store.keys()].sort()).toEqual([StoreKeys.host, StoreKeys.installId].sort());
    r.p.log.length = 0;
    expect(r.controller.backToSignIn()).toMatchObject({ name: 'sign_in', host: 'acme.erp.example' });
    expect(erased(r)).toEqual([]);
  });

  it('FR-HRM-MSEC-03 (R-1802): a token whose person cannot be read counts as somebody else', () => {
    expect(subjectOf(accessToken('user-9', 1))).toBe('user-9');
    for (const bad of [undefined, '', 'x', 'a.b.c', `a.${Buffer.from('{"sub":7}').toString('base64url')}.c`, `a.${Buffer.from('[]').toString('base64url')}.c`]) expect(subjectOf(bad)).toBeNull();
  });

  // ------------------------------------------------------------------ review R-1802: closed half-way, late answers, sign-out behind the lock
  const turns = async (n = 20) => { for (let i = 0; i < n; i++) await new Promise((done) => setImmediate(done)); };
  const never = () => new Promise<never>(() => undefined);
  const userOf = (auth?: string) => subjectOf(auth?.slice('Bearer '.length));
  /** The first person's session has ended by itself; their data is still on the phone; the server now answers for the second person. */
  async function handedOn() {
    const r = await signedIn();
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    Object.assign(r.srv.s, { refreshValid: true, user: 'user-2' });
    await r.controller.start();
    r.p.log.length = 0;
    r.srv.s.requests.length = 0;
    return r;
  }

  it.each(['eraseDatabase', 'eraseFiles'] as const)('FR-HRM-OFF-12 (review H1): closed in the middle of %s, the app finishes the erase before anybody unlocks', async (step) => {
    const r = await handedOn();
    const whole = r.p.platform[step];
    r.p.platform[step] = never;
    void r.controller.signIn('E-2002', 'pw');
    await turns();
    r.p.platform[step] = whole;
    r.p.log.length = 0;
    const again = rig({ over: r });
    expect((await again.controller.start()).name).toBe('locked');
    expect(erased(again)).toEqual(['erase:database', 'erase:files']); // before the lock screen shows
    expect((await again.controller.unlockWithPassword('pw')).name).toBe('biometric');
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-2');
    expect(r.p.store.has(StoreKeys.erasePending)).toBe(false);
  });

  it('FR-HRM-OFF-12 (review H1): the secure store failing once while the owner is read, or a close before the erase was written down, is made good at the unlock', async () => {
    const r = await handedOn();
    const { get } = r.p.keys;
    let owners = 0;
    r.p.keys.get = async (k, o) => {
      if (k === StoreKeys.owner && ++owners === 2) throw new Error('keystore busy'); // the first read is the sign-in's, the second decides whose data it is
      return get(k, o);
    };
    expect(await r.controller.signIn('E-2002', 'pw')).toMatchObject({ name: 'sign_in', error: 'errors.client.unexpected' });
    r.p.keys.get = get;
    expect(erased(r)).toEqual([]);
    const again = rig({ over: r });
    expect((await again.controller.start()).name).toBe('locked');
    const seen: string[] = [];
    again.controller.subscribe((x) => seen.push(`${x.name}:${erased(again).length}`));
    expect((await again.controller.unlockWithPassword('pw')).name).toBe('biometric');
    expect(erased(again)).toEqual(['erase:database', 'erase:files']);
    expect(seen.filter((x) => /^(ready|biometric)/.test(x))).toEqual(['biometric:2']);
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-2');
  });

  it('FR-HRM-OFF-12 (review H1): when the owner cannot be written down the note of the erase stays, and nobody is let in', async () => {
    const r = await handedOn();
    const { set } = r.p.keys;
    r.p.keys.set = async (k, v, o) => { if (k === StoreKeys.owner && v === 'user-2') throw new Error('keystore busy'); return set(k, v, o); };
    expect(await r.controller.signIn('E-2002', 'pw')).toMatchObject({ name: 'wiped', failed: ['choices'] });
    expect(r.p.store.has('erp.session.refresh')).toBe(false);
    r.p.keys.set = set;
    expect((await r.controller.acknowledgeWipe()).name).toBe('sign_in');
    expect((await r.controller.signIn('E-2002', 'pw')).name).toBe('biometric');
  });

  it('FR-HRM-OFF-12, FR-HRM-MSEC-12 (review H1): the real store and outbox: after a close half-way the first person\'s punch is never sent, least of all with the second person\'s token', async () => {
    const files: { port: ReturnType<typeof sqlitePort> | null; stuck: boolean } = { port: null, stuck: false };
    /** One start of the app over the same storage: controller, vault, keeper and shell as App.tsx binds them. */
    const app = (over?: { srv: ReturnType<typeof server>; p: ReturnType<typeof phone> }) => {
      const r = rig({ over });
      const keeper = new DatabaseKeeper({ keys: r.p.keys, randomBytes: random, open: async () => ({ ...(files.port ??= sqlitePort()), close: async () => undefined }), deleteFiles: async () => { if (files.stuck) await never(); files.port = null; } }, 'erp.db');
      r.p.platform.eraseDatabase = () => keeper.erase();
      let n = 0;
      const runtime = new ShellRuntime({ controller: r.controller, keeper, clock: { now: () => new Date('2026-12-14T08:00:00Z') }, newKey: () => `key-${String(++n).padStart(8, '0')}`, requestPushToken: async () => ({ kind: 'unavailable' }), syncEveryMs: 1, schedule: () => () => undefined });
      return { ...r, runtime };
    };
    const first = app();
    await first.controller.start();
    await first.controller.submitSetup('acme');
    await first.controller.signIn('E-1001', 'pw');
    await first.controller.chooseBiometric(false);
    await first.runtime.start(first.runtime.policyView);
    await first.runtime.keyValues!.set('month', 'ayesha');
    await first.runtime.outboxOrNull!.enqueue({ command: 'hrm.attendance.mobile_punch', path: '/api/hrm/attendance/mobile-punches', body: { of: 'ayesha' } });
    await turns();
    first.srv.s.requests.length = 0;
    await first.runtime.stop();
    first.controller.lockNow();
    first.srv.s.refreshValid = false;
    await first.controller.unlockWithPassword('pw');
    Object.assign(first.srv.s, { refreshValid: true, user: 'user-2' });
    await first.controller.start();
    files.stuck = true;
    void first.controller.signIn('E-2002', 'pw');
    await turns();
    files.stuck = false;
    const second = app(first);
    await second.controller.start();
    await second.controller.unlockWithPassword('pw');
    await second.controller.chooseBiometric(false);
    expect(second.controller.state.name).toBe('ready');
    await second.runtime.start(second.runtime.policyView);
    await second.runtime.syncNow(true);
    await turns();
    expect(await second.runtime.keyValues!.get('month')).toBeNull();
    expect(await second.runtime.items()).toEqual([]);
    expect(second.srv.s.requests.filter((q) => q.path === '/api/hrm/attendance/mobile-punches')).toEqual([]);
  });

  it('FR-HRM-MSEC-12 (review M1): the first person\'s unlock answers after the second person has signed in: nothing of it is kept or shown', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    let answer: (response: HttpResponse) => void = () => undefined;
    r.srv.s.hold.set('/api/iam/auth/refresh', new Promise((done) => { answer = done; }));
    const late = r.controller.unlockWithPassword('pw');
    await turns();
    await r.controller.signOut();
    r.srv.s.user = 'user-2';
    await r.controller.signIn('E-2002', 'pw');
    await r.controller.chooseBiometric(false);
    const kept = r.p.store.get('erp.session.refresh');
    r.srv.s.requests.length = 0;
    r.srv.s.user = 'user-1';
    answer(r.srv.tokens());
    await late;
    await turns();
    expect(r.p.store.get('erp.session.refresh')).toBe(kept);
    expect(subjectOf((await r.vault.read())?.accessToken)).toBe('user-2');
    expect(r.srv.s.requests).toEqual([]); // no step-up, no policy
    expect(r.controller.state.name).toBe('ready');
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-2');
  });

  it('FR-HRM-MSEC-12 (review M1): a late unlock answer after a sign-out opens nothing again; a late approval answer leaves the sign-in screen alone', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    let answer: (response: HttpResponse) => void = () => undefined;
    r.srv.s.hold.set('/api/iam/auth/refresh', new Promise((done) => { answer = done; }));
    const late = r.controller.unlockWithPassword('pw');
    await turns();
    await r.controller.signOut();
    answer(r.srv.tokens());
    await late;
    expect(r.controller.state.name).toBe('sign_in');
    expect(r.p.store.has('erp.session.refresh')).toBe(false);
    expect(await r.vault.read()).toBeNull();

    const a = rig();
    Object.assign(a.srv.s, { trust: 'pending', trustRequired: true });
    await a.controller.start();
    await a.controller.submitSetup('acme');
    expect((await a.controller.signIn('E-1001', 'pw')).name).toBe('approval');
    let go = (): void => undefined;
    a.srv.s.hold.set('/api/kernel/mobile/policy', new Promise((done) => { go = () => done(undefined); }));
    const checking = a.controller.checkApproval();
    await turns();
    await a.controller.signOut();
    go();
    await checking;
    expect(a.controller.state.name).toBe('sign_in');
    expect(a.timers.filter((x) => x.ms !== 30_000)).toEqual([]); // it does not go on asking either
  });

  it('FR-HRM-MSEC-12 (review M1): an action of the first person whose answer is a late bare 401 is not sent again with the second person\'s token', async () => {
    const r = await signedIn();
    const mine = r.controller.shellApi!;
    let answer: (response: HttpResponse) => void = () => undefined;
    r.srv.s.hold.set('/api/hrm/attendance/mobile-punches', new Promise((done) => { answer = done; }));
    const punch = mine.command('POST', '/api/hrm/attendance/mobile-punches', { of: 'ayesha' }, { idempotencyKey: 'key-00000001' });
    const refused = expect(punch).rejects.toMatchObject({ status: 401 });
    await turns();
    r.controller.lockNow();
    await r.controller.signOut();
    r.srv.s.user = 'user-2';
    await r.controller.signIn('E-2002', 'pw');
    answer(reply(401));
    await refused;
    const punches = r.srv.s.requests.filter((q) => q.path === '/api/hrm/attendance/mobile-punches');
    expect(punches.map((q) => userOf(q.auth))).toEqual(['user-1']);
    // and nothing it starts later finds a token at all
    await expect(mine.json('GET', '/api/kernel/me')).rejects.toBeDefined();
    expect(r.srv.s.requests.at(-1)?.auth).toBeUndefined();
    expect(subjectOf((await r.vault.read())?.accessToken)).toBe('user-2');
  });

  it('FR-HRM-MSEC-12 (review M2, L2): signing out behind the lock ends the session on the server and the alerts on the phone, and waits for neither', async () => {
    const r = await signedIn();
    r.controller.lockNow();
    r.p.log.length = 0;
    r.srv.s.requests.length = 0;
    await r.controller.signOut();
    await turns();
    const told = r.srv.s.requests.filter((q) => q.path === '/api/iam/auth/sign-out');
    expect(told.map((q) => userOf(q.auth))).toEqual(['user-1']);
    expect(r.srv.s.requests[0]?.body.device).toMatchObject({ installId: expect.stringMatching(/^[0-9a-f]{32}$/) }); // the refresh names its phone (R-645)
    expect(r.p.log).toContain('alerts:end');
    expect(r.p.store.has('erp.session.refresh')).toBe(false); // the server's new tokens are not kept
    // a connection that hangs, and none at all: the data is gone all the same
    for (const how of ['hangs', 'down'] as const) {
      const h = await signedIn();
      h.controller.lockNow();
      h.p.log.length = 0;
      if (how === 'down') h.srv.s.down = true;
      else h.srv.s.hold.set('/api/iam/auth/refresh', never());
      expect((await h.controller.signOut()).name).toBe('sign_in');
      expect(erased(h)).toEqual(['erase:database', 'erase:files']);
      expect(h.p.log).toContain('alerts:end');
    }
  });

  it('FR-HRM-OFF-12 (review L3): a phone set up by an earlier app has no owner yet: the unlock records them, so their own unsent work survives their next sign-in', async () => {
    const r = await signedIn();
    r.p.store.delete(StoreKeys.owner);
    r.p.log.length = 0;
    r.controller.lockNow();
    expect((await r.controller.unlockWithPassword('pw')).name).toBe('ready');
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-1');
    r.controller.lockNow();
    r.srv.s.refreshValid = false;
    await r.controller.unlockWithPassword('pw');
    r.srv.s.refreshValid = true;
    await r.controller.start();
    expect((await r.controller.signIn('E-1001', 'pw')).name).toBe('ready');
    expect(erased(r)).toEqual([]);
  });

  it('FR-HRM-MOB-23 (review L5): closed while a biometric session was being cleared, the phone still takes the next sign-in', async () => {
    const r = await signedIn();
    expect(await r.vault.enableBiometric()).toBe(true);
    r.p.store.delete('erp.session.refresh.sealed');
    r.p.guarded.clear(); // the mode is left without its key
    const again = rig({ over: r });
    await again.controller.start();
    expect((await again.controller.signIn('E-1001', 'pw')).name).toBe('ready');
    expect(r.p.store.has('erp.session.refresh')).toBe(true);
  });

  it('FR-HRM-OFF-12 (review H1, L3): a phone without an owner on which somebody else began to sign in is not taken over at the unlock', async () => {
    const r = await handedOn();
    r.p.store.delete(StoreKeys.owner); // the first person's data comes from an earlier app
    const { get } = r.p.keys;
    let owners = 0;
    r.p.keys.get = async (k, o) => { if (k === StoreKeys.owner && ++owners === 2) throw new Error('keystore busy'); return get(k, o); };
    await r.controller.signIn('E-2002', 'pw');
    r.p.keys.get = get;
    expect(erased(r)).toEqual([]);
    const again = rig({ over: r });
    await again.controller.start();
    await again.controller.unlockWithPassword('pw');
    expect(erased(again)).toEqual(['erase:database', 'erase:files']);
  });

  it('FR-HRM-OFF-12 (review H1): a biometric unlock asks whose data it is as well', async () => {
    const r = await signedIn();
    await r.vault.enableBiometric();
    r.p.store.set(StoreKeys.owner, 'somebody-else');
    r.controller.lockNow();
    r.p.log.length = 0;
    expect((await r.controller.unlockWithBiometric()).name).toBe('ready');
    expect(erased(r)).toEqual(['erase:database', 'erase:files']);
    expect(r.p.store.get(StoreKeys.owner)).toBe('user-1');
  });
});
