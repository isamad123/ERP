// The field task screens of the app (slice S1.70a Build items 1 to 5; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, -44, MOB-90, OFF-01, OFF-05, OFF-07, MUX-05, MUX-08, ONB-15). They show what the
// controller and the server say: the person's tasks with a status chip and badges, a calendar of due days, one task with its instructions, checkpoints and history, the actions still open, what
// waits on this phone and what changed while the person was away, and the handover and clearance tasks of a leaver. All text from the catalogues (English and Urdu), logical layout only,
// status as text plus a mark (never colour alone), large touch targets. A refusal is shown in plain words, never as a code. S1.70b adds the evidence of each form, the signature, the location
// notice and verdicts and the task map (`evidence.tsx`), and the evidence of a handover task.
import { useCallback, useEffect, useState } from 'react';
import { Pressable, StyleSheet, Text, TextInput, View } from 'react-native';
import { actionsFor, dueCalendar, expectedStatus, filterRows, shiftMonth, taskBadges, taskChip, taskReasonCode } from '@erp/mobile-api-client';
import { CHECKLIST_OWNER_TYPE } from '@erp/mobile-api-client';
import type { Blocker, ClearanceList, ClearanceTask, NoticeView, QueuedView, TaskDetail, TaskHistoryEntry, TaskRow } from '@erp/mobile-api-client';
import { formatDateTime, formatDay, formatMonth, formatNumber, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, Row, colours, touchTarget, useLook } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { Loaded, SendOutcome, TasksController } from './controller';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';
import { EvidenceCard, NoticeCard, RecipientName, TaskMap, locationWords, noFixWords } from './evidence';

export interface TasksScreenProps {
  controller: TasksController;
  /** The supporting-files block for the evidence of a handover or clearance task (S1.70b; null: none offered). */
  proof?: ProofController | null;
  /** A task opened from a link (`/tasks/<id>`, `erpmobile://tasks/<id>`): its page is shown first. */
  taskId?: string | null;
  timeZone: () => string;
}

type View_ = { kind: 'tabs' } | { kind: 'task'; id: string };
type Tab = 'mine' | 'calendar' | 'handover';

/** A text by a key built at run time (a server code or a status word), or the fallback when the catalogue has none: the raw code is never shown. */
export function textOf(t: Translate, key: string, fallback: MessageKey, values?: Record<string, string | number>): string {
  return hasMessage(key) ? t(key, values) : t(fallback, values);
}

const reasonText = (t: Translate, code: string | null) => textOf(t, `tf.reason.${taskReasonCode(code)}`, 'tf.reason.generic');
const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;

function useInput() {
  const { themeName } = useLook();
  const c = colours(themeName);
  return [styles.input, { borderColor: c.colorBorder, color: c.colorText }];
}

function useLoaded<T>(load: () => Promise<T>, deps: readonly unknown[]): { state: T | null; reload: () => void } {
  const [state, setState] = useState<T | null>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    void load().then((v) => { if (live) setState(v); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [...deps, tick]);
  return { state, reload: () => setTick((n) => n + 1) };
}

export function TasksScreen({ controller, proof = null, taskId = null, timeZone }: TasksScreenProps) {
  const [view, setView] = useState<View_>(taskId ? { kind: 'task', id: taskId } : { kind: 'tabs' });
  if (view.kind === 'task') return <TaskScreen controller={controller} id={view.id} timeZone={timeZone} onBack={() => setView({ kind: 'tabs' })} />;
  return <Tabs controller={controller} proof={proof} timeZone={timeZone} onOpen={(id) => setView({ kind: 'task', id })} />;
}

function Tabs({ controller, proof, timeZone, onOpen }: { controller: TasksController; proof: ProofController | null; timeZone: () => string; onOpen: (id: string) => void }) {
  const { t } = useLook();
  const [tab, setTab] = useState<Tab>('mine');
  const { state: clearance, reload: reloadClearance } = useLoaded(() => controller.clearance(), [controller]);
  const tabs: [Tab, MessageKey][] = [['mine', 'tf.tab.mine'], ['calendar', 'tf.tab.calendar'], ...(clearance ? ([['handover', 'tf.tab.handover']] as [Tab, MessageKey][]) : [])];
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([code, label]) => <Button key={code} label={t(label)} role="tab" secondary={tab !== code} selected={tab === code} onPress={() => setTab(code)} />)}
      </View>
      {tab === 'handover' && clearance ? <HandoverTab controller={controller} proof={proof} list={clearance} onChanged={reloadClearance} />
        : <ListTab controller={controller} timeZone={timeZone} calendar={tab === 'calendar'} onOpen={onOpen} />}
    </View>
  );
}

