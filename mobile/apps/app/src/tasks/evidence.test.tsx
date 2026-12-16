import { fireEvent, render, screen } from '@testing-library/react-native';
import { queuedTaskItems, readClearance, readTaskDetail } from '@erp/mobile-api-client';
import type { OutboxItem } from '@erp/mobile-api-client';
import { formatNumber, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { secureHolders } from '../files/secure';
import type { ProofController } from '../files/proof';
import { LookProvider } from '../shell/ui';
import type { TasksController } from './controller';
import { TasksScreen } from './screens';

jest.mock('../../modules/erp-security/src', () => ({ setSecureWindow: async () => true, renderPdfPage: async () => null }));

const ID = '0192a000-0000-7000-8000-000000000001';
const detail = (extra: Record<string, unknown> = {}) => readTaskDetail({
  id: ID, taskNo: 'TSK-2026-0009', title: 'Deliver the meter', priority: 'normal', status: 'in_progress', overdue: false, dueDate: '2026-12-16', rowVersion: 3, companyId: 'co',
  type: { code: 'visit', name: { en: 'Visit' } }, checkpoints: [], evidenceRules: { photos: 1, documents: 0, signature: true, summaryRequired: false, workMinutesRequired: false },
  locationEvents: ['start', 'submission'], locationPolicy: { outOfArea: 'flag' }, assignedLocation: { latitude: 24.86, longitude: 67.01, radiusM: 100 }, ...extra,
});
const item = (over: Partial<OutboxItem>): OutboxItem => ({
  key: 'k1', command: 'hrm.task.start', method: 'POST', path: `/api/hrm/tasks/${ID}/start`, body: {}, capturedAt: '2026-12-16T05:00:00Z', evidence: [], state: 'captured', attempts: 0, failures: 0,
  nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null, ...over,
});
const photoDraft = { ref: 'r1', ownerType: 'hrm.tasks', ownerId: ID, kind: 'photo' as const, name: 'photo-1.jpg', contentType: 'image/jpeg', size: 3, takenAt: '2026-12-16T05:00:00Z', checkpointId: null, fileId: null };

function fake(overrides: Partial<Record<keyof TasksController, unknown>> = {}): TasksController & Record<string, jest.Mock> {
  const sent = { kind: 'sent', view: queuedTaskItems([item({})])[0] };
  return {
    today: jest.fn(() => '2026-12-16'),
    list: jest.fn(async () => ({ kind: 'server', value: [] })),
    open: jest.fn(async () => ({ kind: 'server', value: detail() })),
    history: jest.fn(async () => ({ kind: 'server', value: [] })),
    blockers: jest.fn(async () => []),
    queued: jest.fn(async () => []),
    sendNow: jest.fn(async () => undefined),
    discard: jest.fn(async () => undefined),
    acknowledge: jest.fn(async () => sent),
    start: jest.fn(async () => sent),
    progress: jest.fn(async () => sent),
    checkpoint: jest.fn(async () => sent),
    submit: jest.fn(async () => sent),
    cannotPerform: jest.fn(async () => sent),
    rework: jest.fn(async () => sent),
    clearance: jest.fn(async () => null),
    markClearance: jest.fn(async () => ({ kind: 'done' })),
    evidence: jest.fn(async () => ({ drafts: [photoDraft], queued: [] })),
    serverFiles: jest.fn(async () => []),
    myPoints: jest.fn(async () => ({ kind: 'server', value: [] })),
    preview: jest.fn(async () => new Uint8Array([0xff, 0xd8, 0xff])),
    takePhoto: jest.fn(async () => ({ kind: 'added', item: { ...photoDraft, ref: 'r2' } })),
    pickDocument: jest.fn(async () => ({ kind: 'cancelled' })),
    saveSignature: jest.fn(async () => ({ kind: 'cancelled' })),
    removeEvidence: jest.fn(async () => undefined),
    acceptNotice: jest.fn(async () => 'acknowledged'),
    ...overrides,
  } as unknown as TasksController & Record<string, jest.Mock>;
}

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());
const tz = () => 'Asia/Karachi';

