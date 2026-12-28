// The trail's page and bar in English and Urdu (slice S1.81e; CR-199, R-1949, R-2263, R-2266, R-2271; FR-HRM-ATT-43, -79, FR-HRM-MUX-05, -08): every text comes from the catalogues, the notice stands
// with who will see the trail, taking the yes back needs two taps, and a day is shown as the server gave it, with no line, map or figure worked out from positions.
import { act, fireEvent, render, screen } from '@testing-library/react-native';
import { OfflineError, readMyTrail } from '@erp/mobile-api-client';
import { formatDateTime, formatDay, formatTime, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import type { TrailStatus } from '../../modules/erp-trail/src';
import { LookProvider } from '../shell/ui';
import { TrailBar } from './bar';
import { TrailsController } from './controller';
import { actedText } from '../work/says';
import { TrailsScreen } from './screens';

jest.mock('../files/secure', () => ({ holdSecureWindow: jest.fn(() => jest.fn()) }));
// eslint-disable-next-line @typescript-eslint/no-require-imports -- the mocked module is read back to count the holds
const secure = require('../files/secure') as { holdSecureWindow: jest.Mock };

const answer = {
  companyId: 'c1', asOf: '2026-12-28T04:00:00Z', recorded: true, why: null as string | null, assignedUntil: '2027-01-31', decision: 'accepted' as string | null,
  notice: { versionNo: 3, title: 'Your way during work', body: 'We record the way.', whoSees: { en: 'Who sees: your direct manager', ur: 'کون دیکھتا ہے: آپ کا مینیجر' } },
  viewers: [{ role: 'line_manager', text: { en: 'Now: your direct manager', ur: 'اس وقت: آپ کا مینیجر' } }],
  rules: { sampleIntervalMinutes: 5, minMovementM: 20, accuracyCeilingM: 100, maxPointsPerDay: 60, retentionDays: 30, batteryFloorPercent: null, pauseAllowed: true, pausesPerDay: 2, pauseMaxMinutes: 30 },
  session: { sessionId: 's1', openedAt: '2026-12-28T03:00:00Z', mustCloseAt: '2026-12-28T12:30:00Z', thisPhone: true } as object | null,
};
const running: TrailStatus = { session: 's1', open: true, running: true, quiet: null, since: null, pauses: 1, held: 0, visible: true, permitted: true, precise: true };
const DAY = {
  sessions: [{
    openedAt: '2026-12-28T03:00:00Z', closedAt: '2026-12-28T08:00:00Z', closeReason: 'check_out', pointsCount: 2, refusedCount: 1,
    points: [{ capturedAt: '2026-12-28T03:05:00Z', latitude: 24.861, longitude: 67.011 }, { capturedAt: '2026-12-28T04:00:00Z', latitude: 24.871, longitude: 67.021 }],
    gaps: [{ kind: 'pause', from: '2026-12-28T03:20:00Z', to: '2026-12-28T03:40:00Z' }],
  }],
};

/** The real controller with an answer and a phone in it; what it asks of the server and the phone is played. */
function controllerWith(my: object, status: TrailStatus | null) {
  const native = { status: () => status, addListener: () => ({ remove: () => undefined }), rest: jest.fn(async () => false), begin: jest.fn(), finish: jest.fn(), erase: jest.fn(async () => undefined), first: async () => [], drop: async () => undefined };
  const api = { json: jest.fn(async (_method: string, path: string) => ({ body: path.includes('/my/day') ? DAY : my })) };
  const c = new TrailsController({ api: () => api as never, outbox: () => null, store: () => null, native: status ? (native as never) : null, language: () => 'en', words: () => ({ channel: '', title: '', on: '', quiet: '' }), offered: () => true, allow: async () => undefined, secure: { get: async () => null, set: async () => undefined }, owner: async () => 'u1' });
  c.my = readMyTrail(my);
  c.status = status;
  return { c, api, native };
}
const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

describe('the page and the bar', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);
    const page = (c: TrailsController) => wrap(language, <TrailsScreen controller={c} timeZone={() => 'Asia/Karachi'} />);

    it(`${language}: R-2277: without a connection the page says from when its words are, and still offers the pause and the withdrawal`, async () => {
      const { c, api } = controllerWith({ ...answer, decision: 'accepted' }, running);
      api.json.mockRejectedValue(new OfflineError(null));
      c.recalled = '2026-12-28T04:00:00Z';
      await page(c);
      expect(screen.getByText(t('tr.recalled', { at: formatDateTime(language, new Date(c.recalled), 'Asia/Karachi') }))).toBeTruthy();
      expect(screen.getByLabelText(t('tr.pause'))).toBeTruthy();
      expect(screen.getByLabelText(t('tr.withdraw'))).toBeTruthy();
      expect(actedText(((key: never) => translate(language, key)) as never, 'tr', { kind: 'refused', code: 'withdraw_failed' }, 'tr.needs_connection')).toBe(t('tr.reason.withdraw_failed'));
    });

    it(`${language}: while it records: since when and until when at the latest, the pause with what is left of it, the rules, and who sees the trail`, async () => {
      const { c, native } = controllerWith(answer, running);
      await page(c);
      expect(screen.getAllByText(t('tr.bar.on')).length).toBe(1);
      expect(screen.getByText(t('tr.rules', { minutes: 5, days: 30 }))).toBeTruthy();
      expect(screen.getByText(t('tr.pause.help', { minutes: 30, left: 1 }))).toBeTruthy();
      expect(screen.getByText(answer.viewers[0]!.text[language])).toBeTruthy();
      expect(rendered()).not.toMatch(/"(tr|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.pause'))); });
      expect(native.rest).toHaveBeenCalledWith('pause');
      expect(screen.getByText(t('tr.pause.none'))).toBeTruthy(); // the phone said no
    });

    it(`${language}: the notice stands with who will see the trail directly under it, and offers yes and no`, async () => {
      const { c, api } = controllerWith({ ...answer, why: 'not_answered', decision: null, session: null }, { ...running, session: null, open: false, running: false });
      await page(c);
      const text = rendered();
      expect(text.indexOf(answer.notice.whoSees[language])).toBeGreaterThan(text.indexOf(answer.notice.body));
      expect(screen.getByText(t('tr.why.not_answered'))).toBeTruthy();
      expect(screen.queryByLabelText(t('tr.pause'))).toBeNull();
      expect(screen.getByLabelText(t('tr.decline'))).toBeTruthy();
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.accept'))); });
      expect(api.json).toHaveBeenCalledWith('POST', '/api/hrm/trails/my/decision', { companyId: 'c1', versionNo: 3, language: 'en', decision: 'accepted' });
    });

    it(`${language}: taking the yes back takes two taps`, async () => {
      const { c, native } = controllerWith(answer, running);
      await page(c);
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.withdraw'))); });
      expect(native.erase).not.toHaveBeenCalled();
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.withdraw.sure'))); });
      expect(native.erase).toHaveBeenCalledTimes(1);
    });

    it(`${language}: a day is asked for by a tap; it tells the times, the gap and its reason, and what the company did not take; the drawing is described in words`, async () => {
      const { c, api } = controllerWith(answer, running);
      await page(c);
      expect(api.json).not.toHaveBeenCalledWith('GET', expect.stringContaining('/my/day'));
      expect(screen.getByText(t('tr.day', { day: formatDay(language, '2026-12-28') }))).toBeTruthy();
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.day.show'))); });
      expect(api.json).toHaveBeenCalledWith('GET', '/api/hrm/trails/my/day?companyId=c1&date=2026-12-28');
      const at = (v: string) => formatTime(language, new Date(v), 'Asia/Karachi');
      expect(screen.getByText(t('tr.session.gap', { from: at('2026-12-28T03:20:00Z'), to: at('2026-12-28T03:40:00Z'), reason: t('tr.gap.pause') }))).toBeTruthy();
      expect(screen.getByText(t('tr.session.points', { kept: 2, refused: 1 }))).toBeTruthy();
      expect(screen.getByLabelText(t('tr.day.plot'))).toBeTruthy();
      expect(secure.holdSecureWindow).toHaveBeenCalled();
      expect(rendered()).not.toMatch(/24\.8|67\.0/); // no coordinate is written on the screen
      await act(async () => { await fireEvent.press(screen.getByLabelText(t('tr.day.before'))); });
      expect(api.json).toHaveBeenCalledWith('GET', '/api/hrm/trails/my/day?companyId=c1&date=2026-12-27');
    });

    it(`${language}: the bar says on every screen what holds, with a mark and words, and says nothing when there is nothing to say`, async () => {
      for (const [status, mood] of [
        [running, 'on'], [{ ...running, quiet: 'pause' }, 'pause'], [{ ...running, quiet: 'break' }, 'break'], [{ ...running, quiet: 'battery' }, 'quiet'], [{ ...running, running: false }, 'quiet'], [{ ...running, visible: false }, 'hidden'],
        [{ ...running, open: false, permitted: false }, 'blocked'],
      ] as const) {
        const { c } = controllerWith(answer, status);
        const open = jest.fn();
        const view = await wrap(language, <TrailBar controller={c} onOpen={open} />);
        await fireEvent.press(screen.getByLabelText(t(`tr.bar.${mood}`)));
        expect(open).toHaveBeenCalled();
        await view.unmount();
      }
      const { c } = controllerWith({ ...answer, session: null }, { ...running, open: false });
      await wrap(language, <TrailBar controller={c} onOpen={() => undefined} />);
      expect(screen.queryByRole('button')).toBeNull();
    });
  }
});
