// Client-layer tests of slice S1.71b (learning, performance, internal jobs, benefits, tax declarations; FR-HRM-MOB-120, -130, -131, -110, -111, LND-10, PRF-11, OFF-01).
import {
  ApiClient, LearningCache, ReviewDrafts, applyGaps, applyToPosting, checkEnrolment, fetchMyBenefits, fetchMyDeclarations, fetchMyLearning, fetchMyReviews, fetchPosting, fetchReviewForm,
  goalProgressGaps, learningChip, missingAnswers, plainLines, progressBody, readMyBenefits, readMyLearning, requestEnrolment, saveReviewAnswers, submitDeclaration,
} from './index.ts';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore } from './index.ts';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const text = (status: number, body: string): HttpResponse => ({ status, headers: {}, body: encoder.encode(body) });

function rig(answers: HttpResponse[]) {
  const sent: HttpRequest[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      sent.push(request);
      const next = answers.shift();
      if (!next) throw new Error('network');
      return next;
    },
    clock: { now: () => new Date('2026-12-16T06:20:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  return { sent, api: new ApiClient(env) };
}
const bodyOf = (r: HttpRequest): unknown => JSON.parse(typeof r.body === 'string' ? r.body : new TextDecoder().decode(r.body as Uint8Array));
function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k: string) => data.get(k) ?? null, set: async (k: string, v: string) => { data.set(k, v); }, remove: async (k: string) => { data.delete(k); } };
}

describe('learning (FR-HRM-MOB-120, LND-10)', () => {
  it('reads the own learning and never takes an employment from input', async () => {
    const { api, sent } = rig([json(200, {
      employmentId: 'e1',
      enrolments: [{ id: 'n1', sessionId: 's1', courseCode: 'C1', courseName: { en: 'Safety' }, status: 'waitlisted', startAt: '2026-12-20T09:00:00Z', endAt: '2026-12-20T17:00:00Z', canWithdraw: true, url: null }],
      records: [{ id: 'r1', title: 'Safety', completedOn: '2026-01-02', hours: '8.5', outcome: 'passed', expiresOn: '2027-01-02', certificateFileId: 'f1' }],
    })]);
    const mine = await fetchMyLearning(api);
    expect(sent[0]?.path).toBe('/api/hrm/learning/my');
    expect(mine.enrolments[0]).toMatchObject({ status: 'waitlisted', canWithdraw: true });
    expect(mine.records[0]?.hours).toBe(8.5);
  });

  it('asks for an enrolment with the session only and reports a nomination waiting for approval', async () => {
    const { api, sent } = rig([json(200, { id: 'n9', sessionId: 's1', status: 'nominated' })]);
    const out = await requestEnrolment(api, 's1');
    expect(bodyOf(sent[0] as HttpRequest)).toEqual({ sessionId: 's1' });
    expect(out.waitingForApproval).toBe(true);
  });

  it('reads the server check without working anything out', async () => {
    const { api } = rig([json(200, { allowed: false, reasons: ['errors.hrm.learning.prerequisites'], missingPrerequisites: ['C0'], seatsLeft: 0, willWaitlist: true, overBudget: false })]);
    const check = await checkEnrolment(api, 's1');
    expect(check).toMatchObject({ allowed: false, willWaitlist: true, missingPrerequisites: ['C0'] });
  });

  it('keeps the last read for offline and clears it', async () => {
    const store = memory();
    const cache = new LearningCache(store);
    await cache.save({ savedAt: '2026-12-16T06:00:00Z', mine: readMyLearning({ employmentId: 'e1', enrolments: [], records: [] }), requirements: [], certifications: [] });
    expect((await cache.read())?.savedAt).toBe('2026-12-16T06:00:00Z');
    await cache.clear();
    expect(await cache.read()).toBeNull();
  });

  it('gives every status a word and a tone', () => {
    expect(learningChip('overdue').tone).toBe('bad');
    expect(learningChip('enrolled').tone).toBe('ok');
    expect(learningChip('mystery').code).toBe('other');
  });
});

