import { fireEvent, render, screen } from '@testing-library/react-native';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fetchPlanned, punchView, readMonth } from '@erp/mobile-api-client';
import type { ApiClient, OutboxItem } from '@erp/mobile-api-client';
import type { PunchView } from '@erp/mobile-api-client';
import { formatNumber, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import type { AttendanceController } from './controller';
import { AttendanceScreen } from './screens';

const flagged: PunchView = {
  key: 'k1', direction: 'in', state: 'flagged', tone: 'info', capturedAt: '2026-12-14T03:58:00Z', receivedAt: '2026-12-14T06:20:00Z', result: 'outside', distanceM: 412.4, accuracyM: 11.6, locationChecked: true,
  exceptionKind: 'outside_fence', review: 'manager', reason: null, sentLater: true, clockFlagged: false, skewSeconds: 0, duplicate: false,
};
const refused: PunchView = { ...flagged, key: 'k2', state: 'rejected', tone: 'bad', reason: 'errors.hrm.attendance.request.period_locked', exceptionKind: null, review: null, sentLater: false };

function fake(overrides: Partial<Record<keyof AttendanceController, unknown>> = {}): AttendanceController & Record<string, jest.Mock> {
  return {
    loadNotice: jest.fn(async () => null),
    acceptNotice: jest.fn(async () => 'acknowledged'),
    punch: jest.fn(async () => ({ kind: 'sent', view: flagged, location: null })),
    punches: jest.fn(async () => [flagged, refused]),
    discard: jest.fn(async () => undefined),
    openLocationSettings: jest.fn(),
    requestCorrection: jest.fn(async () => ({ kind: 'gaps', gaps: ['reason'] })),
    month: jest.fn(async () => ({
      kind: 'cache',
      value: readMonth({ month: '2026-12', today: '2026-12-14', cacheMonths: 3, days: [{ date: '2026-12-01', result: 'present', firstIn: '2026-12-01T04:00:00Z', lastOut: '2026-12-01T12:00:00Z', flags: ['locked'] }, { date: '2026-12-02', result: null, flags: [] }], exceptions: [{ id: 'x1', workDate: '2026-12-02', kind: 'missing_out', status: 'open', location: false }], requests: [] }),
    })),
    day: jest.fn(async () => ({ kind: 'offline' })),
    positions: jest.fn(async () => ({ kind: 'offline' })),
    ...overrides,
  } as unknown as AttendanceController & Record<string, jest.Mock>;
}

const wrap = async (language: Language, controller: AttendanceController, later = true, open: { start?: 'shifts'; of?: string } = {}) =>
  await render(<LookProvider language={language} themeName="light" primary={null}><AttendanceScreen controller={controller} timeZone={() => 'Asia/Karachi'} sendsLater={() => later} {...open} /></LookProvider>);

/** The rendered tree as text: a key that has no text in the catalogue would show as `att.…`, a raw server code as `errors.…`. */
const rendered = () => JSON.stringify(screen.toJSON());

describe('attendance screens (S1.68a items 1, 2, 5 and 7; FR-HRM-MOB-40, MOB-41, MUX-05, MUX-07, MUX-08)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);

    it.each(['errors.sync.online_only', 'errors.sync.outside_backdating_window', 'errors.hrm.location.offline_not_allowed'])(`${language}: S1.81e review M4: a punch refused for coming late (%s) says that it does not count and that a correction is needed`, async (reason) => {
      await wrap(language, fake({ punches: jest.fn(async () => [{ ...refused, direction: 'out', reason }]) }));
      expect((await screen.findAllByText(t('att.reason.late_punch'))).length).toBeGreaterThan(0);
    });

    it.each([true, false])(`${language}: R-2279 (c), OFF-01, MUX-08: a punch and a correction without a connection promise "sent later" only where the company allows offline time (%s)`, async (later) => {
      const kept: PunchView = { ...flagged, state: 'captured', tone: 'wait', receivedAt: null, result: null, distanceM: null, exceptionKind: null, review: null, sentLater: false };
      await wrap(language, fake({
        punch: jest.fn(async () => ({ kind: 'sent', view: kept, location: null })), punches: jest.fn(async () => [kept]),
        requestCorrection: jest.fn(async () => ({ kind: 'sent', item: { state: 'captured', reason: null } })),
      }), later);
      const said = (yes: Parameters<typeof translate>[1], no: Parameters<typeof translate>[1]) => {
        expect(rendered()).toContain(t(later ? yes : no));
        expect(rendered()).not.toContain(t(later ? no : yes));
      };
      await fireEvent.press(await screen.findByLabelText(t('att.punch.in')));
      said('att.punch.kept_on_phone', 'att.punch.connect_now');
      await fireEvent.press(screen.getByLabelText(t('att.tab.correct')));
      expect(rendered().includes(t('att.correct.later'))).toBe(later);
      await fireEvent.press(screen.getByLabelText(t('att.correct.send')));
      said('att.correct.queued', 'att.correct.connect_now');
    });

    it(`${language}: G25, FR-HRM-ATT-07: the coming shifts are read from the real answer of the server, hours, days off and empty days in words`, async () => {
      const real: unknown = JSON.parse(readFileSync(join(__dirname, '../../../../../tests/WebAnswers/planned-shifts.json'), 'utf8'));
      const value = await fetchPlanned({ json: async () => ({ body: real }) } as unknown as ApiClient);
      await wrap(language, fake({ planned: jest.fn(async () => ({ kind: 'server', value })) }));
      await fireEvent.press(await screen.findByLabelText(t('att.tab.shifts')));
      expect(await screen.findByText(/09:00–17:00/)).toBeTruthy();
      expect(screen.getByText(t('att.chip.weekly_off'))).toBeTruthy();
      expect(screen.getByText(t('att.items.none'))).toBeTruthy();
      expect(rendered()).not.toMatch(/att\.(?:items|chip)\./);
    });

    it(`${language}: G25, FR-HRM-ATT-07: a message about somebody of the team opens that person's shifts under their number`, async () => {
      const real = JSON.parse(readFileSync(join(__dirname, '../../../../../tests/WebAnswers/planned-shifts.json'), 'utf8')) as Record<string, unknown>;
      const json = jest.fn(async () => ({ body: { ...real, own: false } }));
      const planned = jest.fn(async (of?: string | null) => ({ kind: 'server', value: await fetchPlanned({ json } as unknown as ApiClient, of) }));
      await wrap(language, fake({ planned }), true, { start: 'shifts', of: 'e7' });
      expect(await screen.findByText(String(real.employeeNo))).toBeTruthy();
      expect(json).toHaveBeenCalledWith('GET', '/api/hrm/shifts/planned?employment=e7');
      await fireEvent.press(screen.getByLabelText(t('att.tab.shifts'))); // the tab is the person's own again
      expect(planned).toHaveBeenLastCalledWith(undefined);
    });

    it(`${language}: G25, FR-HRM-ATT-39: a check-in at the place of the field duty is not called outside and names no distance`, async () => {
      const item = { key: 'k9', state: 'accepted', body: { direction: 'in' }, detail: { punch: { result: 'outside', atFieldDuty: true, distanceM: 5200, locationChecked: true } }, capturedAt: '2026-12-14T03:58:00Z', receivedAt: '2026-12-14T03:58:02Z', reason: null, clockFlagged: false, skewSeconds: 0 } as unknown as OutboxItem;
      await wrap(language, fake({ punch: jest.fn(async () => ({ kind: 'sent', view: punchView(item), location: null })), punches: jest.fn(async () => []) }));
      await fireEvent.press(await screen.findByLabelText(t('att.punch.in')));
      expect(await screen.findByText(t('att.result.field_duty'))).toBeTruthy();
      expect(screen.queryByText(t('att.result.outside'))).toBeNull();
      expect(rendered()).not.toContain(formatNumber(language, 5200));
    });

    it(`${language}: the punch buttons have names, the last punch shows the server's verdict, distance and both times, and the layout follows the language`, async () => {
      const controller = fake();
      await wrap(language, controller);
      expect(await screen.findByLabelText(t('att.punch.in'))).toBeTruthy();
      expect(screen.getByLabelText(t('att.punch.out'))).toBeTruthy();
      expect(screen.getByLabelText(t('att.punch.break_out'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.punch.in')));
      expect(controller.punch).toHaveBeenCalledWith('in', '');
      expect(await screen.findByText(t('att.result.outside'))).toBeTruthy();
      expect(screen.getAllByLabelText(t('att.state.flagged')).length).toBeGreaterThan(0); // text plus a mark, never colour alone
      expect(screen.getByText(t('att.flag.outside_fence'))).toBeTruthy();
      expect(screen.getByText(t('att.review.manager'))).toBeTruthy();
      expect(screen.getByText(t('att.result.accuracy', { metres: formatNumber(language, 12) }))).toBeTruthy(); // MOB-45: the accuracy reached
      const tabs = screen.getAllByRole('tab');
      expect(tabs).toHaveLength(5); // with the coming shifts (G25)
      expect(tabs.filter((tab) => tab.props.accessibilityState?.selected === true)).toHaveLength(1); // L7: TalkBack hears which tab is open
      expect(screen.getAllByText(t('att.reason.period_locked')).length).toBeGreaterThan(0); // a refusal in plain words, never its code
      expect(rendered()).not.toMatch(/"(att|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: ATT-43: the notice is shown in full and accepting it sends the waiting punch`, async () => {
      const controller = fake({
        punch: jest.fn().mockResolvedValueOnce({ kind: 'notice', notice: { companyId: 'c', locationEnabled: true, notice: { versionNo: 1, language, title: 'Notice title', body: 'Notice body' }, acknowledged: false } })
          .mockResolvedValue({ kind: 'sent', view: flagged, location: 'permission_denied' }),
      });
      await wrap(language, controller);
      await fireEvent.press(await screen.findByLabelText(t('att.punch.out')));
      expect(await screen.findByText('Notice body')).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.notice.accept')));
      expect(controller.acceptNotice).toHaveBeenCalled();
      expect(controller.punch).toHaveBeenCalledTimes(2);
      expect(await screen.findByText(t('att.location.permission_denied'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.location.open_settings')));
      expect(controller.openLocationSettings).toHaveBeenCalled();
    });

    it(`${language}: MOB-41: the month is a calendar whose days are named with their result and flags; the phone's copy is labelled`, async () => {
      await wrap(language, fake());
      await fireEvent.press(await screen.findByLabelText(t('att.tab.month')));
      expect(await screen.findByText(t('att.month.from_phone'))).toBeTruthy();
      const cells = screen.getAllByRole('button').filter((b) => String(b.props.accessibilityLabel ?? '').includes(t('att.flag_day.locked')));
      expect(cells).toHaveLength(1);
      expect(String(cells[0]?.props.accessibilityLabel)).toContain(t('att.chip.present'));
      expect(screen.getAllByRole('button').some((b) => String(b.props.accessibilityLabel ?? '').includes(t('att.chip.not_processed')))).toBe(true); // never "absent"
    });

    it(`${language}: ATT-79: one day shows its result, punches and lock in the language's layout`, async () => {
      const controller = fake({
        month: jest.fn(async () => ({ kind: 'server', value: readMonth({ month: '2026-12', today: '2026-12-14', cacheMonths: 3, days: [{ date: '2026-12-01', result: 'late', flags: ['locked'] }], exceptions: [], requests: [] }) })),
        day: jest.fn(async () => ({ kind: 'server', value: { date: '2026-12-01', locked: true, day: { result: 'late', firstIn: '2026-12-01T04:20:00Z', lastOut: '2026-12-01T12:00:00Z', workedMinutes: 460, lateMinutes: 20, earlyMinutes: 0, overtimeMinutes: 0, shift: { code: 'S1', name: { en: 'Day shift', ur: 'دن کی شفٹ' }, start: null, end: null }, processedAt: null }, events: [{ id: 'e1', at: '2026-12-01T04:20:00Z', receivedAt: null, direction: 'in', source: 'mobile', duplicate: false, correction: false, locationResult: 'inside', exception: false }], exceptions: [], requests: [] } })),
      });
      await wrap(language, controller);
      await fireEvent.press(await screen.findByLabelText(t('att.tab.month')));
      const cell = (await screen.findAllByRole('button')).find((b) => String(b.props.accessibilityLabel ?? '').includes(t('att.chip.late')));
      await fireEvent.press(cell!);
      expect(await screen.findByText(t('att.day.locked'))).toBeTruthy();
      expect(screen.getByText(t('att.day.shift', { name: language === 'ur' ? 'دن کی شفٹ' : 'Day shift' }))).toBeTruthy();
      expect(screen.queryByLabelText(t('att.day.correct'))).toBeNull(); // a locked day offers no correction: HR adjusts it
      expect(rendered()).not.toMatch(/"(att|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: ATT-56: an open exception can be explained from the exceptions list; the form says what is missing`, async () => {
      const controller = fake();
      await wrap(language, controller);
      await fireEvent.press(await screen.findByLabelText(t('att.tab.exceptions')));
      await fireEvent.press(await screen.findByLabelText(t('att.items.explain')));
      expect(await screen.findByText(t('att.correct.explain_title'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.correct.send')));
      expect(controller.requestCorrection).toHaveBeenCalledWith(expect.objectContaining({ exceptionId: 'x1', workDate: '2026-12-02' }));
      expect(await screen.findByText(t('att.correct.gap.reason'))).toBeTruthy();
    });
  }

  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    it(`${language}: S1.68c R-1020: a review sent back is answered with a reason and proof files, and a submitted correction can get proof`, async () => {
      const proof = { list: jest.fn(async () => ({ kind: 'server', value: [] })), add: jest.fn(async () => ({ kind: 'added', name: 'proof.jpg' })) };
      const controller = fake({
        returnedReviews: jest.fn(async () => ({ kind: 'server', value: [{ id: 'x9', workDate: '2026-12-03', kind: 'outside_fence', reason: 'Was at the client site', rowVersion: 4 }] })),
        answerReview: jest.fn(async () => ({ kind: 'done' })),
        month: jest.fn(async () => ({ kind: 'server', value: readMonth({ month: '2026-12', today: '2026-12-14', days: [], exceptions: [], requests: [{ id: 'q1', workDate: '2026-12-02', reason: 'Forgot to punch out', status: 'submitted' }] }) })),
      });
      await render(<LookProvider language={language} themeName="light" primary={null}><AttendanceScreen controller={controller} timeZone={() => 'Asia/Karachi'} sendsLater={() => true} proof={proof as never} /></LookProvider>);
      await fireEvent.press(await screen.findByLabelText(t('att.tab.exceptions')));
      expect(await screen.findByText(t('att.returned.title'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.returned.answer')));
      expect(screen.getByDisplayValue('Was at the client site')).toBeTruthy();
      expect(await screen.findAllByText(t('fl.title'))).toHaveLength(1);
      await fireEvent.press(screen.getByLabelText(t('att.returned.send')));
      expect(controller.answerReview).toHaveBeenCalledWith(expect.objectContaining({ id: 'x9', rowVersion: 4 }), 'Was at the client site');
      expect(await screen.findByText(t('att.returned.sent'))).toBeTruthy();
      // The submitted correction offers proof; the block opens only on request.
      await fireEvent.press(screen.getByLabelText(t('att.proof.add')));
      expect(await screen.findByLabelText(t('fl.take_photo'))).toBeTruthy();
    });
  }
});