function LoadNote({ state, onRetry }: { state: Loaded<unknown> | null; onRetry: () => void }) {
  const { t } = useLook();
  if (state === null) return <Body muted>{t('tf.loading')}</Body>;
  if (state.kind === 'offline') {
    return (
      <Card title={t('tf.tab.mine')}>
        <Body muted>{t('tf.needs_connection')}</Body>
        <Button label={t('tf.retry')} secondary onPress={onRetry} />
      </Card>
    );
  }
  if (state.kind === 'error') return <Body>{reasonText(t, state.code)}</Body>;
  return null;
}

// ------------------------------------------------------------------ the list and the calendar (item 1)
type Filter = 'all' | 'new' | 'due_today' | 'overdue' | 'returned';

function ListTab({ controller, timeZone, calendar, onOpen }: { controller: TasksController; timeZone: () => string; calendar: boolean; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [filter, setFilter] = useState<Filter>('all');
  const [search, setSearch] = useState('');
  const [month, setMonth] = useState(controller.today().slice(0, 7));
  const { state, reload } = useLoaded(async () => ({ list: await controller.list(), queued: await controller.queued() }), [controller]);
  if (!state || state.list.kind === 'offline' || state.list.kind === 'error') return <LoadNote state={state?.list ?? null} onRetry={reload} />;
  const today = controller.today();
  const all = state.list.value;
  const shown = filterRows(all, { search }).filter((r) => {
    if (filter === 'all') return true;
    if (filter === 'returned') return r.status === 'returned';
    return taskBadges(r, today).includes(filter);
  });
  const waiting = state.queued.filter((q) => q.state === 'waiting' || q.state === 'sending');
  const filters: Filter[] = ['all', 'new', 'due_today', 'overdue', 'returned'];
  return (
    <View style={styles.gap}>
      {state.list.kind === 'cache' ? <Body muted>{t('tf.list.copy_note', { time: formatDateTime(language, new Date(state.list.at), timeZone()) })}</Body> : null}
      {waiting.length > 0 ? <Body>{t('tf.list.waiting', { count: formatNumber(language, waiting.length) })}</Body> : null}
      <TextInput accessibilityLabel={t('tf.list.search')} placeholder={t('tf.list.search')} value={search} onChangeText={setSearch} maxLength={100} style={inputStyle} />
      <View style={styles.row}>
        {filters.map((f) => <Button key={f} label={t(`tf.filter.${f}` as MessageKey)} role="tab" secondary={filter !== f} selected={filter === f} onPress={() => setFilter(f)} />)}
      </View>
      <Button label={t('tf.list.refresh')} secondary onPress={reload} />
      {calendar ? (
        <CalendarView rows={shown} month={month} today={today} onMonth={setMonth} onOpen={onOpen} queued={state.queued} />
      ) : shown.length === 0 ? (
        <Body muted>{t(all.length === 0 ? 'tf.list.empty' : 'tf.list.empty_filtered')}</Body>
      ) : shown.map((r) => <TaskCard key={r.id} row={r} today={today} queued={state.queued.filter((q) => q.taskId === r.id)} onOpen={() => onOpen(r.id)} />)}
    </View>
  );
}

function CalendarView({ rows, month, today, onMonth, onOpen, queued }: { rows: TaskRow[]; month: string; today: string; onMonth: (m: string) => void; onOpen: (id: string) => void; queued: QueuedView[] }) {
  const { t, language } = useLook();
  const days = dueCalendar(rows, month);
  return (
    <View style={styles.gap}>
      <Row>
        <Button label={t('tf.cal.previous')} secondary onPress={() => onMonth(shiftMonth(month, -1))} />
        <Text accessibilityRole="header" style={styles.big}>{formatMonth(language, month)}</Text>
        <Button label={t('tf.cal.next')} secondary onPress={() => onMonth(shiftMonth(month, 1))} />
      </Row>
      {days.size === 0 ? <Body muted>{t('tf.cal.empty')}</Body> : [...days.entries()].map(([day, items]) => (
        <Card key={day} title={formatDay(language, day, true)}>
          {items.map((r) => <TaskCard key={r.id} row={r} today={today} queued={queued.filter((q) => q.taskId === r.id)} onOpen={() => onOpen(r.id)} />)}
        </Card>
      ))}
    </View>
  );
}

function StatusChip({ status, overdue }: { status: string; overdue: boolean }) {
  const { t } = useLook();
  const chip = taskChip(status, overdue);
  return <Chip label={textOf(t, `tf.chip.${chip.code}`, 'tf.chip.other')} tone={chip.tone} />;
}

function TaskCard({ row, today, queued, onOpen }: { row: TaskRow; today: string; queued: QueuedView[]; onOpen: () => void }) {
  const { t, language } = useLook();
  const status = expectedStatus(row.status, queued);
  const badges = taskBadges({ ...row, status }, today);
  const waiting = queued.some((q) => q.state === 'waiting' || q.state === 'sending');
  const label = [row.taskNo, row.title, row.dueDate ? t('tf.due', { date: formatDay(language, row.dueDate) }) : t('tf.due.none')].join('. ');
  return (
    <Pressable accessibilityRole="button" accessibilityLabel={label} onPress={onOpen} style={styles.open}>
      <Body>{row.title}</Body>
      <Body muted>{`${row.taskNo} · ${textOf(t, `tf.priority.${row.priority}`, 'tf.priority.normal')}`}</Body>
      <Body muted>{row.dueDate ? t('tf.due', { date: formatDay(language, row.dueDate) }) : t('tf.due.none')}</Body>
      <View style={styles.row}>
        <StatusChip status={status} overdue={row.overdue} />
        {badges.map((b) => <Chip key={b} label={t(`tf.badge.${b}` as MessageKey)} tone={b === 'overdue' ? 'bad' : 'info'} />)}
        {waiting ? <Chip label={t('tf.queued.waiting')} tone="wait" /> : null}
        {row.reassignFlagged ? <Chip label={t('tf.badge.reassign')} tone="info" /> : null}
      </View>
    </Pressable>
  );
}

// ------------------------------------------------------------------ one task (items 2 to 5)
type Panel = null | { kind: 'progress' } | { kind: 'submit' } | { kind: 'cannot' } | { kind: 'rework' } | { kind: 'checkpoint'; id: string };

function TaskScreen({ controller, id, timeZone, onBack }: { controller: TasksController; id: string; timeZone: () => string; onBack: () => void }) {
  const { t, language } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [panel, setPanel] = useState<Panel>(null);
  const [notice, setNotice] = useState<NoticeView | null>(null);
  // A step refused because the person is outside the task's area and the type asks a reason (TFA-41, R-1438): the same step again with the reason, replacing the refused capture.
  const [explain, setExplain] = useState<{ key: string; distance: number | null; again: (reason: string, replaces: string) => Promise<SendOutcome> } | null>(null);
  const { state, reload } = useLoaded(async () => ({ task: await controller.open(id), queued: await controller.queued(id) }), [controller, id]);
  const refresh = useCallback(() => { setPanel(null); reload(); }, [reload]);
  if (!state || state.task.kind === 'offline' || state.task.kind === 'error') {
    return (
      <View style={styles.gap}>
        <LoadNote state={state?.task ?? null} onRetry={reload} />
        <Button label={t('tf.back')} secondary onPress={onBack} />
      </View>
    );
  }
  const task = state.task.value;
  const queued = state.queued;
  const status = expectedStatus(task.status, queued);
  const actions = actionsFor(status);
  const done = (outcome: SendOutcome, ok: MessageKey, again?: (reason: string, replaces: string) => Promise<SendOutcome>) => {
    if (outcome.kind === 'sent') {
      const v = outcome.view;
      const lines = [t(v && v.state === 'accepted' ? 'tf.sent.accepted' : v && (v.state === 'refused' || v.state === 'changed') ? 'tf.sent.refused' : ok)];
      if (v?.state === 'refused' && v.reason === 'errors.hrm.task.location.outside') {
        lines.push(t('tf.loc.blocked', { distance: formatNumber(language, Math.round(v.location?.distanceM ?? 0)) }));
      } else if (v?.state === 'refused' && v.reason === 'errors.hrm.task.location.reason_required' && again) {
        setExplain({ key: v.key, distance: v.location?.distanceM ?? null, again });
      } else if (v) {
        lines.push(...locationWords(t, language, v.location));
      }
      const why = noFixWords(t, outcome.noFix);
      if (why) lines.push(why);
      setMessage(lines.join(' '));
      refresh();
    } else if (outcome.kind === 'notice') {
      setNotice(outcome.notice);
      setPanel(null);
    } else if (outcome.kind === 'busy') setMessage(t('tf.sent.busy'));
    else if (outcome.kind === 'unavailable') setMessage(t('tf.sent.unavailable'));
  };
  const cachedAt = state.task.kind === 'cache' ? state.task.at : null;
  return (
    <View style={styles.gap}>
      <Card title={task.title} label={`${task.taskNo}. ${task.title}`}>
        <Body muted>{`${task.taskNo} · ${nameOf(task.type.name, language, task.type.code)}`}</Body>
        <View style={styles.row}>
          <StatusChip status={status} overdue={task.overdue} />
          {status !== task.status ? <Chip label={t('tf.queued.waiting')} tone="wait" /> : null}
        </View>
        <Body>{task.dueDate ? t('tf.due', { date: formatDay(language, task.dueDate, true) }) : t('tf.due.none')}</Body>
        <Body muted>{textOf(t, `tf.priority.${task.priority}`, 'tf.priority.normal')}</Body>
        {task.expectedMinutes !== null ? <Body muted>{t('tf.detail.expected', { minutes: formatNumber(language, task.expectedMinutes) })}</Body> : null}
        {task.status === 'on_hold' ? <Body>{t('tf.detail.on_hold')}</Body> : null}
        {task.blockedReason && task.status !== 'on_hold' && actionsFor(task.status).length > 0 ? <Body>{t('tf.detail.cannot_reported')}</Body> : null}
        {task.status === 'returned' ? <Body>{t('tf.detail.returned')}</Body> : null}
        {task.closureReason ? <Body muted>{textOf(t, `tf.closure.${task.closureReason}`, 'tf.closure.other')}</Body> : null}
        {cachedAt ? <Body muted>{t('tf.detail.copy_note', { time: formatDateTime(language, new Date(cachedAt), timeZone()) })}</Body> : null}
      </Card>
      <QueuedList controller={controller} queued={queued} onChanged={refresh} timeZone={timeZone} />
      {task.description || task.instructions || task.deliverables ? (
        <Card title={t('tf.detail.instructions')}>
          {task.description ? <Body>{task.description}</Body> : null}
          {task.instructions ? <Body>{task.instructions}</Body> : null}
          {task.deliverables ? <Body muted>{t('tf.detail.deliverables', { text: task.deliverables })}</Body> : null}
        </Card>
      ) : null}
      <CheckpointList task={task} queued={queued} canComplete={actions.includes('checkpoint')} onComplete={(cid) => setPanel({ kind: 'checkpoint', id: cid })} />
      <Requirements task={task} />
      {notice ? <NoticeCard controller={controller} notice={notice} onDone={(accepted) => { setNotice(null); setMessage(accepted ? t('tf.notice.accepted') : null); }} /> : null}
      {explain ? <ExplainPanel distance={explain.distance} onCancel={() => setExplain(null)} onSend={(reason) => void explain.again(reason, explain.key).then((o) => { setExplain(null); done(o, 'tf.sent.queued'); })} /> : null}
      {message ? <View accessibilityLiveRegion="polite"><Body>{message}</Body></View> : null}
      <Row>
        {actions.includes('acknowledge') ? <Button label={t('tf.act.acknowledge')} onPress={() => void controller.acknowledge(id).then((o) => done(o, 'tf.sent.queued'))} /> : null}
        {actions.includes('start') ? <Button label={t('tf.act.start')} onPress={() => void controller.start(task).then((o) => done(o, 'tf.sent.queued', (reason, replaces) => controller.start(task, { reason, replaces })))} /> : null}
        {actions.includes('progress') ? <Button label={t('tf.act.progress')} secondary onPress={() => setPanel({ kind: 'progress' })} /> : null}
        {actions.includes('submit') ? <Button label={t('tf.act.submit')} onPress={() => setPanel({ kind: 'submit' })} /> : null}
        {actions.includes('rework') ? <Button label={t('tf.act.rework')} onPress={() => setPanel({ kind: 'rework' })} /> : null}
        {actions.includes('cannot_perform') ? <Button label={t('tf.act.cannot')} secondary danger onPress={() => setPanel({ kind: 'cannot' })} /> : null}
      </Row>
      {panel?.kind === 'progress' ? <ProgressPanel controller={controller} task={task} onSent={done} onCancel={() => setPanel(null)} /> : null}
      {panel?.kind === 'checkpoint' ? <CheckpointPanel controller={controller} task={task} checkpointId={panel.id} onSent={done} onCancel={() => setPanel(null)} /> : null}
      {panel?.kind === 'submit' ? <SubmitPanel controller={controller} task={task} queued={queued} onSent={done} onCancel={() => setPanel(null)} /> : null}
      {panel?.kind === 'cannot' ? <CannotPanel controller={controller} id={id} onSent={(o) => done(o, 'tf.sent.queued')} onCancel={() => setPanel(null)} /> : null}
      {panel?.kind === 'rework' ? <ReworkPanel controller={controller} id={id} onSent={(o) => done(o, 'tf.sent.queued')} onCancel={() => setPanel(null)} /> : null}
      {task.locationEvents.length > 0 || task.assignedLocation ? <TaskMap controller={controller} task={task} timeZone={timeZone} /> : null}
      <HistoryCard controller={controller} id={id} timeZone={timeZone} />
      <Row>
        <Button label={t('tf.list.refresh')} secondary onPress={reload} />
        <Button label={t('tf.back')} secondary onPress={onBack} />
      </Row>
    </View>
  );
}

function CheckpointList({ task, queued, canComplete, onComplete }: { task: TaskDetail; queued: QueuedView[]; canComplete: boolean; onComplete: (id: string) => void }) {
  const { t, language } = useLook();
  if (task.checkpoints.length === 0) return null;
  const waiting = (cid: string) => queued.some((q) => q.checkpointId === cid && (q.state === 'waiting' || q.state === 'sending'));
  return (
    <Card title={t('tf.cp.title')}>
      {task.checkpointsOrdered ? <Body muted>{t('tf.cp.ordered')}</Body> : null}
      {task.checkpoints.map((c, index) => {
        const done = c.completedAt !== null;
        const queuedDone = waiting(c.id);
        const first = task.checkpoints.find((x) => x.completedAt === null && !waiting(x.id));
        const mayTap = canComplete && !done && !queuedDone && (!task.checkpointsOrdered || first?.id === c.id);
        const state = done ? t('tf.cp.done', { time: formatDateTime(language, new Date(c.completedAt as string), 'UTC') }) : queuedDone ? t('tf.cp.waiting') : c.required ? t('tf.cp.required') : t('tf.cp.optional');
        return (
          <View key={c.id} accessible accessibilityLabel={`${formatNumber(language, index + 1)}. ${c.title}. ${state}`} style={styles.listRow}>
            <Body>{`${formatNumber(language, index + 1)}. ${c.title}`}</Body>
            <View style={styles.row}>
              <Chip label={state} tone={done ? 'ok' : queuedDone ? 'wait' : 'info'} />
              {c.evidenceKinds.length > 0 ? <Body muted>{c.evidenceKinds.map((k) => textOf(t, `tf.evidence.${k}`, 'tf.evidence.other')).join(', ')}</Body> : null}
            </View>
            {c.note ? <Body muted>{c.note}</Body> : null}
            {mayTap ? <Button label={t('tf.cp.complete')} secondary onPress={() => onComplete(c.id)} /> : null}
          </View>
        );
      })}
    </Card>
  );
}

/** What the task asks of a submission, and the events at which it notes the person's position (TFA-35: said before it happens). */
function Requirements({ task }: { task: TaskDetail }) {
  const { t, language } = useLook();
  const r = task.evidenceRules;
  const lines: string[] = [];
  if (r.photos > 0) lines.push(t('tf.req.photos', { count: formatNumber(language, r.photos) }));
  if (r.documents > 0) lines.push(t('tf.req.documents', { count: formatNumber(language, r.documents) }));
  if (r.signature) lines.push(t('tf.req.signature'));
  if (r.summaryRequired) lines.push(t('tf.req.summary'));
  if (r.workMinutesRequired) lines.push(t('tf.req.minutes'));
  if (lines.length === 0 && task.locationEvents.length === 0) return null;
  return (
    <Card title={t('tf.req.title')}>
      {lines.map((l) => <Body key={l}>{l}</Body>)}
      {task.locationEvents.length > 0 ? <Body muted>{t('tf.req.location', { events: task.locationEvents.map((e) => textOf(t, `tf.event.${e}`, 'tf.event.other')).join(', ') })}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ what waits on this phone, and what changed while away (OFF-05, OFF-07)
function QueuedList({ controller, queued, onChanged, timeZone }: { controller: TasksController; queued: QueuedView[]; onChanged: () => void; timeZone: () => string }) {
  const { t, language } = useLook();
  const shown = queued.filter((q) => q.state !== 'accepted' || q.location?.state === 'checked'); // an accepted step stays listed while it carries the server's location verdict
  if (shown.length === 0) return null;
  return (
    <Card title={t('tf.queued.title')}>
      {shown.map((q) => {
        const what = textOf(t, `tf.queued.command.${q.command.replace('hrm.task.', '')}`, 'tf.queued.command.other');
        const when = formatDateTime(language, new Date(q.capturedAt), timeZone());
        return (
          <View key={q.key} accessible accessibilityLabel={`${what}. ${t(`tf.queued.${q.state}` as MessageKey)}`} style={styles.listRow}>
            <Body>{what}</Body>
            <Body muted>{when}</Body>
            <Chip label={t(`tf.queued.${q.state}` as MessageKey)} tone={q.tone} />
            {q.failing ? <Body>{t('tf.queued.failing')}</Body> : null}
            {q.state === 'changed' && q.changed ? (
              <View style={styles.gap}>
                <Body>{t('tf.changed.title')}</Body>
                {q.changed.status ? <Body>{t('tf.changed.status', { status: textOf(t, `tf.chip.${taskChip(q.changed.status, false).code}`, 'tf.chip.other') })}</Body> : null}
                {q.text ? <Body muted>{t(q.changed.keptAsComment ? 'tf.changed.kept' : 'tf.changed.not_kept', { text: q.text })}</Body> : null}
              </View>
            ) : null}
            {q.state === 'refused' ? <Body>{reasonText(t, q.reason)}</Body> : null}
            {locationWords(t, language, q.location).map((line) => <Body key={line} muted>{line}</Body>)}
            {q.evidence > 0 ? <Body muted>{t('tf.queued.files', { count: q.evidence })}</Body> : null}
            {q.state === 'waiting' || q.state === 'sending' ? <Button label={t('tf.queued.send_now')} secondary onPress={() => void controller.sendNow().then(onChanged)} /> : null}
            {q.state === 'refused' || q.state === 'changed' ? <Button label={t(q.state === 'changed' ? 'tf.queued.keep_server' : 'tf.queued.dismiss')} secondary onPress={() => void controller.discard(q.key).then(onChanged)} /> : null}
          </View>
        );
      })}
    </Card>
  );
}

// ------------------------------------------------------------------ the action forms (items 3 and 4)
function PanelButtons({ onSend, onCancel, send, busy }: { onSend: () => void; onCancel: () => void; send: string; busy: boolean }) {
  const { t } = useLook();
  return (
    <Row>
      <Button label={send} busy={busy} onPress={onSend} />
      <Button label={t('tf.act.cancel')} secondary onPress={onCancel} />
    </Row>
  );
}

type Sent = (o: SendOutcome, ok: MessageKey, again?: (reason: string, replaces: string) => Promise<SendOutcome>) => void;

function ProgressPanel({ controller, task, onSent, onCancel }: { controller: TasksController; task: TaskDetail; onSent: Sent; onCancel: () => void }) {
  const { t } = useLook();
  const inputStyle = useInput();
  const [comment, setComment] = useState('');
  const [minutes, setMinutes] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  return (
    <Card title={t('tf.act.progress')}>
      <TextInput accessibilityLabel={t('tf.progress.comment')} placeholder={t('tf.progress.comment')} value={comment} onChangeText={setComment} maxLength={2000} multiline style={inputStyle} />
      <TextInput accessibilityLabel={t('tf.progress.minutes')} placeholder={t('tf.progress.minutes')} value={minutes} onChangeText={setMinutes} keyboardType="number-pad" style={inputStyle} />
      <EvidenceCard controller={controller} task={task} withSignature={false} />
      {error ? <Body>{error}</Body> : null}
      <PanelButtons send={t('tf.act.send')} busy={busy} onCancel={onCancel} onSend={() => {
        const parsed = minutes.trim() === '' ? null : Number(minutes.trim());
        const input = { comment, workMinutes: parsed !== null && Number.isFinite(parsed) ? parsed : minutes.trim() === '' ? null : -1 };
        setBusy(true);
        void controller.progress(task, input).then((o) => {
          setBusy(false);
          if (o.kind === 'gaps') setError(t(o.gaps.includes('minutes') ? 'tf.progress.minutes_invalid' : 'tf.progress.nothing'));
          else onSent(o, 'tf.sent.queued', (reason, replaces) => controller.progress(task, input, { reason, replaces }));
        });
      }} />
    </Card>
  );
}

function CheckpointPanel({ controller, task, checkpointId, onSent, onCancel }: { controller: TasksController; task: TaskDetail; checkpointId: string; onSent: Sent; onCancel: () => void }) {
  const { t } = useLook();
  const inputStyle = useInput();
  const [note, setNote] = useState('');
  const [busy, setBusy] = useState(false);
  const checkpoint = task.checkpoints.find((c) => c.id === checkpointId);
  return (
    <Card title={checkpoint?.title ?? t('tf.cp.title')}>
      <TextInput accessibilityLabel={t('tf.cp.note')} placeholder={t('tf.cp.note')} value={note} onChangeText={setNote} maxLength={2000} multiline style={inputStyle} />
      <EvidenceCard controller={controller} task={task} checkpointId={checkpointId} withSignature={false} />
      <PanelButtons send={t('tf.cp.complete')} busy={busy} onCancel={onCancel} onSend={() => {
        setBusy(true);
        void controller.checkpoint(task, checkpointId, note).then((o) => { setBusy(false); onSent(o, 'tf.sent.queued', (reason, replaces) => controller.checkpoint(task, checkpointId, note, { reason, replaces })); });
      }} />
    </Card>
  );
}

function SubmitPanel({ controller, task, queued, onSent, onCancel }: { controller: TasksController; task: TaskDetail; queued: QueuedView[]; onSent: Sent; onCancel: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [summary, setSummary] = useState('');
  const [minutes, setMinutes] = useState('');
  const [recipient, setRecipient] = useState('');
  const [gaps, setGaps] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const r = task.evidenceRules;
  const values: Record<string, number> = { photos: r.photos, documents: r.documents };
  return (
    <Card title={t('tf.act.submit')}>
      <Body muted>{t('tf.submit.note')}</Body>
      <TextInput accessibilityLabel={t('tf.submit.summary')} placeholder={t('tf.submit.summary')} value={summary} onChangeText={setSummary} maxLength={5000} multiline style={inputStyle} />
      <TextInput accessibilityLabel={t('tf.progress.minutes')} placeholder={t('tf.progress.minutes')} value={minutes} onChangeText={setMinutes} keyboardType="number-pad" style={inputStyle} />
      <EvidenceCard controller={controller} task={task} withSignature />
      <RecipientName value={recipient} onChange={setRecipient} />
      {gaps.length > 0 ? <View accessibilityLiveRegion="polite">{gaps.map((g) => <Body key={g}>{textOf(t, `tf.gap.${g}`, 'tf.reason.submission_incomplete', { count: formatNumber(language, values[g] ?? 0) })}</Body>)}</View> : null}
      <PanelButtons send={t('tf.act.send')} busy={busy} onCancel={onCancel} onSend={() => {
        const parsed = minutes.trim() === '' ? null : Number(minutes.trim());
        const input = { summary, workMinutes: parsed !== null && Number.isFinite(parsed) ? parsed : null, recipientName: recipient };
        setBusy(true);
        void controller.submit(task, input, queued).then((o) => {
          setBusy(false);
          if (o.kind === 'gaps') setGaps(o.gaps);
          else onSent(o, 'tf.sent.queued', (reason, replaces) => controller.submit(task, input, queued, { reason, replaces }));
        });
      }} />
    </Card>
  );
}

/** The reason asked when a step was refused outside the task's area (the type flags such steps with a reason, TFA-41). */
function ExplainPanel({ distance, onSend, onCancel }: { distance: number | null; onSend: (reason: string) => void; onCancel: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  return (
    <Card title={t('tf.loc.reason_title')}>
      <Body>{t('tf.loc.reason_prompt', { distance: formatNumber(language, Math.round(distance ?? 0)) })}</Body>
      <TextInput accessibilityLabel={t('tf.loc.reason')} placeholder={t('tf.loc.reason')} value={reason} onChangeText={setReason} maxLength={500} multiline style={inputStyle} />
      <PanelButtons send={t('tf.loc.send_reason')} busy={busy} onCancel={onCancel} onSend={() => { if (reason.trim()) { setBusy(true); onSend(reason); } }} />
    </Card>
  );
}

function CannotPanel({ controller, id, onSent, onCancel }: { controller: TasksController; id: string; onSent: (o: SendOutcome) => void; onCancel: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [blockers, setBlockers] = useState<Blocker[] | null>(null);
  const [blocker, setBlocker] = useState('');
  const [comment, setComment] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  useEffect(() => { let live = true; void controller.blockers().then((b) => { if (live) setBlockers(b); }); return () => { live = false; }; }, [controller]);
  return (
    <Card title={t('tf.act.cannot')}>
      <Body muted>{t('tf.cannot.note')}</Body>
      {blockers === null ? <Body muted>{t('tf.loading')}</Body> : blockers.length === 0 ? <Body muted>{t('tf.cannot.none')}</Body> : (
        <View accessibilityRole="radiogroup" style={styles.gap}>
          {blockers.map((b) => (
            <Pressable key={b.code} accessibilityRole="radio" accessibilityState={{ selected: blocker === b.code }} accessibilityLabel={nameOf(b.label, language, b.code)} onPress={() => setBlocker(b.code)} style={styles.radio}>
              <Text style={styles.radioMark}>{blocker === b.code ? '●' : '○'}</Text>
              <Body>{nameOf(b.label, language, b.code)}</Body>
            </Pressable>
          ))}
        </View>
      )}
      <TextInput accessibilityLabel={t('tf.cannot.comment')} placeholder={t('tf.cannot.comment')} value={comment} onChangeText={setComment} maxLength={2000} multiline style={inputStyle} />
      {error ? <Body>{error}</Body> : null}
      <PanelButtons send={t('tf.act.send')} busy={busy} onCancel={onCancel} onSend={() => {
        setBusy(true);
        void controller.cannotPerform(id, blocker, comment).then((o) => {
          setBusy(false);
          if (o.kind === 'gaps') setError(t(o.gaps.includes('blocker') ? 'tf.cannot.reason_missing' : 'tf.cannot.comment_missing'));
          else onSent(o);
        });
      }} />
    </Card>
  );
}

function ReworkPanel({ controller, id, onSent, onCancel }: { controller: TasksController; id: string; onSent: (o: SendOutcome) => void; onCancel: () => void }) {
  const { t } = useLook();
  const inputStyle = useInput();
  const [comment, setComment] = useState('');
  const [busy, setBusy] = useState(false);
  return (
    <Card title={t('tf.act.rework')}>
      <Body muted>{t('tf.rework.note')}</Body>
      <TextInput accessibilityLabel={t('tf.rework.comment')} placeholder={t('tf.rework.comment')} value={comment} onChangeText={setComment} maxLength={2000} multiline style={inputStyle} />
      <PanelButtons send={t('tf.act.rework')} busy={busy} onCancel={onCancel} onSend={() => { setBusy(true); void controller.rework(id, comment).then((o) => { setBusy(false); onSent(o); }); }} />
    </Card>
  );
}

// ------------------------------------------------------------------ the history (item 5, TFA-33): the server's, never kept on the phone
function HistoryCard({ controller, id, timeZone }: { controller: TasksController; id: string; timeZone: () => string }) {
  const { t, language } = useLook();
  const [open, setOpen] = useState(false);
  const { state } = useLoaded(async () => (open ? controller.history(id) : null), [controller, id, open]);
  return (
    <Card title={t('tf.history.title')}>
      {!open ? <Button label={t('tf.history.show')} secondary onPress={() => setOpen(true)} /> : state === null ? <Body muted>{t('tf.loading')}</Body>
        : state.kind === 'offline' ? <Body muted>{t('tf.history.needs_connection')}</Body>
          : state.kind === 'error' ? <Body>{reasonText(t, state.code)}</Body>
            : state.value.length === 0 ? <Body muted>{t('tf.history.empty')}</Body>
              : state.value.map((h) => <HistoryRow key={h.id} entry={h} language={language} timeZone={timeZone()} />)}
    </Card>
  );
}

function HistoryRow({ entry, language, timeZone }: { entry: TaskHistoryEntry; language: Language; timeZone: string }) {
  const { t } = useLook();
  const what = entry.toStatus ? t('tf.history.status', { status: textOf(t, `tf.chip.${taskChip(entry.toStatus, false).code}`, 'tf.chip.other') }) : textOf(t, `tf.history.kind.${entry.kind}`, 'tf.history.kind.other');
  const when = entry.capturedAt ? formatDateTime(language, new Date(entry.capturedAt), timeZone) : '';
  return (
    <View accessible accessibilityLabel={`${what}. ${when}`} style={styles.listRow}>
      <Body>{what}</Body>
      <Body muted>{`${when}${entry.fromPhone ? ` · ${t('tf.history.phone')}` : ''}`}</Body>
      {entry.reason ? <Body muted>{entry.reason}</Body> : null}
      {entry.comment ? <Body muted>{entry.comment}</Body> : null}
      {entry.workMinutes !== null ? <Body muted>{t('tf.history.minutes', { minutes: formatNumber(language, entry.workMinutes) })}</Body> : null}
    </View>
  );
}

// ------------------------------------------------------------------ handover and clearance (ONB-15)
function HandoverTab({ controller, proof, list, onChanged }: { controller: TasksController; proof: ProofController | null; list: ClearanceList; onChanged: () => void }) {
  const { t } = useLook();
  return (
    <View style={styles.gap}>
      <Body muted>{t('tf.hand.intro')}</Body>
      {list.items.map((task) => <HandoverRow key={task.id} controller={controller} proof={proof} task={task} onChanged={onChanged} />)}
    </View>
  );
}

function HandoverRow({ controller, proof, task, onChanged }: { controller: TasksController; proof: ProofController | null; task: ClearanceTask; onChanged: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [note, setNote] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const title = nameOf(task.title, language, '');
  return (
    <Card title={title}>
      <Body muted>{task.dueDate ? t('tf.due', { date: formatDay(language, task.dueDate) }) : t('tf.due.none')}</Body>
      <View style={styles.row}>
        {task.overdue ? <Chip label={t('tf.badge.overdue')} tone="bad" /> : null}
        {task.isClearance ? <Chip label={t('tf.hand.clearance')} tone="info" /> : null}
        {task.unclaimed ? <Chip label={t('tf.hand.unclaimed')} tone="info" /> : null}
      </View>
      <TextInput accessibilityLabel={t('tf.hand.note')} placeholder={t('tf.hand.note')} value={note} onChangeText={setNote} maxLength={1000} multiline style={inputStyle} />
      {proof && !task.unclaimed ? <ProofSection proof={proof} ownerType={CHECKLIST_OWNER_TYPE} ownerId={task.id} canAdd={task.status === 'pending'} sensitive /> : null}
      {message ? <Body>{message}</Body> : null}
      <Button label={t('tf.hand.done')} busy={busy} onPress={() => {
        setBusy(true);
        void controller.markClearance(task, note).then((r) => {
          setBusy(false);
          if (r.kind === 'done') onChanged();
          else setMessage(r.kind === 'offline' ? t('tf.needs_connection') : reasonText(t, r.code));
        });
      }} />
    </Card>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', flexWrap: 'wrap', gap: theme.scale.space2, alignItems: 'center' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  open: { gap: theme.scale.space1, minHeight: touchTarget, paddingVertical: theme.scale.space2 },
  big: { fontSize: theme.scale.fontSizeLg, fontWeight: 'bold' },
  radio: { flexDirection: 'row', gap: theme.scale.space2, alignItems: 'center', minHeight: touchTarget },
  radioMark: { fontSize: theme.scale.fontSizeLg },
  input: { minHeight: touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space2 },
});