describe('task screens, part b (S1.70b; FR-HRM-MOB-91 to -93, TFA-29, -31, -35, -41, -43, MSEC-10, ONB-15)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);

    it(`${language}: TFA-31, MOB-93, MSEC-10: the submission shows the waiting photograph with "take again" and "remove", the signature and the name; the evidence screen holds the secure window`, async () => {
      const controller = fake();
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.submit')));
      expect(await screen.findByLabelText(t('tf.ev.photo_n', { n: 1 }))).toBeTruthy();
      expect(secureHolders()).toBeGreaterThan(0);
      await fireEvent.press(screen.getByLabelText(t('tf.ev.retake')));
      expect(controller.takePhoto).toHaveBeenCalledWith(ID, null);
      expect(controller.removeEvidence).toHaveBeenCalledWith(ID, 'r1'); // the retake replaced the first picture
      await fireEvent.changeText(screen.getByLabelText(t('tf.sig.recipient')), 'Ali Raza');
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(controller.submit).toHaveBeenCalledWith(expect.objectContaining({ id: ID }), { summary: '', workMinutes: null, recipientName: 'Ali Raza' }, []);
      expect(rendered()).not.toMatch(/"(tf|errors|fl)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
      await fireEvent.press(screen.getByLabelText(t('tf.back')));
    });

    it(`${language}: TFA-29: the signature pad opens from the submission, keeps nothing when empty, and says so`, async () => {
      const controller = fake();
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.submit')));
      await fireEvent.press(await screen.findByLabelText(t('tf.sig.collect')));
      expect(screen.getByLabelText(t('tf.sig.pad'))).toBeTruthy();
      expect(screen.getByText(t('tf.sig.note'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('tf.sig.keep')));
      expect(controller.saveSignature).toHaveBeenCalledWith(ID, []);
      expect(await screen.findByText(t('tf.sig.empty'))).toBeTruthy();
    });

    it(`${language}: TFA-35: a step that needs the notice shows it; accepting it says to do the step again`, async () => {
      const notice = { companyId: 'co', locationEnabled: true, acknowledged: false, accuracyThresholdM: null, notice: { versionNo: 2, language, title: 'Your position at work', body: 'Noted at the start only.' } };
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'acknowledged' }) })), start: jest.fn(async () => ({ kind: 'notice', notice })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.start')));
      expect(await screen.findByText('Noted at the start only.')).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('att.notice.accept')));
      expect(controller.acceptNotice).toHaveBeenCalledWith(notice);
      expect(await screen.findByText(t('tf.notice.accepted'))).toBeTruthy();
    });

    it(`${language}: TFA-41: outside a task that asks a reason the person explains and the step is sent again in place of the refused one; a "block" task says how to go on`, async () => {
      const refused = queuedTaskItems([item({ key: 'kr', state: 'rejected', reason: 'errors.hrm.task.location.reason_required', detail: { result: 'outside', distanceM: 140 } })])[0];
      const blocked = queuedTaskItems([item({ key: 'kb', state: 'rejected', reason: 'errors.hrm.task.location.outside', detail: { result: 'outside', distanceM: 300 } })])[0];
      const start = jest.fn().mockResolvedValueOnce({ kind: 'sent', view: refused }).mockResolvedValueOnce({ kind: 'sent', view: blocked });
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'acknowledged' }) })), start });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.start')));
      expect(await screen.findByText(t('tf.loc.reason_prompt', { distance: formatNumber(language, 140) }))).toBeTruthy();
      await fireEvent.changeText(screen.getByLabelText(t('tf.loc.reason')), 'The meter is behind the market');
      await fireEvent.press(screen.getByLabelText(t('tf.loc.send_reason')));
      expect(start).toHaveBeenLastCalledWith(expect.objectContaining({ id: ID }), { reason: 'The meter is behind the market', replaces: 'kr' });
      expect(await screen.findByText(new RegExp(t('tf.loc.blocked', { distance: formatNumber(language, 300) }).slice(0, 15)))).toBeTruthy();
    });

    it(`${language}: TFA-43, OFF-05: a step waiting on the phone says its position is not yet validated; an answered one shows the verdict in words, never a position`, async () => {
      const waiting = queuedTaskItems([item({ key: 'w', body: { location: { status: 'ok', latitude: 24.8612, longitude: 67.0101 } }, evidence: ['a', 'b'] })])[0];
      const answered = queuedTaskItems([item({ key: 'a', command: 'hrm.task.progress', path: `/api/hrm/tasks/${ID}/progress`, state: 'accepted', detail: { location: { result: 'mock_suspected', flagged: true, distanceM: null } } })])[0];
      await wrap(language, <TasksScreen controller={fake({ queued: jest.fn(async () => [waiting, answered]) })} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.loc.waiting'))).toBeTruthy();
      expect(screen.getByText(t('tf.queued.files', { count: 2 }))).toBeTruthy();
      expect(screen.getByText(t('tf.loc.mock_suspected'))).toBeTruthy();
      expect(screen.getByText(t('tf.loc.flagged'))).toBeTruthy();
      expect(rendered()).not.toContain('24.8612');
    });

    it(`${language}: MOB-92: the map shows the assigned circle, then on request the person's own points in words, holding the secure window; a site's outline is never drawn`, async () => {
      const points = [{ eventKind: 'start', capturedAt: '2026-12-16T05:00:00Z', syncedLater: true, result: 'inside', distanceM: 0, position: { latitude: 24.8601, longitude: 67.0101, accuracyM: 8 } },
        { eventKind: 'submission', capturedAt: '2026-12-16T06:00:00Z', syncedLater: false, result: 'location_unavailable', distanceM: null, position: null }];
      const controller = fake({ myPoints: jest.fn(async () => ({ kind: 'server', value: points })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.map.place', { radius: formatNumber(language, 100) }))).toBeTruthy();
      expect(controller.myPoints).not.toHaveBeenCalled();
      const before = secureHolders();
      await fireEvent.press(screen.getByLabelText(t('tf.map.show')));
      expect(controller.myPoints).toHaveBeenCalledWith(ID);
      const escape = (x: string) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
      expect(await screen.findByText(new RegExp(escape(t('tf.loc.inside'))))).toBeTruthy();
      expect(screen.getByText(new RegExp(escape(t('tf.map.no_position'))))).toBeTruthy();
      expect(screen.getByLabelText(t('tf.map.plot'))).toBeTruthy();
      expect(secureHolders()).toBeGreaterThan(before);
      await fireEvent.press(screen.getByLabelText(t('tf.back')));
    });

    it(`${language}: MOB-92: a task at a company site says its outline is not shown`, async () => {
      await wrap(language, <TasksScreen controller={fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ assignedLocation: { siteId: 's1' } }) })) })} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.map.site'))).toBeTruthy();
    });

    it(`${language}: ONB-15: a handover task offers its supporting files (owner hrm.checklist_items) while it is open`, async () => {
      const list = readClearance({ items: [{ id: 't2', kind: 'offboarding', title: { en: 'Return the laptop', ur: 'لیپ ٹاپ واپس کریں' }, status: 'pending', dueDate: '2026-12-20', mine: true, rowVersion: 2 }] });
      const proof = { list: jest.fn(async () => ({ kind: 'server', value: [] })), add: jest.fn(async () => ({ kind: 'added', name: 'laptop.jpg' })) } as unknown as ProofController & Record<string, jest.Mock>;
      await wrap(language, <TasksScreen controller={fake({ clearance: jest.fn(async () => list) })} proof={proof} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.tab.handover')));
      expect(await screen.findByText(t('fl.title'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('fl.take_photo')));
      expect(proof.add).toHaveBeenCalledWith('camera', 'hrm.checklist_items', 't2', true);
    });
  }
});
