import { ApiClient, OfflineStore, PayCache } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { sqlitePort } from '../../../../tests/support/sqlPort';
import type { FilePort, PickedFile } from '../files/port';
import { PayController } from './controller';
import { AmountMask } from './mask';

const encoder = new TextEncoder();
const decoder = new TextDecoder();
const raw = (status: number, text: string, type = 'application/json'): HttpResponse => ({ status, headers: { 'content-type': type }, body: encoder.encode(text) });
const json = (status: number, body: unknown) => raw(status, JSON.stringify(body));
const problem = (status: number, title: string) => json(status, { type: 't', title, status });

const SUMMARY = (minutes: number, downloadAllowed = false) => JSON.stringify({
  employmentId: 'e1', employeeNo: 'E-1', amountsHidden: false,
  payslips: [{ id: 's1', runNo: 'PR-1', runKind: 'regular', taxYear: 2027, periodNo: 3, startDate: '2026-09-01', endDate: '2026-09-30', currencyCode: 'PKR', net: 99 }],
  breakdown: null, salaryHistory: null, loans: null, claims: null, certificates: null, mobile: { cachePayrollMinutes: minutes, idleMaskSeconds: 0, downloadAllowed },
}).replace('"net":99', '"net":91234.5678');

function rig(answers: Record<string, (request: HttpRequest) => HttpResponse>, files: Partial<FilePort> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false, now: new Date('2026-12-15T04:00:00Z') };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(request) : problem(404, 'errors.http.404');
    },
    clock: { now: () => state.now },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const port = sqlitePort();
  const store = new OfflineStore(port);
  const ready = store.open();
  const shared: PickedFile[] = [];
  const filePort: FilePort = { pick: async () => ({ kind: 'cancelled' }), capture: async () => ({ kind: 'cancelled' }), share: async (f) => { shared.push(f); return 'shared'; }, ...files };
  const controller = new PayController({ api: () => api, store: () => store, clock: env.clock, files: filePort });
  return { controller, store, port, ready, sent, state, shared };
}

/** Everything the phone's store holds, every table, as text (store inspection): a payroll value must never be in it unless the company set minutes (MD-27). */
async function storeText(port: ReturnType<typeof sqlitePort>): Promise<string> {
  const tables = await port.all<{ name: string }>("select name from sqlite_master where type = 'table'");
  const rows = await Promise.all(tables.map(async (t) => JSON.stringify(await port.all(`select * from "${t.name}"`))));
  return rows.join('\n');
}

