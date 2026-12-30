// Controller tests of slice S1.71b (learning, performance, internal jobs, benefits and tax declarations; FR-HRM-MOB-120, -130, -131, -110, -111, LND-10, PRF-11, OFF-01, FR-XM-32).
import { ApiClient, readGoal } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from '@erp/mobile-api-client';
import { BenefitsController } from '../benefits/controller';
import { JobsController } from '../jobs/controller';
import { LearningController } from '../learning/controller';
import { PerformanceController } from '../performance/controller';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const text = (status: number, body: string): HttpResponse => ({ status, headers: {}, body: encoder.encode(body) });
const problem = (status: number, title: string) => json(status, { type: 't', title, status });

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k: string) => data.get(k) ?? null, set: async (k: string, v: string) => { data.set(k, v); }, remove: async (k: string) => { data.delete(k); } };
}

/** A server that answers by "METHOD path"; `offline` makes every request fail as a lost network would; `gate` holds requests until released. */
function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false, gate: null as Promise<void> | null };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      if (state.gate) await state.gate;
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : new TextDecoder().decode(request.body)) : null;
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-16T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  return { api: new ApiClient(env), env, sent, state, store: memory() };
}

describe('learning controller (S1.71b item 7; FR-HRM-MOB-120, LND-10, OFF-01)', () => {
  const my = { employmentId: 'e1', enrolments: [{ id: 'n1', sessionId: 's1', courseCode: 'C1', courseName: { en: 'Safety' }, status: 'enrolled', startAt: '2026-12-20T09:00:00Z', endAt: '2026-12-20T17:00:00Z', canWithdraw: true }], records: [] };
  const reads = {
    'GET /api/hrm/learning/my': () => json(200, my),
    'GET /api/hrm/learning/my/requirements': () => json(200, { total: 1, requirements: [{ id: 'q1', courseCode: 'C1', courseName: { en: 'Safety' }, dueDate: '2026-12-31', status: 'due', daysOverdue: 0 }] }),
    'GET /api/hrm/learning/my/certifications': () => json(200, { total: 0, certifications: [] }),
  };

  it('OFF-01: a read is kept in the store and shown, with its time, when the connection is gone', async () => {
    const r = rig(reads);
    const c = new LearningController({ api: () => r.api, store: () => r.store, clock: r.env.clock });
    const first = await c.load();
    expect(first.kind).toBe('server');
    r.state.offline = true;
    const second = await c.load();
    expect(second).toMatchObject({ kind: 'kept', savedAt: '2026-12-16T04:00:00.000Z' });
    if (second.kind === 'kept') expect(second.value.requirements[0]?.status).toBe('due');
  });

  it('with no connection and nothing kept the screen is told so, never shown a blank', async () => {
    const r = rig(reads);
    r.state.offline = true;
    const c = new LearningController({ api: () => r.api, store: () => r.store, clock: r.env.clock });
    expect((await c.load()).kind).toBe('offline');
  });

  it('a person the server no longer lets in keeps nothing on the phone', async () => {
    const r = rig(reads);
    const c = new LearningController({ api: () => r.api, store: () => r.store, clock: r.env.clock });
    await c.load();
    expect(r.store.data.size).toBe(1);
    const denied = rig({ 'GET /api/hrm/learning/my': () => problem(403, 'errors.forbidden') });
    const c2 = new LearningController({ api: () => denied.api, store: () => r.store, clock: r.env.clock });
    expect((await c2.load()).kind).toBe('error');
    expect(r.store.data.size).toBe(0);
  });

  it('enrolling sends the session only; a nomination is told as waiting for approval; a second tap while one runs does nothing; a refusal is its code', async () => {
    const r = rig({ 'POST /api/hrm/learning/enrolments': (b) => ((b as { sessionId: string }).sessionId === 'full' ? problem(409, 'errors.hrm.learning.full') : json(200, { id: 'n9', status: 'nominated' })) });
    const c = new LearningController({ api: () => r.api, store: () => r.store, clock: r.env.clock });
    let release: () => void = () => undefined;
    r.state.gate = new Promise<void>((resolve) => { release = resolve; });
    const first = c.enrol('s1');
    expect(await c.enrol('s1')).toEqual({ kind: 'busy' });
    release();
    const done = await first;
    expect(done).toMatchObject({ kind: 'done', value: { waitingForApproval: true } });
    expect(r.sent.map((s) => s.body && JSON.parse(String(s.body)))).toEqual([{ sessionId: 's1' }]);
    expect(await c.enrol('full')).toEqual({ kind: 'refused', code: 'errors.hrm.learning.full' });
    r.state.offline = true;
    expect(await c.withdraw('n1')).toEqual({ kind: 'offline' });
  });
});

