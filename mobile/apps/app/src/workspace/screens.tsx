// The screens of the role workspaces (slice S1.69d item 21; FR-HRM-MUX-02, WSP-01 to -11, -15 to -23, -27 to -33): My team (today, approvals, out of office), the HR queues and the executive
// dashboard with its definitions and site counts. Everything shown is the server's answer; a status is a word and a mark, a refusal is in plain words, a figure under the small-group floor is
// shown as "not shown", never a number, and a pay figure needs a connection. The executive dashboard may be read from the phone's last copy with the time it was made (WSP-32).
import { useCallback, useEffect, useState } from 'react';
import { Linking, StyleSheet, View } from 'react-native';
import { contactLinks, pickName, workspaceReasonCode } from '@erp/mobile-api-client';
import type { DayStatus, DelegationRow, ExecDashboard, ExecDefinitionRow, ExecGroup, ExecMapView, ExecTile, InboxSummary, InboxTask, InboxTaskDetail, TeamDayItem, WorkspaceItem } from '@erp/mobile-api-client';
import { formatDateTime, formatDay, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Apart, Body, Button, Card, Chip, touchTarget, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { STEP_UP } from '../work/base';
import { ProofForm } from '../work/proof';
import { QuestionTrail, askRequester } from '../shell/questions';
import { useLoaded } from '../work/useLoaded';
import type { WorkspaceController } from './controller';

export interface WorkspaceScreenProps {
  controller: WorkspaceController;
  timeZone: () => string;
  /** Opens a `tel:` or `mailto:` link with the phone's own facilities (WSP-10); defaults to the platform's. */
  openUrl?: (url: string) => void;
}

const platformOpen = (url: string): void => void Linking.openURL(url).catch(() => undefined);
const reasonText = (t: Translate, code: string | null) => {
  const key = `ws.reason.${workspaceReasonCode(code)}`;
  return hasMessage(key) ? t(key) : t('ws.reason.generic');
};
const textOr = (t: Translate, key: string, fallback: string) => (hasMessage(key) ? t(key) : fallback);

/** A workspace the company switched off for phones shows that, and nothing else (`hrm.ssp.workspace.<code>.mobile`). */
function Gate({ controller, kind, children }: { controller: WorkspaceController; kind: 'manager' | 'hr' | 'executive'; children: React.ReactNode }) {
  const { t } = useLook();
  const { value } = useLoaded(() => controller.flags(), [controller]);
  if (value === null) return <Body muted>{t('ws.loading')}</Body>;
  if (value.kind === 'server' && !value.value[kind]) return <Card title={t(`nav.workspace.${kind}` as MessageKey)}><Body muted>{t('ws.switched_off')}</Body></Card>;
  return <>{children}</>;
}

function Tabs<T extends string>({ tabs, value, onChange }: { tabs: readonly { code: T; label: string }[]; value: T; onChange: (code: T) => void }) {
  return (
    <View accessibilityRole="tablist" style={styles.row}>
      {tabs.map((tab) => <Button key={tab.code} label={tab.label} secondary={tab.code !== value} role="tab" selected={tab.code === value} onPress={() => onChange(tab.code)} />)}
    </View>
  );
}

function Loadable<T>({ value, reload, children }: { value: { kind: string; value?: T; code?: string } | null; reload: () => void; children: (v: T) => React.ReactNode }) {
  const { t } = useLook();
  if (value === null) return <Body muted>{t('ws.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('ws.loading')}><Body muted>{t('ws.needs_connection')}</Body><Button label={t('ws.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Card title={t('ws.reason.generic')}><Body>{reasonText(t, value.code ?? null)}</Body><Button label={t('ws.retry')} secondary onPress={reload} /></Card>;
  return <>{children(value.value as T)}</>;
}

// ====================================================================== My team
type ManagerTab = 'today' | 'approvals' | 'away';

export function ManagerWorkspace({ controller, timeZone, openUrl = platformOpen }: WorkspaceScreenProps) {
  const { t } = useLook();
  const [tab, setTab] = useState<ManagerTab>('today');
  return (
    <Gate controller={controller} kind="manager">
      <View style={styles.gap}>
        <Tabs tabs={[{ code: 'today', label: t('ws.manager.tab.today') }, { code: 'approvals', label: t('ws.manager.tab.approvals') }, { code: 'away', label: t('ws.manager.tab.away') }]} value={tab} onChange={setTab} />
        {tab === 'today' ? <TodayTab controller={controller} openUrl={openUrl} timeZone={timeZone} /> : tab === 'approvals' ? <ApprovalsTab controller={controller} /> : <AwayTab controller={controller} />}
      </View>
    </Gate>
  );
}

const STATUS_TONE: Record<DayStatus, 'ok' | 'wait' | 'bad' | 'info'> = { present: 'ok', late: 'wait', absent: 'bad', on_leave: 'info', on_duty: 'info', not_yet_punched: 'wait', not_due: 'info', not_scheduled: 'info', no_policy: 'info' };
const FILTERS: readonly (DayStatus | null)[] = [null, 'present', 'late', 'absent', 'on_leave', 'on_duty', 'not_yet_punched'];

function TodayTab({ controller, openUrl, timeZone }: { controller: WorkspaceController; openUrl: (url: string) => void; timeZone: () => string }) {
  const { t, language } = useLook();
  const [status, setStatus] = useState<DayStatus | null>(null);
  const [page, setPage] = useState(1);
  const [items, setItems] = useState<TeamDayItem[]>([]);
  const { value, reload } = useLoaded(() => controller.teamToday(status, page), [controller, status, page]);
  useEffect(() => {
    if (value?.kind === 'server') setItems((before) => (page === 1 ? value.value.items : [...before, ...value.value.items]));
  }, [value, page]);
  const choose = useCallback((next: DayStatus | null) => { setStatus(next); setPage(1); setItems([]); }, []);
  return (
    <View style={styles.gap}>
      <View style={styles.wrap}>
        {FILTERS.map((s) => <Button key={s ?? 'all'} label={s ? t(`ws.status.${s}` as MessageKey) : t('ws.today.all')} secondary={status !== s} selected={status === s} role="tab" onPress={() => choose(s)} />)}
      </View>
      <Loadable value={value} reload={reload}>
        {(day) => (
          <Card title={t('ws.today.headcount', { count: day.headcount })}>
            <Body muted>{t('ws.as_of', { day: formatDay(language, day.asOf) })}</Body>
            {day.contractEndsSoon > 0 ? <Body>{t('ws.today.contract_ends', { count: day.contractEndsSoon })}</Body> : null}
            {day.probationEndsSoon > 0 ? <Body>{t('ws.today.probation_ends', { count: day.probationEndsSoon })}</Body> : null}
            {items.length === 0 && value?.kind === 'server' ? <Body muted>{t('ws.today.empty')}</Body> : null}
            {items.map((i) => <TeamLine key={i.employmentId} item={i} openUrl={openUrl} language={language} zone={timeZone()} />)}
            {day.page * day.pageSize < day.total ? <Button label={t('ws.today.more')} secondary onPress={() => setPage(page + 1)} /> : null}
          </Card>
        )}
      </Loadable>
    </View>
  );
}

function TeamLine({ item, openUrl, language, zone }: { item: TeamDayItem; openUrl: (url: string) => void; language: Language; zone: string }) {
  const { t } = useLook();
  const links = contactLinks(item);
  return (
    <View style={styles.item}>
      <Body>{item.name ?? item.employeeNo}</Body>
      <Chip label={t(`ws.status.${item.status}` as MessageKey)} tone={STATUS_TONE[item.status]} />
      {item.firstPunch ? <Body muted>{t('ws.today.first_punch', { time: new Intl.DateTimeFormat(language, { hour: '2-digit', minute: '2-digit', timeZone: zone }).format(new Date(item.firstPunch)) })}</Body> : null}
      <View style={styles.row}>
        {links.tel ? <Button label={t('ws.today.call')} secondary onPress={() => openUrl(links.tel as string)} /> : null}
        {links.mailto ? <Button label={t('ws.today.message')} secondary onPress={() => openUrl(links.mailto as string)} /> : null}
      </View>
    </View>
  );
}

function ApprovalsTab({ controller }: { controller: WorkspaceController }) {
  const { t, language } = useLook();
  const [kind, setKind] = useState<string | null>(null);
  const [overdue, setOverdue] = useState(false);
  const [open, setOpen] = useState<string | null>(null);
  const [picked, setPicked] = useState<string[]>([]);
  const [note, setNote] = useState<string | null>(null);
  const summary = useLoaded(() => controller.inboxSummary(), [controller]);
  const list = useLoaded(() => controller.inbox(kind, overdue), [controller, kind, overdue]);
  const refresh = () => { summary.reload(); list.reload(); setPicked([]); };
  if (open) return <TaskCard controller={controller} id={open} onBack={() => setOpen(null)} onDone={() => { setOpen(null); setNote(t('ws.inbox.decided')); refresh(); }} />;
  return (
    <View style={styles.gap}>
      <Loadable value={summary.value} reload={summary.reload}>
        {(s: InboxSummary) => (
          <Card title={t('ws.inbox.total', { count: s.total })}>
            <View style={styles.wrap}>
              <Chip label={t('ws.inbox.overdue', { count: s.overdue })} tone={s.overdue > 0 ? 'bad' : 'info'} />
              <Chip label={t('ws.inbox.escalated', { count: s.escalated })} tone="info" />
              <Chip label={t('ws.inbox.delegated', { count: s.delegated })} tone="info" />
            </View>
            <View style={styles.wrap}>
              <Button label={t('ws.inbox.all_types')} secondary={kind !== null} role="tab" selected={kind === null} onPress={() => setKind(null)} />
              {s.documentTypes.map((d) => <Button key={d.documentType} label={`${pickName(d.name, language)} (${d.count})`} secondary={kind !== d.documentType} role="tab" selected={kind === d.documentType} onPress={() => setKind(d.documentType)} />)}
              <Button label={t('ws.inbox.only_overdue')} secondary={!overdue} selected={overdue} role="tab" onPress={() => setOverdue(!overdue)} />
            </View>
            {!s.bulkEnabled ? <Body muted>{t('ws.inbox.bulk_off')}</Body> : null}
          </Card>
        )}
      </Loadable>
      {note ? <Body>{note}</Body> : null}
      <Loadable value={list.value} reload={list.reload}>
        {(tasks: InboxTask[]) => (
          <Card title={t('ws.manager.tab.approvals')}>
            {tasks.length === 0 ? <Body muted>{t('ws.inbox.none')}</Body> : null}
            {tasks.map((task) => {
              const bulk = summary.value?.kind === 'server' && summary.value.value.bulkEnabled && task.bulkApproval;
              const on = picked.includes(task.taskId);
              return (
                <View key={task.taskId} style={styles.item}>
                  <Body>{pickName(task.title, language)}</Body>
                  {task.requesterName ? <Body muted>{t('ws.inbox.requester', { name: task.requesterName })}</Body> : null}
                  {task.actingForName ? <Body muted>{t('ws.inbox.acting_for', { name: task.actingForName })}</Body> : null}
                  {task.dueAt ? <Body muted>{t('ws.inbox.due', { day: formatDay(language, task.dueAt.slice(0, 10)) })}</Body> : null}
                  {task.overdue ? <Chip label={t('ws.inbox.overdue', { count: 1 })} tone="bad" /> : null}
                  {task.escalationLevel > 0 ? <Chip label={t('ws.inbox.escalation', { level: task.escalationLevel })} tone="wait" /> : null}
                  <View style={styles.row}>
                    <Button label={t('ws.inbox.open')} secondary onPress={() => { setNote(null); setOpen(task.taskId); }} />
                    {bulk ? <Button label={on ? t('ws.inbox.selected') : t('ws.inbox.select')} secondary={!on} selected={on} onPress={() => setPicked(on ? picked.filter((x) => x !== task.taskId) : [...picked, task.taskId])} /> : null}
                  </View>
                </View>
              );
            })}
            {picked.length > 0 ? <BulkBar controller={controller} ids={picked} onDone={() => { setNote(null); refresh(); }} /> : null}
          </Card>
        )}
      </Loadable>
    </View>
  );
}

/** Check first, say the exact number, approve only what that number covers (R-891). */
function BulkBar({ controller, ids, onDone }: { controller: WorkspaceController; ids: string[]; onDone: () => void }) {
  const { t } = useLook();
  const [checked, setChecked] = useState<{ eligible: string[]; refused: number } | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const check = async () => {
    const out = await controller.checkBulk(ids);
    if (out.kind === 'done') {
      setChecked({ eligible: out.value.items.filter((i) => i.eligible).map((i) => i.taskId), refused: out.value.refused });
      setMessage(t('ws.inbox.bulk_checked', { eligible: out.value.eligible, refused: out.value.refused }));
    } else setMessage(out.kind === 'refused' ? reasonText(t, out.code) : t('ws.needs_connection'));
  };
  const approve = async () => {
    if (!checked) return;
    const out = await controller.approveBulk(checked.eligible, checked.eligible.length, '');
    if (out.kind === 'done') { setMessage(t('ws.inbox.bulk_done', { done: out.value.done, refused: out.value.refused })); setChecked(null); onDone(); } else setMessage(out.kind === 'refused' ? reasonText(t, out.code) : t('ws.needs_connection'));
  };
  return (
    <View style={styles.gap}>
      {message ? <Body>{message}</Body> : null}
      {checked === null ? <Button label={t('ws.inbox.bulk_check')} onPress={() => void check()} /> : checked.eligible.length > 0 ? <Button label={t('ws.inbox.bulk_confirm', { count: checked.eligible.length })} onPress={() => void approve()} /> : null}
    </View>
  );
}

function TaskCard({ controller, id, onBack, onDone }: { controller: WorkspaceController; id: string; onBack: () => void; onDone: () => void }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.taskDetail(id), [controller, id]);
  const [comment, setComment] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const decide = async (detail: InboxTaskDetail, decision: 'approve' | 'reject' | 'return') => {
    const out = await controller.decide(detail, decision, comment);
    if (out.kind === 'done') onDone();
    else setProblem(out.kind === 'refused' ? reasonText(t, out.code) : out.kind === 'offline' ? t('ws.needs_connection') : null);
  };
  const ask = async (detail: InboxTaskDetail) => {
    const out = await askRequester(t, comment, (q) => controller.ask(detail.taskId, q), (code) => reasonText(t, code));
    setProblem(out.said);
    if (out.asked) setComment('');
    if (out.again) reload();
  };
  return (
    <View style={styles.gap}>
      <Button label={t('ws.back')} secondary onPress={onBack} />
      <Loadable value={value} reload={reload}>
        {(detail: InboxTaskDetail) => (
          <Card title={pickName(detail.title, language)}>
            {detail.requesterName ? <Body muted>{t('ws.inbox.requester', { name: detail.requesterName })}</Body> : null}
            {detail.fields.map((f, n) => <Body key={n}>{t('ws.inbox.field', { label: pickName(f.label, language), value: f.text })}</Body>)}
            {detail.phoneCheck ? (
              <>
                <Body>{t('ws.inbox.waits_for_check', { fields: detail.phoneCheck.fields.map((l) => pickName(l, language)).join(language === 'ur' ? '، ' : ', ') })}</Body>
                {detail.phoneCheck.error === STEP_UP
                  ? <ProofForm words="py" why={t('ws.proof.why')} send={(proof) => controller.prove(proof)} onProved={reload} reason={(code) => reasonText(t, code)} />
                  : <Body>{reasonText(t, detail.phoneCheck.error)}</Body>}
              </>
            ) : null}
            {detail.leftOut.length > 0 ? <Body>{t('ws.inbox.left_out', { fields: detail.leftOut.map((l) => pickName(l, language)).join(language === 'ur' ? '، ' : ', ') })}</Body> : null}
            <QuestionTrail items={detail.questions} />
            <TextInput accessibilityLabel={t('ws.inbox.comment')} placeholder={t('ws.inbox.comment')} value={comment} onChangeText={setComment} multiline style={styles.input} />
            {problem ? <Body>{problem}</Body> : null}
            <View style={styles.row}>
              {detail.actions.includes('approve') ? <Button label={t('ws.inbox.approve')} onPress={() => void decide(detail, 'approve')} /> : null}
              {detail.actions.includes('return') ? <Button label={t('ws.inbox.return')} secondary onPress={() => void decide(detail, 'return')} /> : null}
              {detail.actions.includes('reject') ? <Apart><Button label={t('ws.inbox.reject')} secondary danger onPress={() => void decide(detail, 'reject')} /></Apart> : null}
            </View>
            {detail.canAsk ? <Button label={t('ws.q.ask')} secondary onPress={() => void ask(detail)} /> : null}
          </Card>
        )}
      </Loadable>
    </View>
  );
}

function AwayTab({ controller }: { controller: WorkspaceController }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.delegations(), [controller]);
  const [ending, setEnding] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const end = async (id: string) => {
    const out = await controller.endDelegation(id, reason);
    if (out.kind === 'done') { setEnding(null); setReason(''); setProblem(null); reload(); } else setProblem(out.kind === 'refused' ? reasonText(t, out.code) : t('ws.needs_connection'));
  };
  return (
    <Loadable value={value} reload={reload}>
      {(rows: DelegationRow[]) => (
        <Card title={t('ws.manager.tab.away')}>
          {rows.length === 0 ? <Body muted>{t('ws.away.none')}</Body> : null}
          {rows.map((d) => (
            <View key={d.id} style={styles.item}>
              <Body>{t(d.direction === 'given' ? 'ws.away.given' : 'ws.away.received')}</Body>
              <Body muted>{t('ws.away.period', { from: formatDay(language, d.from.slice(0, 10)), to: formatDay(language, d.to.slice(0, 10)) })}</Body>
              {d.inForce ? <Chip label={t('ws.away.in_force')} tone="ok" /> : null}
              {d.direction === 'given' && d.inForce ? (ending === d.id ? (
                <View style={styles.gap}>
                  <TextInput accessibilityLabel={t('ws.away.reason')} placeholder={t('ws.away.reason')} value={reason} onChangeText={setReason} style={styles.input} />
                  {problem ? <Body>{problem}</Body> : null}
                  <Button label={t('ws.away.revoke')} danger onPress={() => void end(d.id)} />
                </View>
              ) : <Button label={t('ws.away.revoke')} secondary onPress={() => setEnding(d.id)} />) : null}
            </View>
          ))}
          <Body muted>{t('ws.away.web')}</Body>
        </Card>
      )}
    </Loadable>
  );
}

// ====================================================================== HR
type HrTab = 'queues' | 'workforce';

export function HrWorkspace({ controller }: WorkspaceScreenProps) {
  const { t } = useLook();
  const [tab, setTab] = useState<HrTab>('queues');
  return (
    <Gate controller={controller} kind="hr">
      <View style={styles.gap}>
        <Tabs tabs={[{ code: 'queues', label: t('ws.hr.tab.queues') }, { code: 'workforce', label: t('ws.hr.tab.workforce') }]} value={tab} onChange={setTab} />
        {tab === 'queues' ? <Queues controller={controller} /> : <WorkforceTab controller={controller} />}
      </View>
    </Gate>
  );
}

function Queues({ controller }: { controller: WorkspaceController }) {
  const { t, language } = useLook();
  const [source, setSource] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const [items, setItems] = useState<WorkspaceItem[]>([]);
  const { value, reload } = useLoaded(() => controller.hrQueue(source, page), [controller, source, page]);
  useEffect(() => {
    if (value?.kind === 'server') setItems((before) => (page === 1 ? value.value.items : [...before, ...value.value.items]));
  }, [value, page]);
  return (
    <Loadable value={value} reload={reload}>
      {(q) => (
        <Card title={t('ws.hr.tab.queues')}>
          <View style={styles.wrap}>
            <Button label={t('ws.hr.all')} secondary={source !== null} role="tab" selected={source === null} onPress={() => { setSource(null); setPage(1); setItems([]); }} />
            {q.sources.map((s) => <Button key={s.code} label={`${textOr(t, `ws.hr.source.${s.code}`, s.code)} (${s.total})`} secondary={source !== s.code} role="tab" selected={source === s.code} onPress={() => { setSource(s.code); setPage(1); setItems([]); }} />)}
          </View>
          {items.length === 0 ? <Body muted>{t('ws.hr.none')}</Body> : null}
          {items.map((i) => (
            <View key={`${i.source}:${i.id}`} style={styles.item}>
              <Body>{i.subject ?? i.employeeNo ?? i.kind}</Body>
              <Body muted>{textOr(t, `ws.hr.source.${i.source}`, i.source)}</Body>
              {i.ageDays !== null ? <Chip label={i.ageDays === 0 ? t('ws.hr.age_today') : t('ws.hr.age', { days: i.ageDays })} tone={i.ageDays > 7 ? 'bad' : 'info'} /> : null}
              {i.mine ? <Chip label={t('ws.hr.mine')} tone="ok" /> : null}
              {i.due ? <Body muted>{t('ws.inbox.due', { day: formatDay(language, i.due.slice(0, 10)) })}</Body> : null}
            </View>
          ))}
          {page * q.pageSize < q.total ? <Button label={t('ws.hr.more')} secondary onPress={() => setPage(page + 1)} /> : null}
        </Card>
      )}
    </Loadable>
  );
}

function WorkforceTab({ controller }: { controller: WorkspaceController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.workforce(), [controller]);
  return (
    <Loadable value={value} reload={reload}>
      {(w) => {
        const rows: [MessageKey, number | null][] = [
          ['ws.workforce.headcount', w.headcount], ['ws.workforce.present', w.attendance?.present ?? null], ['ws.workforce.late', w.attendance?.late ?? null], ['ws.workforce.absent', w.attendance?.absent ?? null],
          ['ws.workforce.on_leave', w.attendance?.onLeave ?? null], ['ws.workforce.on_duty', w.attendance?.onDuty ?? null], ['ws.workforce.not_yet', w.attendance?.notYetPunched ?? null],
          ['ws.workforce.leave_waiting', w.leaveWaiting], ['ws.workforce.exceptions', w.exceptionsOpen], ['ws.workforce.service', w.serviceRequests], ['ws.workforce.change', w.changeRequests],
        ];
        return (
          <Card title={t('ws.hr.tab.workforce')}>
            {rows.filter(([, n]) => n !== null).map(([key, n]) => <Body key={key}>{`${t(key)}: ${n}`}</Body>)}
          </Card>
        );
      }}
    </Loadable>
  );
}

// ====================================================================== executive
type ExecTab = 'dashboard' | 'definitions' | 'map';

export function ExecutiveWorkspace({ controller, timeZone }: WorkspaceScreenProps) {
  const { t } = useLook();
  const [tab, setTab] = useState<ExecTab>('dashboard');
  return (
    <Gate controller={controller} kind="executive">
      <View style={styles.gap}>
        <Tabs tabs={[{ code: 'dashboard', label: t('ws.exec.tab.dashboard') }, { code: 'definitions', label: t('ws.exec.tab.definitions') }, { code: 'map', label: t('ws.exec.tab.map') }]} value={tab} onChange={setTab} />
        {tab === 'dashboard' ? <Dashboard controller={controller} timeZone={timeZone} /> : tab === 'definitions' ? <Definitions controller={controller} /> : <SiteCounts controller={controller} timeZone={timeZone} />}
      </View>
    </Gate>
  );
}

function Dashboard({ controller, timeZone }: { controller: WorkspaceController; timeZone: () => string }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.executive(), [controller]);
  if (value === null) return <Body muted>{t('ws.loading')}</Body>;
  if (value.kind === 'offline') return <Card title={t('ws.exec.tab.dashboard')}><Body muted>{t('ws.needs_connection')}</Body><Button label={t('ws.retry')} secondary onPress={reload} /></Card>;
  if (value.kind === 'error') return <Card title={t('ws.reason.generic')}><Body>{reasonText(t, value.code)}</Body><Button label={t('ws.retry')} secondary onPress={reload} /></Card>;
  const dashboard: ExecDashboard = value.dashboard;
  const when = formatDateTime(language, new Date(value.kind === 'cached' ? value.savedAt : dashboard.generatedAt), timeZone());
  return (
    <View style={styles.gap}>
      <Body muted>{value.kind === 'cached' ? t('ws.exec.offline_copy', { time: formatDateTime(language, new Date(dashboard.generatedAt), timeZone()) }) : t('ws.exec.generated', { time: when })}</Body>
      {dashboard.tiles.length === 0 ? <Card title={t('ws.exec.tab.dashboard')}><Body muted>{t('ws.exec.none')}</Body></Card> : null}
      {dashboard.tiles.map((tile) => <TileCard key={tile.code} tile={tile} floor={dashboard.floor} />)}
      {value.kind === 'server' && dashboard.tiles.some((x) => x.isPay) ? <Body muted>{t('ws.exec.pay_online')}</Body> : null}
    </View>
  );
}

