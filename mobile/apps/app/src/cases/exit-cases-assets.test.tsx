// Tests of slice S1.71c in English and Urdu: the person's own grievances (FR-HRM-ERL-08, BR-14, MSEC-10), leaving the company (MOB-150, ONB-14 to -17) and own assets (AST-06). The server is a
// fake transport; the real server is exercised by the contract tests. What matters most here: no word of a grievance or of an exit form is ever kept, queued or logged, the phone asks for no
// other person's case, and both screens hold the secure window.
import { fireEvent, render, screen, waitFor } from '@testing-library/react-native';
import { ApiClient } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { registerAssets } from '../assets/register';
import { registerExit } from '../exit/register';
import type { ShellRuntime } from '../shell/runtime';
import { ScreenRegistry } from '../shell/navigation';
import { LookProvider } from '../shell/ui';
import { registerCases } from './register';

const mockRelease = jest.fn();
jest.mock('../files/secure', () => ({ holdSecureWindow: jest.fn(() => mockRelease) }));
// eslint-disable-next-line @typescript-eslint/no-require-imports -- the mocked module is read back to count the holds
const secure = require('../files/secure') as { holdSecureWindow: jest.Mock };

const SECRET = 'he shouted at me every single day';
const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
type Answers = Record<string, (body: Record<string, unknown> | null, request: HttpRequest) => HttpResponse>;

/** A shell with a real registry and client. Its store and outbox fail the test when a function of this slice so much as asks for them. */
function rig(answers: Answers) {
  const sent: { method: string; path: string; body: Record<string, unknown> | null }[] = [];
  const state = { offline: false, touched: [] as string[], opened: [] as string[], lose: '' };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      const body = request.body ? (JSON.parse(typeof request.body === 'string' ? request.body : new TextDecoder().decode(request.body)) as Record<string, unknown>) : null;
      sent.push({ method: request.method, path: request.path, body });
      const key = `${request.method} ${request.path.split('?')[0]}`;
      if (state.lose === key) throw new Error('the answer was lost');
      return answers[key]?.(body, request) ?? json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-23T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  const screens = new ScreenRegistry();
  const runtime = {
    screens, client: api, open: (link: string) => { state.opened.push(link); },
    get keyValues() { state.touched.push('store'); return null; },
    get outboxOrNull() { state.touched.push('outbox'); return null; },
  } as unknown as ShellRuntime;
  return { sent, state, screens, runtime };
}

const wrap = async (language: Language, ui: React.ReactNode) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());
const say = (language: Language) => (key: MessageKey, values?: Record<string, string | number>) => translate(language, key, values);

const noConsole = () => (['log', 'info', 'warn', 'error', 'debug'] as const).map((m) => jest.spyOn(console, m).mockImplementation(() => undefined));

const kinds = { items: [
  { id: 'k1', companyId: 'c1', name: { en: 'Harassment', ur: 'ہراسانی' }, lineManagerSees: false },
  { id: 'k2', companyId: 'c1', name: { en: 'Workload', ur: 'کام کا بوجھ' }, lineManagerSees: true },
] };
const grievances: Answers = {
  'GET /api/hrm/my/cases': () => json(200, { items: [{ id: 'x1', caseNo: 'CASE-7', type: { name: { en: 'Workload', ur: 'کام کا بوجھ' } }, status: 'open', stage: { name: { en: 'Intake', ur: 'وصولی' } }, openedAt: '2026-12-20T08:00:00Z' }] }),
  'GET /api/hrm/case-types/raisable': () => json(200, kinds),
  'GET /api/hrm/me/employments': () => json(200, { items: [{ id: 'e1', employeeNo: 'E-1', companyId: 'c1' }] }),
  'GET /api/hrm/me/profile/summary': () => json(200, { job: { manager: { employmentId: 'm1', employeeNo: 'E-9', name: 'Bilal' } } }),
  'POST /api/hrm/my/cases': () => json(201, { id: 'x2', caseNo: 'CASE-8' }),
};

