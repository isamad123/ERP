import { fireEvent, render, screen } from '@testing-library/react-native';
import { readCoverage, readLeaveDetail, readLeaveHistory, readLeavePreview, readLeaveSummary, readTask } from '@erp/mobile-api-client';
import { formatNumber, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import type { LeaveController } from './controller';
import { LeaveDecisionScreen, LeaveScreen } from './screens';

const summary = readLeaveSummary({
  employmentId: 'e1', today: '2026-12-14',
  balances: [
    { leaveTypeId: 't1', code: 'ANNUAL', name: { en: 'Annual leave', ur: 'سالانہ چھٹی' }, unit: 'half_day', counting: 'working_days', requiresDocument: false, leaveYear: 2026, yearStart: '2026-01-01', yearEnd: '2026-12-31', balance: 7.5, pending: 1, expiring: [{ quantity: 2, expiresOn: '2026-12-31' }], policy: { code: 'LEAVE', version: 1, model: 'manual' } },
    { leaveTypeId: 't2', code: 'SICK', name: { en: 'Sick leave', ur: 'بیماری کی چھٹی' }, unit: 'day', counting: 'calendar_days', requiresDocument: true, leaveYear: 2026, balance: 3, pending: 0, expiring: [], policy: null, noPolicy: { reason: 'type_not_in_policy' } },
  ],
  holidays: { holidays: [{ holiday: { date: '2026-12-25', name: { en: 'Quaid-e-Azam Day', ur: 'یوم قائد' }, kind: 'public' } }] },
});
const history = readLeaveHistory({
  total: 3, limit: 20, offset: 0,
  items: [
    { id: 'r1', requestNo: 'LV-1', leaveTypeId: 't1', leaveTypeName: { en: 'Annual leave', ur: 'سالانہ چھٹی' }, unit: 'half_day', status: 'draft', startDate: '2026-12-21', endDate: '2026-12-22', days: 2, actions: ['submit', 'edit', 'cancel'], rowVersion: 3 },
    { id: 'r2', requestNo: 'LV-2', leaveTypeId: 't1', leaveTypeName: { en: 'Annual leave', ur: 'سالانہ چھٹی' }, unit: 'half_day', status: 'submitted', startDate: '2026-12-10', endDate: '2026-12-10', days: 1, actions: ['withdraw'], workflowInstanceId: 'i2', rowVersion: 2 },
    { id: 'r3', requestNo: 'LV-3', leaveTypeId: 't1', leaveTypeName: { en: 'Annual leave', ur: 'سالانہ چھٹی' }, unit: 'half_day', status: 'rejected', startDate: '2026-11-10', endDate: '2026-11-11', days: 2, actions: [], rowVersion: 2 },
  ],
});
const preview = readLeavePreview({
  allowed: true,
  plan: { days: [{ date: '2026-12-21', dayType: 'working', quantity: 1, kind: 'leave', part: 'full', reason: 'hrm.leave.day.leave' }, { date: '2026-12-26', dayType: 'weekly_off', quantity: 1, kind: 'sandwich', part: 'full', reason: 'hrm.leave.day.sandwich_weekly_off' }], total: 2, unit: 'half_day', balance: 7.5, pending: 1, after: 5.5 },
});

function fake(overrides: Partial<Record<keyof LeaveController, unknown>> = {}): LeaveController & Record<string, jest.Mock> {
  return {
    summary: jest.fn(async () => ({ kind: 'server', value: summary })),
    history: jest.fn(async () => ({ kind: 'server', value: history })),
    notes: jest.fn(async () => [{ step: { en: 'Line manager', ur: 'لائن مینیجر' }, status: 'rejected', comment: 'Busy week, ask again after the 15th', actedAt: '2026-12-11T08:00:00Z' }]),
    detail: jest.fn(async () => ({ kind: 'server', value: readLeaveDetail({ id: 'r2', requestNo: 'LV-2', workflowInstanceId: 'i2', status: 'submitted', startDate: '2026-12-10', endDate: '2026-12-10', days: 1, unit: 'half_day', dayList: [{ date: '2026-12-10', quantity: 1, kind: 'leave' }] }) })),
    preview: jest.fn(async () => ({ kind: 'server', value: preview })),
    apply: jest.fn(async () => ({ kind: 'saved', saved: { id: 'r9', requestNo: 'LV-9', status: 'submitted', rowVersion: 1, documentRequired: false }, sent: true })),
    change: jest.fn(async () => ({ kind: 'done', action: 'change' })),
    act: jest.fn(async () => ({ kind: 'done', action: 'submit' })),
    phoneDrafts: jest.fn(async () => []),
    deletePhoneDraft: jest.fn(async () => undefined),
    decision: jest.fn(async () => ({
      kind: 'server',
      value: {
        task: readTask({ task: { id: 'k1', status: 'pending' }, request: { documentId: 'r2', documentType: 'hrm.leave_request' }, context: { requesterName: 'Ayesha Khan', actions: ['approve', 'reject'], reasonRequired: ['reject'] } }),
        detail: readLeaveDetail({ id: 'r2', requestNo: 'LV-2', status: 'submitted', startDate: '2026-12-10', endDate: '2026-12-12', days: 3, unit: 'half_day', impact: { balance: 7.5, pending: 0, returned: 1.5, after: 6 } }),
        coverage: readCoverage({ teamKnown: true, limitPercent: 30, teamSize: 5, warn: true, days: [{ date: '2026-12-10', teamSize: 5, away: 2, percent: 40, warn: true, people: [{ employeeNo: 'E2', firstName: 'Bilal', lastName: 'Ahmed' }] }] }),
      },
    })),
    decide: jest.fn(async () => ({ kind: 'done', status: 'approved' })),
    ...overrides,
  } as unknown as LeaveController & Record<string, jest.Mock>;
}

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

describe('leave screens (S1.68b items 8 to 11; FR-HRM-MOB-50 to -52, LVE-04, LVE-17, MUX-05, MUX-08, FR-XM-32)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    const name = (en: string, ur: string) => (language === 'ur' ? ur : en);

    it(`${language}: MOB-50: each type shows its balance in its unit, what waits, what expires, the policy or that none applies, and the holidays; layout follows the language`, async () => {
      await wrap(language, <LeaveScreen controller={fake()} />);
      expect(await screen.findByText(name('Annual leave', 'سالانہ چھٹی'))).toBeTruthy();
      expect(screen.getByText(t('lv.unit.half_day', { value: formatNumber(language, 7.5) }))).toBeTruthy();
      expect(screen.getByText(t('lv.balance.pending', { value: t('lv.unit.half_day', { value: formatNumber(language, 1) }) }))).toBeTruthy();
      expect(screen.getByText(t('lv.balance.policy', { code: 'LEAVE' }))).toBeTruthy();
      expect(screen.getByText(t('lv.balance.no_policy'))).toBeTruthy();
      expect(screen.getByText(t('lv.balance.document'))).toBeTruthy();
      expect(screen.getByText(name('Quaid-e-Azam Day', 'یوم قائد'))).toBeTruthy();
      expect(screen.getAllByRole('tab')).toHaveLength(3);
      expect(rendered()).not.toMatch(/"(lv|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: MOB-50: without a connection the balances say they need one, never a blank or a stale number`, async () => {
      await wrap(language, <LeaveScreen controller={fake({ summary: jest.fn(async () => ({ kind: 'offline' })) })} />);
      expect(await screen.findByText(t('lv.needs_connection'))).toBeTruthy();
      expect(screen.getByLabelText(t('lv.retry'))).toBeTruthy();
    });

    it(`${language}: MOB-52, MUX-05: requests show a status chip with a word and the actions the server still offers; a draft is sent from the list`, async () => {
      const controller = fake();
      await wrap(language, <LeaveScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('lv.tab.history')));
      expect((await screen.findAllByText(new RegExp(t('lv.chip.draft')))).length).toBeGreaterThan(0);
      expect(screen.getAllByText(new RegExp(t('lv.chip.pending'))).length).toBeGreaterThan(0);
      expect(screen.getAllByText(new RegExp(t('lv.chip.rejected'))).length).toBeGreaterThan(0);
      expect(screen.getByLabelText(t('lv.action.withdraw'))).toBeTruthy();
      expect(screen.queryByLabelText(t('lv.action.change'))).toBeNull(); // not offered for these: the server's list decides
      await fireEvent.press(screen.getByLabelText(t('lv.action.submit')));
      expect(controller.act).toHaveBeenCalledWith(expect.objectContaining({ id: 'r1' }), 'submit', '');
      expect(await screen.findByText(t('lv.action.done.submit'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(lv|errors)\.[a-z_.]+"/);
    });

    it(`${language}: MOB-52: one request shows its status, the days and what the approvers decided with their comment`, async () => {
      const controller = fake();
      await wrap(language, <LeaveScreen controller={controller} requestId="r2" />);
      expect(await screen.findByText(t('lv.track.title', { number: 'LV-2' }))).toBeTruthy();
      expect(controller.notes).toHaveBeenCalledWith('i2');
      expect(screen.getByText('Busy week, ask again after the 15th')).toBeTruthy();
      expect(screen.getByText(new RegExp(t('lv.note.rejected')))).toBeTruthy();
      expect(screen.getByText(t('lv.track.decisions'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(lv|errors)\.[a-z_.]+"/);
    });

    it(`${language}: MOB-51: the form says what is missing, shows the effect on the balance with each day's reason before sending, and sends once`, async () => {
      const controller = fake();
      await wrap(language, <LeaveScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('lv.tab.apply')));
      await fireEvent.press(await screen.findByLabelText(t('lv.apply.preview')));
      expect(controller.preview).toHaveBeenCalled();
      await fireEvent.press(screen.getByLabelText(name('Annual leave', 'سالانہ چھٹی')));
      await fireEvent.changeText(screen.getByLabelText(t('lv.apply.start')), '2026-12-21');
      await fireEvent.press(screen.getByLabelText(t('lv.apply.preview')));
      expect(await screen.findByText(new RegExp(t('lv.preview.ok')))).toBeTruthy();
      expect(screen.getByText(t('lv.day.sandwich_weekly_off'))).toBeTruthy(); // the server's explanation of a counted day, in plain words
      expect(controller.preview).toHaveBeenLastCalledWith(expect.objectContaining({ leaveTypeId: 't1', startDate: '2026-12-21' }), undefined); // a new request: about no other leave
      await fireEvent.press(screen.getByLabelText(t('lv.apply.send')));
      expect(controller.apply).toHaveBeenCalledWith(expect.objectContaining({ leaveTypeId: 't1', startDate: '2026-12-21' }), true, expect.anything());
      expect(await screen.findByText(t('lv.apply.sent', { number: 'LV-9' }))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(lv|errors)\.[a-z_.]+"/);
    });

    it(`${language}: CR-230: a balance names the leave still to come, a change is previewed as a change, a refusal says its facts, and cancelling asks why`, async () => {
      const ahead = readLeaveSummary({ employmentId: 'e1', balances: [{ leaveTypeId: 't1', code: 'ANNUAL', name: { en: 'Annual leave', ur: 'سالانہ چھٹی' }, unit: 'day', balance: 10, approvedAhead: 3, afterApproved: 7 }] });
      const approved = readLeaveHistory({ total: 1, items: [{ id: 'r5', requestNo: 'LV-5', leaveTypeId: 't1', leaveTypeName: { en: 'Annual leave' }, unit: 'day', status: 'approved', startDate: '2026-12-21', endDate: '2026-12-22', days: 2, actions: ['change', 'cancel'], rowVersion: 3 }] });
      const refused = readLeavePreview({ allowed: false, error: 'errors.hrm.leave.request.blackout', details: { restriction: 'STOCK', reason: 'Stock taking', minNoticeDays: 7 }, plan: {} });
      const controller = fake({
        summary: jest.fn(async () => ({ kind: 'server', value: ahead })), history: jest.fn(async () => ({ kind: 'server', value: approved })), preview: jest.fn(async () => ({ kind: 'server', value: refused })),
      });
      await wrap(language, <LeaveScreen controller={controller} />);
      const days = (n: number) => t('lv.unit.day', { value: formatNumber(language, n) });
      expect(await screen.findByText(t('lv.balance.ahead', { value: days(3), after: days(7) }))).toBeTruthy();

      await fireEvent.press(screen.getByRole('tab', { name: t('lv.tab.history') }));
      await fireEvent.press(await screen.findByRole('button', { name: t('lv.action.cancel') }));
      expect(screen.getByLabelText(t('lv.action.why'))).toBeTruthy();
      await fireEvent.press(screen.getByRole('button', { name: t('lv.action.confirm_cancel') }));
      expect(await screen.findByText(t('lv.action.why_needed'))).toBeTruthy();
      expect(controller.act).not.toHaveBeenCalled();

      await fireEvent.press(screen.getByRole('button', { name: t('lv.action.change') }));
      await fireEvent.press(await screen.findByRole('button', { name: t('lv.apply.preview') }));
      expect(await screen.findByText(t('lv.preview.because', { reason: 'Stock taking' }))).toBeTruthy();
      expect(screen.getByText(t('lv.preview.notice', { value: formatNumber(language, 7) }))).toBeTruthy();
      expect(controller.preview).toHaveBeenCalledWith(expect.objectContaining({ startDate: '2026-12-21' }), { modifiesRequestId: 'r5' });
    });

    it(`${language}: OFF-01, MUX-08: with no connection the form values stay on the phone and the person is told sending needs one; a refusal is shown in plain words`, async () => {
      const controller = fake({
        apply: jest.fn()
          .mockResolvedValueOnce({ kind: 'kept_on_phone', draft: { id: 'd', leaveTypeId: 't1', startDate: '2026-12-21', savedAt: 'x' }, wantedToSend: true })
          .mockResolvedValueOnce({ kind: 'refused', code: 'errors.hrm.leave.request.overlap' }),
      });
      await wrap(language, <LeaveScreen controller={controller} />);
      await fireEvent.press(await screen.findByLabelText(t('lv.tab.apply')));
      await fireEvent.press(await screen.findByLabelText(name('Annual leave', 'سالانہ چھٹی')));
      await fireEvent.changeText(screen.getByLabelText(t('lv.apply.start')), '2026-12-21');
      await fireEvent.press(screen.getByLabelText(t('lv.apply.send')));
      expect(await screen.findByText(t('lv.apply.send_needs_connection'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('lv.apply.send')));
      expect(await screen.findByText(t('lv.reason.overlap'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"errors\.[a-z_.]+"/);
    });

    it(`${language}: MOB-51: a leave type that needs a document says so plainly (the phone cannot attach files yet)`, async () => {
      await wrap(language, <LeaveScreen controller={fake()} />);
      await fireEvent.press(await screen.findByLabelText(t('lv.tab.apply')));
      await fireEvent.press(await screen.findByLabelText(name('Sick leave', 'بیماری کی چھٹی')));
      expect(screen.getByText(t('lv.apply.document_note'))).toBeTruthy();
    });

    it(`${language}: LVE-17: the approver sees the request, the balance effect and who else is away, and approves with a comment; a refusal of one's own request is the server's words`, async () => {
      const controller = fake({
        decide: jest.fn().mockResolvedValueOnce({ kind: 'refused', code: 'errors.workflow.sod_conflict' }).mockResolvedValueOnce({ kind: 'done', status: 'approved' }),
      });
      await wrap(language, <LeaveDecisionScreen controller={controller} taskId="k1" />);
      expect(await screen.findByText(t('lv.decide.requester', { name: 'Ayesha Khan' }))).toBeTruthy();
      expect(screen.getByText(t('lv.decide.balance', { balance: formatNumber(language, 7.5), after: formatNumber(language, 6) }))).toBeTruthy();
      expect(screen.getByText(`${t('lv.preview.returned')}: ${formatNumber(language, 1.5)}`)).toBeTruthy(); // a change: the figures add up (R-3438)
      expect(screen.getByText(t('lv.decide.coverage_warn'), { exact: false })).toBeTruthy();
      expect(screen.getByText('Bilal Ahmed')).toBeTruthy();
      expect(screen.queryByLabelText(t('lv.decide.return'))).toBeNull(); // only the decisions the server offers
      await fireEvent.press(screen.getByLabelText(t('lv.decide.reject')));
      expect(screen.getByText(t('lv.decide.comment_required'))).toBeTruthy(); // reject needs a reason; nothing is sent yet
      expect(controller.decide).not.toHaveBeenCalled();
      await fireEvent.changeText(screen.getByLabelText(t('lv.decide.comment')), 'Busy week');
      await fireEvent.press(screen.getByLabelText(t('lv.decide.approve')));
      expect(await screen.findByText(t('lv.reason.own_request'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('lv.decide.approve')));
      expect(controller.decide).toHaveBeenLastCalledWith('k1', 'approve', 'Busy week');
      expect(await screen.findByText(t('lv.decide.done.approve'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(lv|errors)\.[a-z_.]+"/);
    });
  }

  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`${language}: S1.68c R-1072: a draft request gets the camera and file buttons for its supporting document, a sent one only lists the files`, async () => {
      const proof = { list: jest.fn(async () => ({ kind: 'server', value: [{ id: 'f1', fileName: 'certificate.pdf', contentType: 'application/pdf', size: 10 }] })), add: jest.fn(async () => ({ kind: 'added', name: 'x.jpg' })) };
      const draft = fake({ detail: jest.fn(async () => ({ kind: 'server', value: readLeaveDetail({ id: 'r1', requestNo: 'LV-1', status: 'draft', startDate: '2026-12-21', endDate: '2026-12-22', days: 2, unit: 'half_day' }) })) });
      await wrap(language, <LeaveScreen controller={draft} requestId="r1" proof={proof as never} />);
      expect(await screen.findByText('certificate.pdf')).toBeTruthy();
      expect(screen.getByLabelText(t('fl.take_photo'))).toBeTruthy();
      expect(screen.getByLabelText(t('fl.choose_file'))).toBeTruthy();
      expect(proof.list).toHaveBeenCalledWith('hrm.leave_requests', 'r1');
    });

    it(`${language}: S1.68c R-1072: a request that was sent shows its files but no way to add one`, async () => {
      const proof = { list: jest.fn(async () => ({ kind: 'server', value: [{ id: 'f1', fileName: 'certificate.pdf', contentType: 'application/pdf', size: 10 }] })), add: jest.fn() };
      await wrap(language, <LeaveScreen controller={fake()} requestId="r2" proof={proof as never} />);
      expect(await screen.findByText('certificate.pdf')).toBeTruthy();
      expect(screen.queryByLabelText(t('fl.take_photo'))).toBeNull();
    });
  }
});