describe('performance controller (S1.71b item 8; FR-HRM-MOB-130, -131, PRF-11, OFF-01)', () => {
  const form = {
    assignmentId: 'a1', reviewType: 'self', status: 'in_progress', cycleName: '2026', canEdit: true, rowVersion: 4, answers: { q1: 'server text' },
    form: { scales: [{ code: 's5', min: 1, max: 5 }], blocks: [{ id: 'q1', kind: 'long_text', label: { en: 'Year?' }, mandatory: true }, { id: 'q2', kind: 'rating', label: { en: 'Rate' }, scale: 's5', mandatory: true }] },
  };
  const answers = {
    'GET /api/hrm/performance/assignments/a1/form': () => json(200, form),
    'PUT /api/hrm/performance/assignments/a1/answers': () => json(200, { assignmentId: 'a1', status: 'in_progress', rowVersion: 5 }),
    'POST /api/hrm/performance/assignments/a1/submit': () => json(200, { ok: true }),
  };
  const make = (r: ReturnType<typeof rig>) => new PerformanceController({ api: () => r.api, store: () => r.store, clock: r.env.clock });

  it('typed answers are kept on the phone, come back over the server copy, and go when the review is sent', async () => {
    const r = rig(answers);
    const c = make(r);
    const first = await c.form('a1');
    if (first.kind !== 'server') throw new Error('no form');
    await c.keep(first.value.form, { q1: 'my typed text', q2: 4 });
    const again = await c.form('a1');
    expect(again).toMatchObject({ kind: 'server', value: { fromPhone: true, form: { answers: { q1: 'my typed text', q2: 4 } } } });
    expect(await c.send(first.value.form, { q1: 'my typed text', q2: 4 })).toEqual({ kind: 'sent' });
    expect(r.sent.map((s) => `${s.method} ${s.path}`).slice(-2)).toEqual(['PUT /api/hrm/performance/assignments/a1/answers', 'POST /api/hrm/performance/assignments/a1/submit']);
    expect(r.store.data.size).toBe(0);
  });

  it('a review with a mandatory answer missing is not sent, and names the block', async () => {
    const r = rig(answers);
    const c = make(r);
    const f = await c.form('a1');
    if (f.kind !== 'server') throw new Error('no form');
    expect(await c.send(f.value.form, { q1: 'x' })).toEqual({ kind: 'missing', ids: ['q2'] });
    expect(r.sent.filter((s) => s.method !== 'GET')).toEqual([]);
  });

  it('OFF-01: with no connection sending does nothing and the typed answers stay on the phone', async () => {
    const r = rig(answers);
    const c = make(r);
    const f = await c.form('a1');
    if (f.kind !== 'server') throw new Error('no form');
    await c.keep(f.value.form, { q1: 'x', q2: 3 });
    r.state.offline = true;
    expect(await c.send(f.value.form, { q1: 'x', q2: 3 })).toEqual({ kind: 'offline' });
    expect(r.store.data.size).toBe(1);
  });

  it('a review that can no longer be edited shows the server copy and never the old draft', async () => {
    const r = rig({ 'GET /api/hrm/performance/assignments/a1/form': () => json(200, { ...form, canEdit: false, status: 'submitted' }) });
    const c = make(r);
    await c.keep({ assignmentId: 'a1', reviewType: 'self', status: '', dueDate: null, cycleName: '', subjectName: null, canEdit: true, rowVersion: 1, answers: {}, blocks: [] }, { q1: 'stale' });
    expect(await c.form('a1')).toMatchObject({ kind: 'server', value: { fromPhone: false, form: { answers: { q1: 'server text' } } } });
  });

  it('progress is a percent turned into the fraction the server takes; nonsense is refused before sending; the server refuses a closed cycle in its own words', async () => {
    const r = rig({ 'POST /api/hrm/performance/goals/g1/progress': (b) => ((b as { progress?: number }).progress === 0.5 ? problem(409, 'errors.hrm.performance.cycle.closed') : json(200, {})) });
    const c = make(r);
    const plain = readGoal({ id: 'g1', target: { direction: 'none', value: null } });
    expect(c.progressGaps(plain, '150')).toEqual([{ field: 'progress', code: 'range' }]);
    expect(await c.recordProgress(plain, '35', 'on track')).toMatchObject({ kind: 'done' });
    expect(JSON.parse(String(r.sent[0]?.body))).toEqual({ progress: 0.35, comment: 'on track' });
    expect(await c.recordProgress(plain, '50', '')).toEqual({ kind: 'refused', code: 'errors.hrm.performance.cycle.closed' });
    // G34 (B161): with a target figure the figure is sent, so the server never has to guess it from a percentage
    expect(await c.recordProgress({ ...plain, targetValue: 100 }, '35', '')).toMatchObject({ kind: 'done' });
    expect(JSON.parse(String(r.sent.at(-1)?.body))).toEqual({ actual: 35 });
  });

  it('FR-XM-32: the server refusing a person their own record is shown as its code, never worked around', async () => {
    const r = rig({ 'POST /api/hrm/performance/participants/p1/acknowledge': () => problem(403, 'errors.hrm.performance.own') });
    expect(await make(r).acknowledge('p1', 'ok')).toEqual({ kind: 'refused', code: 'errors.hrm.performance.own' });
  });
});