describe('own grievances (S1.71c item 16; FR-HRM-ERL-08, BR-14)', () => {
  beforeEach(() => { secure.holdSecureWindow.mockClear(); mockRelease.mockClear(); });
  afterEach(() => { jest.restoreAllMocks(); });

  for (const language of ['en', 'ur'] as const) {
    const t = say(language);
    it(`${language}: raises one with the manager named, forgets the text at once, and touches neither the store, the outbox nor the console`, async () => {
      const consoles = noConsole();
      const r = rig(grievances);
      registerCases(r.runtime);
      await wrap(language, r.screens.render('cases'));
      expect(await screen.findByText(/CASE-7/)).toBeTruthy();
      expect(secure.holdSecureWindow).toHaveBeenCalledTimes(1);
      await fireEvent.press(screen.getByLabelText(t('cs.raise.open')));
      await fireEvent.press(await screen.findByLabelText(language === 'ur' ? 'ہراسانی' : 'Harassment'));
      expect(screen.queryByLabelText(t('cs.send'))).toBeNull();
      await fireEvent.press(await screen.findByLabelText(t('cs.about.manager', { name: 'Bilal' })));
      const field = screen.getByLabelText(t('cs.text'));
      expect(field.props).toMatchObject({ autoCorrect: false, autoComplete: 'off', importantForAutofill: 'no' });
      await fireEvent.changeText(field, SECRET);
      await fireEvent.press(screen.getByLabelText(t('cs.send')));
      expect(await screen.findByText(t('cs.done.number', { number: 'CASE-8' }))).toBeTruthy();
      expect(r.sent.find((q) => q.method === 'POST')?.body).toEqual({ typeId: 'k1', employmentId: 'e1', summary: SECRET, respondentEmploymentId: 'm1' });
      expect(rendered()).not.toContain(SECRET);
      expect(rendered()).not.toMatch(/"(cs|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
      expect(r.state.touched).toEqual([]);
      for (const c of consoles) expect(c).not.toHaveBeenCalled();
      await screen.unmount();
      expect(mockRelease).toHaveBeenCalledTimes(1);
    });

    it(`${language}: warns before a kind the line manager reads, and when somebody else is meant but nobody is chosen`, async () => {
      const r = rig(grievances);
      registerCases(r.runtime);
      await wrap(language, r.screens.render('cases'));
      await fireEvent.press(await screen.findByLabelText(t('cs.raise.open')));
      await fireEvent.press(await screen.findByLabelText(language === 'ur' ? 'کام کا بوجھ' : 'Workload'));
      await fireEvent.press(await screen.findByLabelText(t('cs.about.other')));
      expect(screen.getByText(t('cs.manager_sees'))).toBeTruthy();
      expect(screen.getByText(t('cs.nobody_kept_out'))).toBeTruthy();
    });
  }

  it('without a connection nothing is queued or kept; a lost answer never says it was not sent, and shows the list again', async () => {
    const t = say('en');
    const r = rig(grievances);
    registerCases(r.runtime);
    await wrap('en', r.screens.render('cases'));
    await fireEvent.press(await screen.findByLabelText(t('cs.raise.open')));
    await fireEvent.press(await screen.findByLabelText('Harassment'));
    await fireEvent.press(await screen.findByLabelText(t('cs.about.none')));
    await fireEvent.changeText(screen.getByLabelText(t('cs.text')), SECRET);
    const lists = () => r.sent.filter((q) => q.path === '/api/hrm/my/cases' && q.method === 'GET').length;
    const before = lists();
    r.state.lose = 'POST /api/hrm/my/cases';
    await fireEvent.press(screen.getByLabelText(t('cs.send')));
    expect(await screen.findByText(t('cs.no_answer'))).toBeTruthy();
    await waitFor(() => expect(lists()).toBe(before + 1));
    expect(r.state.touched).toEqual([]);
    // closing the form forgets the words
    await fireEvent.press(screen.getByLabelText(t('cs.cancel')));
    await fireEvent.press(await screen.findByLabelText(t('cs.raise.open')));
    await fireEvent.press(await screen.findByLabelText('Harassment'));
    expect(screen.getByLabelText(t('cs.text')).props.value).toBe('');
  });

  it('a link never opens a case: whatever id it carries, the phone asks only for what the person raised', async () => {
    const r = rig(grievances);
    registerCases(r.runtime);
    await wrap('en', r.screens.render('cases', '0197a0a0-0000-7000-8000-000000000001'));
    await screen.findByText(/CASE-7/);
    expect(r.sent.map((q) => q.path)).toEqual(['/api/hrm/my/cases']);
  });
});

const waiting = { id: 's1', kind: 'resignation', status: 'submitted', submittedOn: '2026-12-22', noticeDays: 30, lastWorkingDay: '2027-01-10', shortfallDays: 11, withdrawInstanceId: 'w1' };
const nothing = { mayResign: false, notice: null, separation: null, interview: [], checklist: null, open: [], settlement: null };
const leaving = {
  ...nothing, separation: { ...waiting, status: 'accepted', withdrawInstanceId: null }, checklist: { total: 4, closed: 1 }, open: [{ source: 'loans', count: 1 }, { source: 'new_kind', count: 2 }],
  settlement: { status: 'in_preparation', acknowledged: false },
  interview: [
    { itemId: 'i1', kind: 'form', title: { en: 'Exit form', ur: 'رخصتی فارم' }, day: '2027-01-08', status: 'pending', form: 'not_started', rowVersion: 1 },
    { itemId: 'i2', kind: 'meeting', title: { en: 'Talk with HR', ur: 'ایچ آر سے ملاقات' }, day: '2027-01-09', status: 'pending', form: null, rowVersion: 4 },
  ],
};
const proof = null as never;

describe('leaving the company (S1.71c items 13 to 15; FR-HRM-MOB-150, ONB-14 to -17)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = say(language);
    it(`${language}: a resignation goes only after the server worked out the last day for exactly the day asked, and is taken back in two presses`, async () => {
      let state: unknown = { ...nothing, mayResign: true, notice: { days: 30, lastWorkingDay: '2027-01-22', shortfallDays: null } };
      const r = rig({
        'GET /api/hrm/me/exit': (_, q) => json(200, q.path.includes('lastDay=2027-01-10') ? { ...(state as object), notice: { days: 30, lastWorkingDay: '2027-01-10', shortfallDays: 12 } } : state),
        'GET /api/hrm/separation-catalogue': () => json(200, { exitReasons: [{ code: 'relocation', label: { en: 'Moving', ur: 'منتقلی' } }] }),
        'GET /api/hrm/checklist-tasks': () => json(200, { items: [] }),
        'POST /api/hrm/separations': () => { state = { ...nothing, separation: waiting }; return json(202, { id: 's1' }); },
        'POST /api/wf/instances/w1/withdraw': () => { state = { ...nothing, separation: { ...waiting, status: 'withdrawn', withdrawInstanceId: null } }; return json(200, {}); },
      });
      registerExit(r.runtime, proof);
      await wrap(language, r.screens.render('exit'));
      await fireEvent.press(await screen.findByLabelText(t('ex.resign.open')));
      await fireEvent.press(await screen.findByLabelText(language === 'ur' ? 'منتقلی' : 'Moving'));
      await fireEvent.changeText(screen.getByLabelText(t('ex.resign.last_day')), '10 January');
      await fireEvent.press(screen.getByLabelText(t('ex.resign.check')));
      expect(await screen.findByText(t('ex.day_invalid'))).toBeTruthy();
      await fireEvent.changeText(screen.getByLabelText(t('ex.resign.last_day')), '2027-01-10');
      expect(screen.queryByLabelText(t('ex.resign.send'))).toBeNull();
      await fireEvent.press(screen.getByLabelText(t('ex.resign.check')));
      const send = await screen.findByLabelText(t('ex.resign.send'));
      await fireEvent.changeText(screen.getByLabelText(t('ex.resign.last_day')), '2027-01-11');
      expect(screen.queryByLabelText(t('ex.resign.send'))).toBeNull(); // another day: ask again
      await fireEvent.changeText(screen.getByLabelText(t('ex.resign.last_day')), '2027-01-10');
      expect(send).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('ex.resign.send')));
      expect(await screen.findByText(t('ex.status.submitted'))).toBeTruthy();
      expect(r.sent.find((q) => q.path === '/api/hrm/separations')?.body).toEqual({ kind: 'resignation', requestedLastDay: '2027-01-10', exitReasonCode: 'relocation', note: null });
      await fireEvent.press(screen.getByLabelText(t('ex.withdraw')));
      expect(r.sent.some((q) => q.path.includes('withdraw'))).toBe(false);
      await fireEvent.press(screen.getByLabelText(t('ex.withdraw.sure')));
      expect(await screen.findByText(t('ex.status.withdrawn'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(ex|errors)\.[a-z_.]+"/);
      expect(r.state.touched).toEqual([]);
    });

    it(`${language}: the exit form is sent to HR and never shown back; nothing of it is kept on the phone; what is open shows counts only`, async () => {
      const consoles = noConsole();
      let state: unknown = leaving;
      const detail = { status: 'draft', canEdit: true, rowVersion: 3, answers: {}, form: { scales: [], blocks: [{ id: 'why', kind: 'long_text', label: { en: 'Why?', ur: 'کیوں؟' }, mandatory: true }] } };
      const r = rig({
        'GET /api/hrm/me/exit': () => json(200, state),
        'GET /api/hrm/checklist-tasks': () => json(200, { items: [{ id: 'i1', kind: 'offboarding', title: { en: 'Exit form' }, status: 'pending', mine: true }, { id: 'h1', kind: 'offboarding', title: { en: 'Hand over keys', ur: 'چابیاں حوالے کریں' }, status: 'pending', mine: true, rowVersion: 1 }] }),
        'POST /api/hrm/checklist-tasks/i1/start-form': () => json(200, { responseId: 'f1' }),
        'GET /api/hrm/form-responses/f1/detail': () => json(200, detail),
        'PUT /api/hrm/form-responses/f1/answers': () => json(200, { rowVersion: 4 }),
        'POST /api/hrm/form-responses/f1/submit': () => { state = { ...leaving, interview: [{ ...leaving.interview[0], form: 'sent', status: 'done' }, leaving.interview[1]] }; return json(200, {}); },
        'POST /api/hrm/checklist-tasks/i1/done': () => json(200, {}),
        'POST /api/hrm/checklist-tasks/i2/done': () => json(200, {}),
      });
      registerExit(r.runtime, proof);
      await wrap(language, r.screens.render('exit'));
      expect(await screen.findByText(language === 'ur' ? 'چابیاں حوالے کریں' : 'Hand over keys')).toBeTruthy();
      expect(rendered()).toContain(t('ex.open.loans'));
      expect(rendered()).toContain(t('ex.open.other')); // a kind this app does not know yet still counts
      expect(screen.getByText(t('ex.settlement.in_preparation'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('ex.form.start')));
      await fireEvent.press(await screen.findByLabelText(t('ex.form.send')));
      expect(await screen.findByText(t('ex.form.missing'))).toBeTruthy();
      await fireEvent.changeText(screen.getByLabelText(language === 'ur' ? 'کیوں؟ *' : 'Why? *'), SECRET);
      await fireEvent.press(screen.getByLabelText(t('ex.form.send')));
      expect(await screen.findByText(t('ex.form.sent'))).toBeTruthy();
      expect(r.sent.find((q) => q.method === 'PUT')?.body).toEqual({ answers: { why: SECRET }, rowVersion: 3 });
      expect(rendered()).not.toContain(SECRET);
      expect(screen.queryByLabelText(t('ex.form.start'))).toBeNull();
      await fireEvent.changeText(screen.getByLabelText(t('ex.meeting.note')), 'After lunch');
      await fireEvent.press(screen.getByLabelText(t('ex.meeting.confirm')));
      await waitFor(() => expect(r.sent.find((q) => q.path.endsWith('/i2/done'))?.body).toEqual({ note: 'After lunch', rowVersion: 4 }));
      await fireEvent.press(await screen.findByLabelText(t('ex.letters')));
      expect(r.state.opened).toEqual(['/me/letters']);
      expect(r.state.touched).toEqual([]);
      for (const c of consoles) expect(c).not.toHaveBeenCalled();
      jest.restoreAllMocks();
    });
  }
});

describe('review of S1.71c (L6, N2)', () => {
  it('a notice opens the person\'s own exit, and says there is nothing here for anybody else\'s', async () => {
    const t = say('en');
    const r = rig({ 'GET /api/hrm/me/exit': () => json(200, leaving), 'GET /api/hrm/checklist-tasks': () => json(200, { items: [] }) });
    registerExit(r.runtime, proof);
    await wrap('en', r.screens.render('exit', 's1'));
    expect(await screen.findByText(t('ex.status.accepted'))).toBeTruthy();
    await screen.unmount();
    await wrap('en', r.screens.render('exit', 'somebody-else'));
    expect(await screen.findByText(t('ex.not_here'))).toBeTruthy();
    expect(screen.queryByText(t('ex.status.accepted'))).toBeNull();
  });

  it('a colleague search that was refused or had no connection never says that nobody was found', async () => {
    const t = say('en');
    const r = rig(grievances); // the directory answers 404 here
    registerCases(r.runtime);
    await wrap('en', r.screens.render('cases'));
    await fireEvent.press(await screen.findByLabelText(t('cs.raise.open')));
    await fireEvent.press(await screen.findByLabelText('Harassment'));
    await fireEvent.press(await screen.findByLabelText(t('cs.about.other')));
    await fireEvent.changeText(screen.getByLabelText(t('cs.person')), 'Bilal');
    await fireEvent.press(screen.getByLabelText(t('cs.person.find')));
    expect(await screen.findByText(t('cs.reason.generic'))).toBeTruthy();
    r.state.offline = true;
    await fireEvent.changeText(screen.getByLabelText(t('cs.person')), 'Bilal Khan');
    await fireEvent.press(screen.getByLabelText(t('cs.person.find')));
    expect(await screen.findByText(t('cs.needs_connection'))).toBeTruthy();
    expect(screen.queryByText(t('cs.person.none'))).toBeNull();
  });
});

describe('own assets (S1.71c finding 9; FR-HRM-AST-06)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = say(language);
    it(`${language}: confirms receipt, asks to give back with a note, and offers neither for what was returned`, async () => {
      const row = { id: 'a1', tag: 'LAP-1', typeName: { en: 'Laptop', ur: 'لیپ ٹاپ' }, issuedOn: '2026-12-01', expectedReturnOn: null, returnedOn: null, status: 'issued', acknowledgedAt: null as string | null, returnRequestedAt: null as string | null };
      const r = rig({
        'GET /api/hrm/assets/my': () => json(200, [row, { ...row, id: 'a2', tag: 'BADGE-2', status: 'returned', returnedOn: '2026-12-10', acknowledgedAt: '2026-12-02T08:00:00Z' }]),
        'POST /api/hrm/assets/my/a1/acknowledge': () => { row.acknowledgedAt = '2026-12-23T04:00:00Z'; return json(200, {}); },
        'POST /api/hrm/assets/my/a1/return-request': () => { row.returnRequestedAt = '2026-12-23T04:00:00Z'; return json(200, {}); },
      });
      registerAssets(r.runtime);
      await wrap(language, r.screens.render('assets'));
      expect(await screen.findByText(/BADGE-2/)).toBeTruthy();
      expect(screen.getAllByLabelText(t('as.acknowledge'))).toHaveLength(1);
      await fireEvent.press(screen.getByLabelText(t('as.acknowledge')));
      await waitFor(() => expect(screen.queryByLabelText(t('as.acknowledge'))).toBeNull());
      await fireEvent.press(await screen.findByLabelText(t('as.give_back')));
      await fireEvent.changeText(screen.getByLabelText(t('as.note')), 'New one came');
      await fireEvent.press(screen.getByLabelText(t('as.ask')));
      await waitFor(() => expect(screen.queryByLabelText(t('as.give_back'))).toBeNull());
      await screen.findByText(/BADGE-2/);
      expect(r.sent.find((q) => q.path.endsWith('return-request'))?.body).toEqual({ note: 'New one came' });
      expect(rendered()).not.toMatch(/"(as|errors)\.[a-z_.]+"/);
      expect(r.state.touched).toEqual([]);
    });
  }
});
