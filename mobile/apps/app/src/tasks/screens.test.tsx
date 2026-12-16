import { fireEvent, render, screen } from '@testing-library/react-native';
import { queuedTaskItems, readClearance, readTaskDetail, readTaskHistory, readTaskPage } from '@erp/mobile-api-client';
import type { OutboxItem } from '@erp/mobile-api-client';
import { formatNumber, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import type { TasksController } from './controller';
import { TasksScreen } from './screens';

const ID = '0192a000-0000-7000-8000-000000000001';
const CP = '0192a000-0000-7000-8000-0000000000c1';
const CP2 = '0192a000-0000-7000-8000-0000000000c2';
const rows = readTaskPage({
  items: [
    { id: ID, taskNo: 'TSK-2026-0001', title: 'Visit the Lahore depot', priority: 'high', status: 'assigned', overdue: false, dueDate: '2026-12-15', rowVersion: 1 },
    { id: 'b', taskNo: 'TSK-2026-0002', title: 'Deliver the parcel', priority: 'normal', status: 'in_progress', overdue: true, dueDate: '2026-12-10', rowVersion: 1 },
    { id: 'c', taskNo: 'TSK-2026-0003', title: 'Fix the gate', priority: 'low', status: 'returned', overdue: false, dueDate: '2026-12-20', rowVersion: 1 },
  ],
}).items;
const detail = (extra: Record<string, unknown> = {}) => readTaskDetail({
  ...rows[0], type: { code: 'visit', name: { en: 'Site visit', ur: 'سائٹ کا دورہ' } }, description: 'Check the cold room.', instructions: 'Take the stairs.', deliverables: 'A signed log',
  checkpointsOrdered: true, checkpoints: [{ id: CP, sortOrder: 1, title: 'Open the door', required: true, evidenceKinds: ['photo'] }, { id: CP2, sortOrder: 2, title: 'Sign the log', required: false, evidenceKinds: [] }],
  evidenceRules: { photos: 0, documents: 0, signature: false, summaryRequired: true, workMinutesRequired: false }, locationEvents: ['start'], ...extra,
});

function queued(command: string, extra: Partial<OutboxItem> = {}) {
  return queuedTaskItems([{ key: 'k' + command, command, method: 'POST', path: `/api/hrm/tasks/${ID}/x`, body: {}, capturedAt: '2026-12-15T05:00:00Z', evidence: [], state: 'captured', attempts: 0, failures: 0, nextAttemptAt: null, reason: null,
    conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null, ...extra }])[0];
}

function fake(overrides: Partial<Record<keyof TasksController, unknown>> = {}): TasksController & Record<string, jest.Mock> {
  const sent = { kind: 'sent', view: { state: 'waiting' } };
  return {
    today: jest.fn(() => '2026-12-15'),
    list: jest.fn(async () => ({ kind: 'server', value: rows })),
    open: jest.fn(async () => ({ kind: 'server', value: detail() })),
    history: jest.fn(async () => ({ kind: 'server', value: readTaskHistory({ items: [{ id: 'h1', kind: 'status', capturedAt: '2026-12-15T03:00:00Z', toStatus: 'assigned', fromPhone: false }] }) })),
    blockers: jest.fn(async () => [{ code: 'access_denied', label: { en: 'No access to the site', ur: 'سائٹ تک رسائی نہیں' } }]),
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
    evidence: jest.fn(async () => ({ drafts: [], queued: [] })),
    serverFiles: jest.fn(async () => []),
    myPoints: jest.fn(async () => ({ kind: 'server', value: [] })),
    preview: jest.fn(async () => null),
    takePhoto: jest.fn(async () => ({ kind: 'cancelled' })),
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

describe('task screens (S1.70a; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, MOB-90, OFF-01, OFF-05, OFF-07, MUX-05, MUX-08, ONB-15)', () => {
  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);

    it(`${language}: TFA-25: the list shows each task with its number, due day, status word and badges; the filters narrow it; layout follows the language`, async () => {
      await wrap(language, <TasksScreen controller={fake()} timeZone={tz} />);
      expect(await screen.findByText('Visit the Lahore depot')).toBeTruthy();
      expect(screen.getAllByText(new RegExp(t('tf.chip.assigned'))).length).toBeGreaterThan(0);
      expect(screen.getAllByText(new RegExp(t('tf.badge.due_today'))).length).toBeGreaterThan(0);
      expect(screen.getAllByText(new RegExp(t('tf.chip.overdue'))).length).toBeGreaterThan(0);
      expect(screen.getAllByText(new RegExp(t('tf.chip.returned'))).length).toBeGreaterThan(0);
      await fireEvent.press(screen.getByRole('tab', { name: t('tf.filter.overdue') }));
      expect(screen.queryByText('Visit the Lahore depot')).toBeNull();
      expect(screen.getByText('Deliver the parcel')).toBeTruthy();
      await fireEvent.press(screen.getByRole('tab', { name: t('tf.filter.all') }));
      await fireEvent.changeText(screen.getByLabelText(t('tf.list.search')), 'gate');
      expect(screen.getByText('Fix the gate')).toBeTruthy();
      expect(screen.queryByText('Deliver the parcel')).toBeNull();
      expect(rendered()).not.toMatch(/"(tf|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });

    it(`${language}: OFF-01: with no connection the phone's copy is shown and labelled; with no copy the person is told a connection is needed`, async () => {
      await wrap(language, <TasksScreen controller={fake({ list: jest.fn(async () => ({ kind: 'cache', value: rows, at: '2026-12-15T02:00:00Z' })) })} timeZone={tz} />);
      expect(await screen.findByText(new RegExp(t('tf.list.copy_note', { time: '' }).slice(0, 12)))).toBeTruthy();
      expect(screen.getByText('Fix the gate')).toBeTruthy();
    });

    it(`${language}: OFF-01: no connection and no copy says it needs one, with a way to try again`, async () => {
      await wrap(language, <TasksScreen controller={fake({ list: jest.fn(async () => ({ kind: 'offline' })) })} timeZone={tz} />);
      expect(await screen.findByText(t('tf.needs_connection'))).toBeTruthy();
      expect(screen.getByLabelText(t('tf.retry'))).toBeTruthy();
    });

    it(`${language}: TFA-25: the calendar groups the tasks by their due day`, async () => {
      await wrap(language, <TasksScreen controller={fake()} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.tab.calendar')));
      expect(await screen.findByLabelText(t('tf.cal.next'))).toBeTruthy();
      expect(screen.getByText('Fix the gate')).toBeTruthy();
      expect(screen.getByText('Visit the Lahore depot')).toBeTruthy();
    });

    it(`${language}: MOB-90, TFA-26: one task shows its instructions, checkpoints in order with required marks, and what it asks of a submission; and the events that note the position`, async () => {
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ evidenceRules: { photos: 2, documents: 0, signature: true, summaryRequired: true, workMinutesRequired: false } }) })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText('Take the stairs.')).toBeTruthy();
      expect(screen.getByText(t('tf.detail.deliverables', { text: 'A signed log' }))).toBeTruthy();
      expect(screen.getByText(`${formatNumber(language, 1)}. Open the door`)).toBeTruthy();
      expect(screen.getByText(t('tf.cp.ordered'))).toBeTruthy();
      expect(screen.getByText(t('tf.req.photos', { count: formatNumber(language, 2) }))).toBeTruthy();
      expect(screen.getByText(new RegExp(t('tf.req.location', { events: '' }).slice(0, 20)))).toBeTruthy();
      expect(controller.open).toHaveBeenCalledWith(ID);
      expect(rendered()).not.toMatch(/"(tf|errors)\.[a-z_.]+"/);
    });

    it(`${language}: TFA-27: an assigned task offers accept; accepting is captured and the screen says so; start follows on the status it will have`, async () => {
      const controller = fake();
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.acknowledge')));
      expect(controller.acknowledge).toHaveBeenCalledWith(ID);
      expect(await screen.findByText(t('tf.sent.queued'))).toBeTruthy();
      expect(screen.queryByLabelText(t('tf.act.start'))).toBeNull();
    });

    it(`${language}: OFF-05: a waiting acknowledge shows as "waiting to send" and the task offers start at once`, async () => {
      const controller = fake({ queued: jest.fn(async () => [queued('hrm.task.acknowledge')]) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(await screen.findByLabelText(t('tf.act.start'))).toBeTruthy();
      expect(screen.getAllByText(new RegExp(t('tf.queued.waiting'))).length).toBeGreaterThan(0);
      expect(screen.getByLabelText(t('tf.queued.send_now'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('tf.queued.send_now')));
      expect(controller.sendNow).toHaveBeenCalled();
    });

    it(`${language}: TFA-28, TFA-30: a started task takes progress and checkpoints; an empty progress is refused on the phone in words; the next checkpoint only (they are ordered)`, async () => {
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'in_progress' }) })), progress: jest.fn().mockResolvedValueOnce({ kind: 'gaps', gaps: ['nothing'] }).mockResolvedValueOnce({ kind: 'sent', view: { state: 'accepted' } }) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.progress')));
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(await screen.findByText(t('tf.progress.nothing'))).toBeTruthy();
      await fireEvent.changeText(screen.getByLabelText(t('tf.progress.comment')), 'half done');
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(controller.progress).toHaveBeenLastCalledWith(expect.objectContaining({ id: ID }), { comment: 'half done', workMinutes: null });
      expect(await screen.findByText(t('tf.sent.accepted'))).toBeTruthy();
      expect(screen.getAllByLabelText(t('tf.cp.complete'))).toHaveLength(1); // only the first of the ordered checkpoints
    });

    it(`${language}: TFA-30: completing a checkpoint sends its note`, async () => {
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'in_progress' }) })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.cp.complete')));
      await fireEvent.changeText(screen.getByLabelText(t('tf.cp.note')), 'ok');
      await fireEvent.press(screen.getAllByRole('button', { name: t('tf.cp.complete') })[1] as never);
      expect(controller.checkpoint).toHaveBeenCalledWith(expect.objectContaining({ id: ID }), CP, 'ok');
    });

    it(`${language}: TFA-19: submitting says what is missing, in plain words, before anything is sent`, async () => {
      const controller = fake({
        open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'in_progress' }) })),
        submit: jest.fn(async () => ({ kind: 'gaps', gaps: ['checkpoints', 'summary', 'photos'] })),
      });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.submit')));
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(await screen.findByText(t('tf.gap.checkpoints'))).toBeTruthy();
      expect(screen.getByText(t('tf.gap.summary'))).toBeTruthy();
      expect(screen.getByText(t('tf.gap.photos', { count: formatNumber(language, 0) }))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(tf|errors)\.[a-z_.]+"/);
    });

    it(`${language}: TFA-36: "cannot be performed" lists the company's reasons in the person's language and needs one and an explanation`, async () => {
      const controller = fake({ cannotPerform: jest.fn().mockResolvedValueOnce({ kind: 'gaps', gaps: ['blocker', 'comment'] }).mockResolvedValueOnce({ kind: 'sent', view: { state: 'waiting' } }) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.act.cannot')));
      const reason = language === 'ur' ? 'سائٹ تک رسائی نہیں' : 'No access to the site';
      expect(await screen.findByLabelText(reason)).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(await screen.findByText(t('tf.cannot.reason_missing'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(reason));
      await fireEvent.changeText(screen.getByLabelText(t('tf.cannot.comment')), 'Gate locked');
      await fireEvent.press(screen.getByLabelText(t('tf.act.send')));
      expect(controller.cannotPerform).toHaveBeenLastCalledWith(ID, 'access_denied', 'Gate locked');
    });

    it(`${language}: TFA-32: a returned task offers only the answer to the rework request`, async () => {
      const controller = fake({ open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'returned' }) })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.detail.returned'))).toBeTruthy();
      expect(screen.queryByLabelText(t('tf.act.submit'))).toBeNull();
      await fireEvent.press(screen.getByLabelText(t('tf.act.rework')));
      await fireEvent.changeText(screen.getByLabelText(t('tf.rework.comment')), 'fixed');
      await fireEvent.press(screen.getAllByRole('button', { name: t('tf.act.rework') })[1] as never);
      expect(controller.rework).toHaveBeenCalledWith(ID, 'fixed');
    });

    it(`${language}: OFF-07: a task cancelled while the person was offline shows its current state, says the note was kept, and lets the person keep the company's version`, async () => {
      const changed = queued('hrm.task.progress', { state: 'rejected', reason: 'errors.hrm.task.changed', body: { comment: 'nearly done' }, detail: { status: 'closed', closureReason: 'cancelled', keptAsComment: true } });
      const controller = fake({ queued: jest.fn(async () => [changed]), open: jest.fn(async () => ({ kind: 'server', value: detail({ status: 'closed', closureReason: 'cancelled' }) })) });
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.changed.title'))).toBeTruthy();
      expect(screen.getByText(t('tf.changed.status', { status: t('tf.chip.closed') }))).toBeTruthy();
      expect(screen.getByText(t('tf.changed.kept', { text: 'nearly done' }))).toBeTruthy();
      expect(screen.getByText(t('tf.closure.cancelled'))).toBeTruthy();
      expect(screen.queryByLabelText(t('tf.act.submit'))).toBeNull(); // a closed task offers nothing
      await fireEvent.press(screen.getByLabelText(t('tf.queued.keep_server')));
      expect(controller.discard).toHaveBeenCalledWith('khrm.task.progress');
      expect(rendered()).not.toMatch(/"(tf|errors)\.[a-z_.]+"/);
    });

    it(`${language}: MUX-08: a refused action shows the server's reason in plain words, never a code`, async () => {
      const refused = queued('hrm.task.submit', { state: 'rejected', reason: 'errors.hrm.task.submission_incomplete' });
      await wrap(language, <TasksScreen controller={fake({ queued: jest.fn(async () => [refused]) })} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.reason.submission_incomplete'))).toBeTruthy();
      expect(rendered()).not.toMatch(/errors\.hrm/);
    });

    it(`${language}: TFA-33: the history is loaded on request and needs a connection`, async () => {
      const controller = fake();
      await wrap(language, <TasksScreen controller={controller} taskId={ID} timeZone={tz} />);
      expect(controller.history).not.toHaveBeenCalled();
      await fireEvent.press(await screen.findByLabelText(t('tf.history.show')));
      expect(await screen.findByText(t('tf.history.status', { status: t('tf.chip.assigned') }))).toBeTruthy();
      expect(controller.history).toHaveBeenCalledWith(ID);
    });

    it(`${language}: OFF-01: an unopened task without a connection and without a copy says so`, async () => {
      await wrap(language, <TasksScreen controller={fake({ open: jest.fn(async () => ({ kind: 'error', code: 'errors.http.404' })) })} taskId={ID} timeZone={tz} />);
      expect(await screen.findByText(t('tf.reason.not_found'))).toBeTruthy();
    });

    it(`${language}: ONB-15: without offboarding tasks there is no handover tab`, async () => {
      await wrap(language, <TasksScreen controller={fake()} timeZone={tz} />);
      await screen.findByText('Visit the Lahore depot');
      expect(screen.queryByLabelText(t('tf.tab.handover'))).toBeNull();
    });

    it(`${language}: ONB-15: with offboarding tasks the handover tab shows them and a task is marked done with a note`, async () => {
      const list = readClearance({ items: [{ id: 't2', kind: 'offboarding', title: { en: 'Return the laptop', ur: 'لیپ ٹاپ واپس کریں' }, status: 'pending', dueDate: '2026-12-20', mine: true, isClearance: true, rowVersion: 2 }] });
      const controller = fake({ clearance: jest.fn(async () => list) });
      await wrap(language, <TasksScreen controller={controller} timeZone={tz} />);
      await fireEvent.press(await screen.findByLabelText(t('tf.tab.handover')));
      expect(await screen.findByText(language === 'ur' ? 'لیپ ٹاپ واپس کریں' : 'Return the laptop')).toBeTruthy();
      await fireEvent.changeText(screen.getByLabelText(t('tf.hand.note')), 'left at HR');
      await fireEvent.press(screen.getByRole('button', { name: t('tf.hand.done') }));
      expect(controller.markClearance).toHaveBeenCalledWith(expect.objectContaining({ id: 't2' }), 'left at HR');
    });
  }
});