describe('performance (FR-HRM-MOB-130, -131, PRF-11)', () => {
  it('turns a percent into the fraction the server takes and refuses nonsense before sending', () => {
    expect(progressBody('35', ' hello ')).toEqual({ progress: 0.35, comment: 'hello' });
    expect(goalProgressGaps('')).toEqual([{ field: 'progress', code: 'required' }]);
    expect(goalProgressGaps('101')).toEqual([{ field: 'progress', code: 'range' }]);
    expect(goalProgressGaps('12.345')).toEqual([{ field: 'progress', code: 'range' }]);
  });

  it('G34 (B161): a goal with a target figure takes the figure reached, never a percentage', () => {
    expect(progressBody(' 137.5 ', '', true)).toEqual({ actual: 137.5 });
    expect(goalProgressGaps('137.5', true)).toEqual([]);
    expect(goalProgressGaps('', true)).toEqual([{ field: 'progress', code: 'required' }]);
    expect(goalProgressGaps('many', true)).toEqual([{ field: 'progress', code: 'range' }]);
  });

  it('reads the review tasks and the form, keeps mandatory answers apart and saves with the row version', async () => {
    const { api, sent } = rig([
      json(200, { items: [{ assignmentId: 'a1', reviewType: 'self', status: 'pending', cycleName: '2026', cycleStatus: 'reviewing', answerable: true, isAnonymous: false, subject: { name: 'Sana' } }] }),
      json(200, {
        assignmentId: 'a1', reviewType: 'self', status: 'in_progress', cycleName: '2026', subject: { name: 'Sana' }, canEdit: true, rowVersion: 4, answers: { q1: 'good' },
        form: { scales: [{ code: 's5', min: 1, max: 5 }], blocks: [{ id: 'q1', kind: 'long_text', label: { en: 'How was the year?' }, mandatory: true }, { id: 'q2', kind: 'rating', label: { en: 'Rate' }, scale: 's5', mandatory: true }, { id: 'x', kind: 'weird', label: {} }] },
      }),
      json(200, { assignmentId: 'a1', status: 'in_progress', rowVersion: 5 }),
    ]);
    const tasks = await fetchMyReviews(api);
    expect(tasks[0]).toMatchObject({ reviewType: 'self', answerable: true });
    const form = await fetchReviewForm(api, 'a1');
    expect(form.blocks.map((b) => b.id)).toEqual(['q1', 'q2']);
    expect(form.blocks[1]?.scale).toEqual({ min: 1, max: 5 });
    expect(missingAnswers(form.blocks, form.answers)).toEqual(['q2']);
    expect(await saveReviewAnswers(api, 'a1', { q1: 'good', q2: 4 }, form.rowVersion)).toBe(5);
    expect(bodyOf(sent[2] as HttpRequest)).toEqual({ answers: { q1: 'good', q2: 4 }, rowVersion: 4 });
  });

  it('keeps typed answers on the phone until they are sent', async () => {
    const drafts = new ReviewDrafts(memory());
    await drafts.save({ assignmentId: 'a1', savedAt: 't', rowVersion: 2, answers: { q1: 'x' } });
    expect((await drafts.read('a1'))?.answers).toEqual({ q1: 'x' });
    await drafts.remove('a1');
    expect(await drafts.read('a1')).toBeNull();
  });
});

describe('internal jobs (FR-HRM-MOB-110, -111)', () => {
  const posting = { id: 'p1', title: 'Analyst', description: '<p>Do <b>work</b></p><ul><li>A</li><li>B</li></ul>', noticeVersion: 'v1', applied: false,
    questions: [{ id: 'q1', kind: 'number', required: true, text: { en: 'Years?' } }, { id: 'q2', kind: 'choice', required: false, text: { en: 'Where?' }, options: [{ code: 'a', label: { en: 'A' } }, 'b'] }] };

  it('reads a posting, turns its text into plain lines and lists the missing parts before sending', async () => {
    const { api } = rig([json(200, posting)]);
    const p = await fetchPosting(api, 'p1');
    expect(plainLines(p.description)).toEqual(['Do work', 'A', 'B']);
    expect(p.questions[1]?.options.map((o) => o.code)).toEqual(['a', 'b']);
    expect(applyGaps(p, { consent: false, noticeVersion: 'v1', answers: {} }).map((g) => g.code)).toEqual(['consent', 'required']);
    expect(applyGaps(p, { consent: true, noticeVersion: 'v1', answers: { q1: 'x' } }).map((g) => g.code)).toEqual(['number']);
    expect(applyGaps(p, { consent: true, noticeVersion: 'v1', answers: { q1: '3' } })).toEqual([]);
  });

  it('applies with the consent and the notice version only, numbers as numbers, and sends no resume', async () => {
    const { api, sent } = rig([json(200, posting), json(201, { id: 'app1', postingId: 'p1', status: 'active' })]);
    const p = await fetchPosting(api, 'p1');
    const out = await applyToPosting(api, 'p1', p, { consent: true, noticeVersion: 'v1', answers: { q1: '3', q2: '' } });
    expect(out.applicationId).toBe('app1');
    expect(bodyOf(sent[1] as HttpRequest)).toEqual({ noticeVersion: 'v1', consent: true, answers: [{ questionId: 'q1', value: 3 }] });
  });
});

describe('benefits and tax declarations (FR-HRM-CMP-05; amounts stay exact)', () => {
  it('reads premiums and claim amounts as the digits the server wrote', async () => {
    const { api } = rig([text(200, '{"enrollments":[{"id":"e1","planName":{"en":"Medical"},"planKind":"medical","validFrom":"2026-01-01","covered":[{"relation":"spouse","name":"A"}],"employeePremium":1234.50}],"claims":[{"id":"c1","claimDate":"2026-03-01","status":"approved","amountClaimed":100.10,"amountApproved":90.00}]}')]);
    const b = await fetchMyBenefits(api);
    expect(b.enrolments[0]?.employeePremium).toBe('1234.50');
    expect(b.claims[0]).toMatchObject({ amountClaimed: '100.10', amountApproved: '90.00', status: 'approved' });
  });

  it('shows an amount the server left out as null, never as zero', () => {
    const b = readMyBenefits({ enrollments: [{ id: 'e1' }], claims: [{ id: 'c1' }] });
    expect(b.enrolments[0]?.employeePremium).toBeNull();
    expect(b.claims[0]?.amountClaimed).toBeNull();
  });

  it('reads a declaration and submits it by tax year', async () => {
    const { api, sent } = rig([
      text(200, '{"employmentId":"e1","currentTaxYear":2026,"declarations":[{"id":"d1","taxYear":2026,"status":"draft","lines":[{"id":"l1","kind":"education","declaredAmount":"500.25","status":"pending","fileIds":["f1"]}]}]}'),
      json(200, { id: 'd1', status: 'submitted' }),
    ]);
    const d = await fetchMyDeclarations(api);
    expect(d.declarations[0]?.lines[0]).toMatchObject({ declaredAmount: '500.25', files: 1 });
    await submitDeclaration(api, 2026, d.employmentId);
    expect(sent[1]?.path).toBe('/api/hrm/me/tax-declarations/2026/submit?employmentId=e1');
    expect(sent[1]?.method).toBe('POST');
  });
});
