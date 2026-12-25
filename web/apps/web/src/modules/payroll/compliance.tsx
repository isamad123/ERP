// The compliance calendar (slice S1.46a Build items 1 and 4; FR-HRM-CPL-01, CPL-02, CPL-04): one screen with the month calendar of due dates, the task list, the obligations, the generic registers and
// the preview of a staged pack release. Everything shown comes from the server (permissions, data scope and field security are its); the screen only hides what the person may not do. No statutory
// deadline, rate or layout is held here: obligations are the customer's (or a validated pack's) data.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ChevronLeft, ChevronRight, Paperclip } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatInteger, intlLocale, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { complianceApi, type ComplianceTask } from '../../api/compliance';
import { PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { useShell } from '../../shell/context';
import { todayIn } from '../hr/policies-model';
import { isOpen, monthGrid, monthRange, shiftMonth, tasksByDate, textIn, TONE } from './compliance-model';
import ObligationsTab from './compliance-obligations';
import RegistersTab from './compliance-registers';
import PacksTab from './compliance-packs';
import ObjectsTab from './compliance-objects';
import RiskTab from './compliance-risk';
import { CertificatesTab, ReturnsTab } from './compliance-returns';
import { TASKS_KEY, useDateText, useRefusal } from './compliance-common';
import './compliance-messages';
import './compliance.css';

export default function ComplianceScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('cpl.title'));
  if (!can('hrm.compliance_tasks.read')) return <div className="erp-page"><PageHeader title={t('cpl.title')} /><EmptyState title={t('cpl.denied')} /></div>;
  const tabs = [
    { id: 'calendar', title: t('cpl.tab.calendar'), content: <CalendarTab /> },
    { id: 'tasks', title: t('cpl.tab.tasks'), content: <TasksTab /> },
    ...(can('hrm.compliance_risk.read') ? [{ id: 'risk', title: t('cpl.tab.risk'), content: <RiskTab /> }] : []),
    ...(can('hrm.compliance_obligations.read') ? [{ id: 'obligations', title: t('cpl.tab.obligations'), content: <ObligationsTab /> }] : []),
    ...(can('hrm.compliance_registers.run') ? [{ id: 'registers', title: t('cpl.tab.registers'), content: <RegistersTab /> }] : []),
    ...(can('hrm.statutory_returns.read') ? [{ id: 'returns', title: t('cpl.tab.returns'), content: <ReturnsTab /> }] : []),
    ...(can('hrm.pay.tax_certificate.read_all') ? [{ id: 'certificates', title: t('cpl.tab.certificates'), content: <CertificatesTab /> }] : []),
    ...(can('hrm.statutory_return_templates.read') ? [{ id: 'objects', title: t('cpl.tab.objects'), content: <ObjectsTab /> }] : []),
    ...(can('cfg.installed_packs.read') && can('hrm.statutory_return_templates.read') ? [{ id: 'packs', title: t('cpl.tab.packs'), content: <PacksTab /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('cpl.title')} description={t('cpl.description')} />
      <div className="erp-cpl-tabs"><Tabs label={t('cpl.tabs')} tabs={tabs} /></div>
    </div>
  );
}

function CalendarTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { activeCompany } = useShell();
  const { lang, numbers, timeZone } = useDateText();
  const today = todayIn(timeZone);
  const [month, setMonth] = useState(() => ({ year: Number(today.slice(0, 4)), month: Number(today.slice(5, 7)) }));
  const [open, setOpen] = useState<ComplianceTask | null>(null);
  const range = monthRange(month.year, month.month);
  const list = useQuery({ queryKey: [...TASKS_KEY, 'calendar', activeCompany?.id, range.from], queryFn: ({ signal }) => complianceApi.tasks({ companyId: activeCompany?.id, from: range.from, to: range.to }, signal) });
  const byDate = tasksByDate(list.data?.items ?? []);
  const label = new Intl.DateTimeFormat(intlLocale(lang, numbers), { month: 'long', year: 'numeric', timeZone: 'UTC' }).format(new Date(Date.UTC(month.year, month.month - 1, 1)));
  const weekday = new Intl.DateTimeFormat(intlLocale(lang, numbers), { weekday: 'short', timeZone: 'UTC' });
  const heads = Array.from({ length: 7 }, (_, i) => weekday.format(new Date(Date.UTC(2027, 0, 4 + i)))); // 4 January 2027 is a Monday
  const move = (by: number) => setMonth((m) => shiftMonth(m.year, m.month, by));
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <Button variant="secondary" aria-label={t('cpl.cal.prev')} icon={<ChevronLeft className="erp-mirror" size={16} aria-hidden="true" />} onPress={() => move(-1)}>{null}</Button>
        <strong className="erp-cpl-month" aria-live="polite"><bdi>{label}</bdi></strong>
        <Button variant="secondary" aria-label={t('cpl.cal.next')} icon={<ChevronRight className="erp-mirror" size={16} aria-hidden="true" />} onPress={() => move(1)}>{null}</Button>
        <Button variant="quiet" onPress={() => setMonth({ year: Number(today.slice(0, 4)), month: Number(today.slice(5, 7)) })}>{t('cpl.cal.today')}</Button>
      </div>
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && list.data.items.length === 0 && <EmptyState title={t('cpl.cal.empty')}>{t('cpl.cal.empty.body')}</EmptyState>}
      {list.data && (
        <ScrollRegion label={t('cpl.cal.region')}>
          <table className="erp-cpl-grid">
            <caption className="erp-visually-hidden">{label}</caption>
            <thead><tr>{heads.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead>
            <tbody>{monthGrid(month.year, month.month).map((week, w) => (
              <tr key={w}>{week.map((day, d) => (
                <td key={d} className={day === today ? 'erp-cpl-today' : undefined}>
                  {day && (<>
                    <span className="erp-cpl-day">{formatInteger(Number(day.slice(8)), numbers)}</span>
                    <ul className="erp-cpl-tasks">{(byDate.get(day) ?? []).map((task) => (
                      <li key={task.id}>
                        <Button variant="quiet" onPress={() => setOpen(task)}>{textIn(task.obligationName, lang)} · {task.periodLabel}</Button>
                        <StatusChip status={TONE[task.effectiveStatus]} label={t(`cpl.status.${task.effectiveStatus}` as MessageKey)} />
                      </li>))}
                    </ul>
                  </>)}
                </td>))}
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {open && <TaskDialog task={open} onOpenChange={(o) => { if (!o) setOpen(null); }} />}
    </div>
  );
}

const STATUS_CHOICES = ['open', 'overdue', 'filed', 'not_applicable', 'all'] as const;

function TasksTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { activeCompany } = useShell();
  const text = useDateText();
  const [mine, setMine] = useState(false);
  const [status, setStatus] = useState<(typeof STATUS_CHOICES)[number]>('open');
  const [open, setOpen] = useState<ComplianceTask | null>(null);
  const list = useQuery({ queryKey: [...TASKS_KEY, 'list', activeCompany?.id, mine], queryFn: ({ signal }) => complianceApi.tasks({ companyId: activeCompany?.id, mine }, signal) });
  const items = (list.data?.items ?? []).filter((x) => (status === 'all' ? true : status === 'open' ? isOpen(x.effectiveStatus) : status === 'overdue' ? x.effectiveStatus === 'overdue' : x.status === status));
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <SelectField label={t('cpl.tasks.status')} options={STATUS_CHOICES.map((s) => ({ id: s, label: t(`cpl.filter.${s}` as MessageKey) }))} value={status} onChange={(v) => setStatus(v as (typeof STATUS_CHOICES)[number])} />
        <CheckboxField label={t('cpl.tasks.mine')} isSelected={mine} onChange={setMine} />
      </div>
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && items.length === 0 && <EmptyState title={t('cpl.tasks.empty')}>{t('cpl.tasks.empty.body')}</EmptyState>}
      {items.length > 0 && (
        <ScrollRegion label={t('cpl.tasks.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.tasks.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.col.obligation')}</th><th scope="col">{t('cpl.col.authority')}</th><th scope="col">{t('cpl.col.period')}</th>
              <th scope="col">{t('cpl.col.due')}</th><th scope="col">{t('cpl.col.status')}</th><th scope="col">{t('cpl.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{textIn(x.obligationName, text.lang)}</bdi></td>
                <td><bdi>{x.authority}</bdi></td>
                <td><bdi>{x.periodLabel}</bdi></td>
                <td><bdi>{text.date(x.dueDate)}</bdi></td>
                <td><StatusChip status={TONE[x.effectiveStatus]} label={t(`cpl.status.${x.effectiveStatus}` as MessageKey)} /></td>
                <td><Button variant="quiet" onPress={() => setOpen(x)}>{t('cpl.task.open')}</Button></td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {open && <TaskDialog task={open} onOpenChange={(o) => { if (!o) setOpen(null); }} />}
    </div>
  );
}

/** One task: its facts, and for an open one the ways to close it: file it with the proof, mark it not applicable, take it or give it back to the role. */
function TaskDialog({ task, onOpenChange }: { task: ComplianceTask; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { can, writable, me } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const text = useDateText();
  const [mode, setMode] = useState<'file' | 'na' | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [note, setNote] = useState('');
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const canAct = can('hrm.compliance_tasks.update') && writable && isOpen(task.status);
  const done = async (message: MessageKey) => { toast.success(t(message)); await queryClient.invalidateQueries({ queryKey: ['hrm', 'compliance'] }); onOpenChange(false); };
  const fail = (e: unknown) => setProblem(e instanceof ApiProblem ? e : null);
  const send = useMutation({
    mutationFn: async () => {
      if (!file) throw new Error('no file');
      const stored = await proofFilesApi.upload(PROOF_OWNER.compliance, task.id, file);
      return complianceApi.file(task.id, { fileId: stored.id, note: note.trim() || undefined, rowVersion: task.rowVersion });
    },
    onSuccess: () => done('cpl.file.ok'), onError: fail,
  });
  const notApplicable = useMutation({ mutationFn: () => complianceApi.notApplicable(task.id, reason.trim(), task.rowVersion), onSuccess: () => done('cpl.na.ok'), onError: fail });
  const assign = useMutation({ mutationFn: (to: string | null) => complianceApi.assign(task.id, to, task.rowVersion), onSuccess: () => done('cpl.assign.ok'), onError: fail });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const name = textIn(task.obligationName, text.lang);
  return (
    <Dialog title={name} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('cpl.dialog.close')}</Button>
        {canAct && mode === 'file' && <Button variant="primary" isPending={send.isPending} isDisabled={!file} onPress={() => send.mutate()}>{t('cpl.file.send')}</Button>}
        {canAct && mode === 'na' && <Button variant="primary" isPending={notApplicable.isPending} isDisabled={reason.trim() === ''} onPress={() => notApplicable.mutate()}>{t('cpl.na.send')}</Button>}
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <dl className="erp-loan-facts">
        <dt>{t('cpl.col.authority')}</dt><dd><bdi>{task.authority}</bdi></dd>
        <dt>{t('cpl.col.period')}</dt><dd><bdi>{task.periodLabel}</bdi></dd>
        <dt>{t('cpl.col.due')}</dt><dd><bdi>{text.date(task.dueDate)}</bdi></dd>
        <dt>{t('cpl.col.status')}</dt><dd><StatusChip status={TONE[task.effectiveStatus]} label={t(`cpl.status.${task.effectiveStatus}` as MessageKey)} /></dd>
        {task.filedOn && <><dt>{t('cpl.task.filedOn')}</dt><dd><bdi>{text.date(task.filedOn)}</bdi></dd></>}
        {task.note && <><dt>{t('cpl.task.note')}</dt><dd><bdi>{task.note}</bdi></dd></>}
      </dl>
      {canAct && mode === null && (
        <div className="erp-row erp-wrap">
          <Button variant="primary" onPress={() => setMode('file')}>{t('cpl.act.file')}</Button>
          <Button variant="secondary" onPress={() => setMode('na')}>{t('cpl.act.na')}</Button>
          {task.ownerUserId !== me.userId && <Button variant="quiet" isPending={assign.isPending} onPress={() => assign.mutate(me.userId)}>{t('cpl.act.take')}</Button>}
          {task.ownerUserId !== null && <Button variant="quiet" isPending={assign.isPending} onPress={() => assign.mutate(null)}>{t('cpl.act.release')}</Button>}
        </div>)}
      {canAct && mode === 'file' && (
        <div className="erp-stack">
          <div className="erp-field" role="group" aria-label={t('cpl.file.proof')}>
            <span className="erp-label">{t('cpl.file.proof')}</span>
            <input type="file" accept="image/png,image/jpeg,application/pdf" data-testid="proof-input" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
            <span className="erp-help"><Paperclip size={14} aria-hidden="true" /> {t('cpl.file.proof.help')}</span>
            {field('fileId') && <span className="erp-error" role="alert">{field('fileId')}</span>}
          </div>
          <TextField label={t('cpl.file.note')} value={note} onChange={setNote} maxLength={500} error={field('note')} />
        </div>)}
      {canAct && mode === 'na' && <TextAreaField label={t('cpl.na.reason')} isRequired value={reason} onChange={setReason} maxLength={500} error={field('reason')} />}
    </Dialog>
  );
}