describe('pay controller (S1.68d; FR-HRM-MOB-80, -81, MSEC-09, MD-27)', () => {
  it('MOB-81: the server asks for a fresh proof; the proof goes once to the step-up call and the summary then opens; when the proof runs out the server asks again', async () => {
    let proved = false;
    const r = rig({
      'GET /api/hrm/me/pay/summary': () => (proved ? raw(200, SUMMARY(0)) : problem(403, 'errors.iam.step_up.required')),
      'GET /api/hrm/payslips/s1/file': () => (proved ? raw(200, '%PDF', 'application/pdf') : problem(403, 'errors.iam.step_up.required')),
      'POST /api/iam/step-up': (req) => {
        const body = JSON.parse(typeof req.body === 'string' ? req.body : decoder.decode(req.body as Uint8Array)) as { currentPassword?: string };
        if (body.currentPassword !== 'right') return problem(400, 'errors.auth.reauthentication_failed');
        proved = true;
        return json(200, { until: '2026-12-15T04:05:00Z', actions: ['hrm.payslip.view'] });
      },
    });
    await r.ready;
    expect(await r.controller.load()).toEqual({ kind: 'needs_proof' });
    expect(await r.controller.prove({ password: 'wrong' })).toEqual({ kind: 'failed' });
    expect(await r.controller.prove({ password: 'right' })).toEqual({ kind: 'ok' });
    const loaded = await r.controller.load();
    expect(loaded.kind).toBe('server');
    if (loaded.kind === 'server') expect(loaded.value.payslips[0]?.net).toBe('91234.5678');
    expect(r.sent.filter((s) => s.path === '/api/iam/step-up')).toHaveLength(2); // never sent again by itself
    proved = false; // the step-up's minutes passed: the server asks again, and so does the phone
    expect(await r.controller.load()).toEqual({ kind: 'needs_proof' });
    expect(await r.controller.openPayslip('s1')).toEqual({ kind: 'needs_proof' });
  });

  it('MD-27: with the setting at 0 nothing of pay reaches the phone\'s store, offline shows "needs a connection", and a payslip file is never written', async () => {
    const r = rig({
      'GET /api/hrm/me/pay/summary': () => raw(200, SUMMARY(0)),
      'GET /api/hrm/payslips/s1/file': () => raw(200, '%PDF-1.7 test', 'application/pdf'),
    });
    await r.ready;
    await r.store.set(PayCache.key, 'left from an earlier setting');
    expect((await r.controller.load()).kind).toBe('server');
    const file = await r.controller.openPayslip('s1');
    expect(file.kind).toBe('file');
    const everything = await storeText(r.port);
    expect(everything).not.toContain('91234');
    expect(everything).not.toContain('PDF');
    expect(await r.store.get(PayCache.key)).toBeNull();
    r.state.offline = true;
    expect(await r.controller.load()).toEqual({ kind: 'offline' });
  });

  it('MD-27: with minutes the last summary opens without a connection until they pass, then it is gone', async () => {
    const r = rig({ 'GET /api/hrm/me/pay/summary': () => raw(200, SUMMARY(10)) });
    await r.ready;
    expect((await r.controller.load()).kind).toBe('server');
    r.state.offline = true;
    const cached = await r.controller.load();
    expect(cached.kind).toBe('cached');
    if (cached.kind === 'cached') expect(cached.value.payslips[0]?.net).toBe('91234.5678');
    expect((await r.controller.load('s1')).kind).toBe('offline'); // another payslip's breakdown is never kept
    r.state.now = new Date('2026-12-15T04:10:00Z');
    expect(await r.controller.load()).toEqual({ kind: 'offline' });
    expect(await storeText(r.port)).not.toContain('91234');
  });

  it('MSEC-09: a revoked phone or a person no longer allowed keeps nothing; another person\'s payslip is "not found"', async () => {
    let revoked = false;
    const r = rig({
      'GET /api/hrm/me/pay/summary': () => (revoked ? problem(401, 'errors.iam.device.revoked') : raw(200, SUMMARY(10))),
      'GET /api/hrm/payslips/other/file': () => problem(404, 'errors.data.not_found'),
    });
    await r.ready;
    await r.controller.load();
    expect(await storeText(r.port)).toContain('91234');
    revoked = true;
    expect((await r.controller.load()).kind).toBe('error');
    expect(await storeText(r.port)).not.toContain('91234');
    expect(await r.controller.openPayslip('other')).toEqual({ kind: 'refused', code: 'errors.data.not_found' });
  });

  it('R-1212: the protected copy leaves the app only where the company allows it; it is the password-protected file', async () => {
    const r = rig({ 'GET /api/hrm/payslips/s1/file': (req) => raw(200, req.path.includes('protected=true') ? '%PDF protected' : '%PDF plain', 'application/pdf') });
    await r.ready;
    const { readPaySummary, exactJson } = await import('@erp/mobile-api-client');
    const no = readPaySummary(exactJson(SUMMARY(0, false)));
    expect(await r.controller.sharePayslip(no, 's1', 'payslip.pdf')).toEqual({ kind: 'not_allowed' });
    expect(r.sent).toHaveLength(0);
    const yes = readPaySummary(exactJson(SUMMARY(0, true)));
    expect(await r.controller.sharePayslip(yes, 's1', 'payslip-2027-03.pdf')).toEqual({ kind: 'shared' });
    expect(decoder.decode(r.shared[0]?.bytes)).toBe('%PDF protected');
  });

  it('MOB-81: amounts hide in the background at once and after the idle seconds; a touch restarts the time, a tap shows them', () => {
    const mask = new AmountMask(0, 0);
    expect(mask.tick(10_000_000)).toBe(false); // 0 = not set: no idle masking
    mask.background();
    expect(mask.masked).toBe(true);
    mask.show(0);
    mask.setIdleSeconds(30);
    mask.touch(20_000);
    expect(mask.tick(49_999)).toBe(false);
    expect(mask.tick(50_000)).toBe(true);
    expect(mask.masked).toBe(true);
    mask.show(60_000);
    expect(mask.masked).toBe(false);
  });
});