const tileName = (t: Translate, code: string) => textOr(t, `ws.exec.${code}.name`, code);

function TileCard({ tile, floor }: { tile: ExecTile; floor: number }) {
  const { t, language } = useLook();
  const count = (people: number | null, suppressed: boolean) => (suppressed || people === null ? t('ws.exec.hidden', { floor }) : t('ws.exec.people', { count: people }));
  const groupName = (g: ExecGroup) => pickName(g.name, language) || g.key || '';
  return (
    <Card title={tileName(t, tile.code)}>
      {!tile.available ? <Body muted>{t('ws.exec.unavailable')}</Body> : <Body>{count(tile.people, tile.suppressed)}</Body>}
      {tile.values ? Object.entries(tile.values).map(([k, v]) => <Body key={k}>{`${textOr(t, `ws.exec.value.${k}`, k)}: ${v}`}</Body>) : null}
      {tile.groups.map((g) => <Body key={g.key ?? groupName(g)} muted>{`${groupName(g)}: ${count(g.people, g.suppressed)}`}</Body>)}
      {tile.rest ? <Body muted>{`${t('ws.exec.small_groups')}: ${count(tile.rest.people, tile.rest.suppressed)}`}</Body> : null}
    </Card>
  );
}

function Definitions({ controller }: { controller: WorkspaceController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.definitions(), [controller]);
  return (
    <Loadable value={value} reload={reload}>
      {(rows: ExecDefinitionRow[]) => (
        <Card title={t('ws.exec.tab.definitions')}>
          {rows.map((d) => (
            <View key={d.code} style={styles.item}>
              <Body>{tileName(t, d.code)}</Body>
              <Body muted>{textOr(t, `ws.exec.${d.code}.definition`, '')}</Body>
            </View>
          ))}
        </Card>
      )}
    </Loadable>
  );
}

