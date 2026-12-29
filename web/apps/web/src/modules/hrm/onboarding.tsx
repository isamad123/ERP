// HR's checklist overview (slice S1.25a Build items 2 and 3; FR-HRM-ONB-01, ONB-04): every onboarding and offboarding checklist in the caller's scope with its progress; opening one shows its tasks
// (HR waives a task with a reason, or cancels the checklist); HR starts a checklist for an employee (found by number) from the first matching template or one it chooses. The server decides
// scope and refuses what is not allowed; nothing here decides access.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { checklistsApi, type ChecklistRow } from '../../api/checklists';
import { policiesApi } from '../../api/policies';
import { useShell } from '../../shell/context';
import { NoteDialog, TASKS_KEY, TONE, useRefusal } from './my-tasks';
import { textIn } from './checklists-model';
import './checklists-messages';

const LISTS_KEY = ['hrm', 'checklists'] as const;
const STATUSES = ['open', 'completed', 'cancelled'] as const;
const CHECKLIST_TONE = { open: 'pending', completed: 'approved', cancelled: 'inactive' } as const;

export default function OnboardingScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('ck.ob.title'));
  const [kind, setKind] = useState('all');
  const [status, setStatus] = useState('all');
  const [opened, setOpened] = useState<ChecklistRow | null>(null);
  const [starting, setStarting] = useState(false);
  const list = useQuery({
    queryKey: [...LISTS_KEY, kind, status],
    queryFn: ({ signal }) => checklistsApi.overview({ ...(kind !== 'all' ? { kind } : {}), ...(status !== 'all' ? { status } : {}) }, signal),
  });
  if (!can('hrm.checklists.read')) return <div className="erp-page"><PageHeader title={t('ck.ob.title')} /><EmptyState title={t('ck.ob.denied')} /></div>;
  const items = list.data?.items ?? [];
  return (
    <div className="erp-page">
      <PageHeader title={t('ck.ob.title')} description={t('ck.ob.description')}
        actions={can('hrm.checklists.create') ? <Button variant="primary" isDisabled={!writable} onPress={() => setStarting(true)}>{t('ck.ob.start')}</Button> : undefined} />
      <div className="erp-stack">
        <SelectField label={t('ck.ob.filter.kind')} options={[{ id: 'all', label: t('ck.ob.filter.kind.all') }, { id: 'onboarding', label: t('ck.kind.onboarding') }, { id: 'offboarding', label: t('ck.kind.offboarding') }]} value={kind} onChange={setKind} />
        <SelectField label={t('ck.ob.filter.status')} options={[{ id: 'all', label: t('ck.ob.filter.status.all') }, ...STATUSES.map((s) => ({ id: s, label: t(`ck.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('ck.loadError')} message={refusal(list.error)} />}
        {list.data && (items.length === 0 ? <EmptyState title={t('ck.ob.empty')}>{t('ck.ob.empty.body')}</EmptyState> : (
          <ScrollRegion label={t('ck.ob.title')}>
            <table className="erp-table erp-pos-table">
              <thead><tr>
                <th scope="col">{t('ck.ob.col.employee')}</th><th scope="col">{t('ck.ob.col.kind')}</th><th scope="col">{t('ck.ob.col.template')}</th>
                <th scope="col">{t('ck.ob.col.status')}</th><th scope="col">{t('ck.ob.col.progress')}</th><th scope="col">{t('ck.ob.col.actions')}</th>
              </tr></thead>
              <tbody>{items.map((c) => (
                <tr key={c.id}>
                  <td><bdi>{c.employeeNo}</bdi></td>
                  <td>{t(`ck.kind.${c.kind}` as MessageKey)}</td>
                  <td><bdi>{c.templateCode}</bdi></td>
                  <td><StatusChip status={CHECKLIST_TONE[c.status]} label={t(`ck.status.${c.status}` as MessageKey)} /></td>
                  <td>{t('ck.ob.progress', { closed: c.progress.closed, total: c.progress.total })}{c.progress.overdue > 0 ? <> · <StatusChip status="blocked" label={t('ck.ob.late', { count: c.progress.overdue })} /></> : null}</td>
                  <td><Button variant="quiet" onPress={() => setOpened(c)}>{t('ck.ob.open')}</Button></td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>))}
      </div>
      {opened && <DetailDialog checklist={opened} onOpenChange={(open) => { if (!open) setOpened(null); }} />}
      {starting && <StartDialog onOpenChange={setStarting} />}
    </div>
  );
}

/** The tasks of one checklist: HR waives one with a reason, or cancels an open checklist. */
function DetailDialog({ checklist, onOpenChange }: { checklist: ChecklistRow; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [waiving, setWaiving] = useState<string | null>(null);
  const tasks = useQuery({ queryKey: [...TASKS_KEY, 'of', checklist.id], queryFn: ({ signal }) => checklistsApi.tasksOf(checklist.id, signal) });
  const cancel = useMutation({
    mutationFn: () => checklistsApi.cancel(checklist.id, checklist.rowVersion),
    onSuccess: async () => { toast.success(t('ck.ob.cancelled')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onOpenChange(false); },
    onError: (e) => toast.error(refusal(e)),
  });
  const items = tasks.data?.items ?? [];
  const waived = items.find((x) => x.id === waiving) ?? null;
  return (
    <Dialog title={t('ck.ob.detail', { no: checklist.employeeNo })} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        {checklist.status === 'open' && can('hrm.checklists.update') && <Button variant="quiet" isDisabled={!writable} isPending={cancel.isPending} onPress={() => cancel.mutate()}>{t('ck.ob.cancel')}</Button>}
        <Button variant="primary" onPress={close}>{t('ck.ob.close')}</Button>
      </>)}>
      {tasks.isPending && <Skeleton />}
      {tasks.isError && <Banner tone="danger" title={refusal(tasks.error)}>{null}</Banner>}
      {tasks.data && items.length === 0 && <p>{t('ck.ob.detail.empty')}</p>}
      {items.length > 0 && (
        <ScrollRegion label={t('ck.ob.detail.tasks')}>
          <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
            {items.map((x) => (
              <li key={x.id} className="erp-row erp-wrap">
                <strong><bdi>{textIn(x.title, lang)}</bdi></strong>
                <StatusChip status={TONE[x.status] ?? 'inactive'} label={t(`ck.status.${x.status}` as MessageKey)} />
                {x.overdue && <StatusChip status="blocked" label={t('ck.overdue')} />}
                {x.isClearance && <StatusChip status="on_hold" label={t('ck.clearance')} />}
                <span>{t(`ck.owner.${x.ownerKind}` as MessageKey)} · <bdi>{formatDate(`${x.dueDate}T12:00:00Z`, lang, timeZone, numbers)}</bdi></span>
                {x.notes && <span className="erp-muted">{x.notes}</span>}
                {x.status === 'pending' && checklist.status === 'open' && can('hrm.checklist_items.waive') && <Button variant="quiet" isDisabled={!writable} onPress={() => setWaiving(x.id)}>{t('ck.act.waive')}</Button>}
              </li>))}
          </ul>
        </ScrollRegion>)}
      {waived && <NoteDialog task={waived} mode="waive" onOpenChange={(open) => { if (!open) setWaiving(null); }} />}
    </Dialog>
  );
}

/** Starts an onboarding checklist for an employee found by number in the chosen company, from the first matching template or the one chosen. */
function StartDialog({ onOpenChange }: { onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [number, setNumber] = useState('');
  const [template, setTemplate] = useState('first');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company });
  const templates = useQuery({ queryKey: ['hrm', 'checklist-templates', 'onboarding'], queryFn: async ({ signal }) => (await checklistsApi.templates('onboarding', signal)).items });
  const wanted = number.trim();
  const employment = wanted === '' ? undefined : (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === wanted.toLowerCase());
  const unknown = wanted !== '' && people.data && !employment;
  const send = useMutation({
    mutationFn: () => checklistsApi.start(employment?.id ?? '', template === 'first' ? {} : { templateId: template }),
    onSuccess: async () => { toast.success(t('ck.start.ok')); await queryClient.invalidateQueries({ queryKey: LISTS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const companies = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  const choices = (templates.data ?? []).filter((x) => x.isActive && x.companyId === company).map((x) => ({ id: x.id, label: textIn(x.name, lang) || x.code }));
  return (
    <Dialog title={t('ck.start.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('ck.dialog.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !employment} onPress={() => send.mutate()}>{t('ck.start.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {companies.length > 1 && <SelectField label={t('ck.start.company')} options={companies} value={company} onChange={(id) => { setCompany(id); setTemplate('first'); }} />}
      <TextField label={t('ck.start.number')} help={t('ck.start.number.help')} isRequired value={number} onChange={setNumber} error={unknown ? t('ck.start.unknown', { number: wanted }) : null} />
      <SelectField label={t('ck.start.template')} options={[{ id: 'first', label: t('ck.start.template.first') }, ...choices]} value={template} onChange={setTemplate} error={field('templateId')} />
    </Dialog>
  );
}