describe('internal jobs controller (S1.71b item 9; FR-HRM-MOB-110, -111, OFF-01)', () => {
  const posting = { id: 'p1', title: 'Analyst', description: '<p>Hi</p>', noticeVersion: 'v1', applied: false, questions: [{ id: 'q1', kind: 'text', required: true, text: { en: 'Why?' } }] };
  it('applying needs consent and the required answers first, then sends them with the notice version only', async () => {
    const r = rig({ 'GET /api/hrm/me/internal-jobs/p1': () => json(200, posting), 'POST /api/hrm/me/internal-jobs/p1/apply': () => json(201, { id: 'a1', status: 'active' }) });
    const c = new JobsController(() => r.api);
    const loaded = await c.posting('p1');
    if (loaded.kind !== 'server') throw new Error('no posting');
    const gaps = await c.apply(loaded.value, { consent: false, noticeVersion: 'v1', answers: {} });
    expect(gaps).toMatchObject({ kind: 'gaps' });
    expect(r.sent.filter((s) => s.method === 'POST')).toEqual([]);
    expect(await c.apply(loaded.value, { consent: true, noticeVersion: 'v1', answers: { q1: 'I like it' } })).toEqual({ kind: 'done', value: { applicationId: 'a1' } });
    expect(JSON.parse(String(r.sent[1]?.body))).toEqual({ noticeVersion: 'v1', consent: true, answers: [{ questionId: 'q1', value: 'I like it' }] });
  });

  it('OFF-01: no connection means no application, and a refusal (already applied) is its code', async () => {
    const r = rig({ 'POST /api/hrm/me/internal-jobs/p1/apply': () => problem(409, 'errors.hrm.recruitment.duplicate') });
    const c = new JobsController(() => r.api);
    const p = { id: 'p1', title: 'x', location: null, department: null, employmentType: null, publishedAt: null, closesAt: null, applied: false, applicationId: null, description: '', noticeVersion: null, questions: [] };
    expect(await c.apply(p, { consent: true, noticeVersion: null, answers: {} })).toEqual({ kind: 'refused', code: 'errors.hrm.recruitment.duplicate' });
    r.state.offline = true;
    expect(await c.apply(p, { consent: true, noticeVersion: null, answers: {} })).toEqual({ kind: 'offline' });
    expect((await c.withdraw('a1')).kind).toBe('offline');
  });
});

describe('benefits and tax controller (S1.71b items 10 and 11; FR-HRM-CMP-05, MSEC-09; the phone gate of pay)', () => {
  it('the server wanting a fresh proof is reported so the screen asks for the password, which is sent once; a wrong one is "failed"', async () => {
    let proved = false;
    const r = rig({
      'GET /api/hrm/my/benefits': () => (proved ? text(200, '{"enrollments":[{"id":"e1","planName":{"en":"Medical"},"planKind":"medical","validFrom":"2026-01-01","covered":[],"employeePremium":12.50}],"claims":[]}') : problem(403, 'errors.iam.step_up.required')),
      'POST /api/iam/step-up': (b) => ((b as { currentPassword?: string }).currentPassword === 'right' ? ((proved = true), json(200, { ok: true })) : problem(400, 'errors.iam.step_up.failed')),
    });
    const c = new BenefitsController(() => r.api);
    expect(await c.benefits()).toEqual({ kind: 'needs_proof' });
    expect(await c.prove({ password: 'wrong' })).toEqual({ kind: 'failed' });
    expect(await c.prove({ password: 'right' })).toEqual({ kind: 'ok' });
    const out = await c.benefits();
    expect(out).toMatchObject({ kind: 'server', value: { enrolments: [{ employeePremium: '12.50' }] } });
  });

  it('a declaration is submitted for its tax year; offline does nothing; the server\'s refusal is its code; nothing is kept in the store', async () => {
    const r = rig({ 'POST /api/hrm/me/tax-declarations/2026/submit': () => problem(409, 'errors.hrm.tax.declaration.empty') });
    const c = new BenefitsController(() => r.api);
    expect(await c.submit(2026, 'e1')).toEqual({ kind: 'refused', code: 'errors.hrm.tax.declaration.empty' });
    expect(r.sent[0]?.path).toBe('/api/hrm/me/tax-declarations/2026/submit?employmentId=e1');
    r.state.offline = true;
    expect(await c.submit(2026, 'e1')).toEqual({ kind: 'offline' });
    expect(r.store.data.size).toBe(0);
  });
});