function SiteCounts({ controller }: { controller: WorkspaceController; timeZone: () => string }) {
  const { t, language } = useLook();
  const dash = useLoaded(() => controller.executive(), [controller]);
  const [purpose, setPurpose] = useState('');
  const [view, setView] = useState<ExecMapView | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const company = dash.value && dash.value.kind === 'server' ? dash.value.dashboard.map.companies[0] ?? null : null;
  if (dash.value === null) return <Body muted>{t('ws.loading')}</Body>;
  if (dash.value.kind !== 'server') return <Card title={t('ws.exec.tab.map')}><Body muted>{t('ws.needs_connection')}</Body></Card>;
  if (!dash.value.dashboard.map.offered || company === null) return <Card title={t('ws.exec.tab.map')}><Body muted>{t('ws.exec.map.none')}</Body></Card>;
  const show = async () => {
    const out = await controller.map(company, purpose);
    if (out.kind === 'server') { setView(out.value); setProblem(null); } else setProblem(out.kind === 'error' ? reasonText(t, out.code) : t('ws.needs_connection'));
  };
  return (
    <Card title={t('ws.exec.tab.map')}>
      <Body muted>{t('ws.exec.map.counts')}</Body>
      <TextInput accessibilityLabel={t('ws.exec.map.purpose')} placeholder={t('ws.exec.map.purpose')} value={purpose} onChangeText={setPurpose} style={styles.input} />
      <Button label={t('ws.exec.map.open')} onPress={() => void show()} />
      {problem ? <Body>{problem}</Body> : null}
      {view ? <Body muted>{t('ws.as_of', { day: formatDay(language, view.date) })}</Body> : null}
      {view?.sites.map((s) => (
        <Body key={s.siteId ?? 'other'}>{s.suppressed ? t('ws.exec.hidden', { floor: view.floor }) : t('ws.exec.map.site', { name: pickName(view.names[s.siteId ?? ''], language) || s.siteId || '', punches: s.punches ?? 0, people: s.people ?? 0 })}</Body>
      ))}
    </Card>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space2 },
  row: { flexDirection: 'row', gap: theme.scale.space2, flexWrap: 'wrap' },
  wrap: { flexDirection: 'row', gap: theme.scale.space2, flexWrap: 'wrap' },
  item: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  input: { borderWidth: theme.scale.borderWidth, padding: theme.scale.space2, minHeight: touchTarget },
});
