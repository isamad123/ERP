// "My checklist tasks" (slice S1.25a Build item 3; FR-HRM-ONB-01, ONB-04): every owner's onboarding and offboarding tasks (the line manager's, the employee's own, a department's) and the
// unclaimed tasks of the roles the person holds. A task is taken (first to take it keeps it), done, or marked not applicable with a note. The server decides who may do what; a task that is
// not the person's is simply not listed. What a task of one's own asks for (a form, a paper, a policy, bank details) is opened from here, the exit form of somebody who leaves included (G30,
// FR-HRM-ONB-05); "Mark done" is offered once the server finds it there.
import { useState } from 'react';
import { Link, useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { checklistsApi, type Task } from '../../api/checklists';
import { useShell } from '../../shell/context';
import { textIn } from './checklists-model';
import './checklists-messages';

export const TASKS_KEY = ['hrm', 'checklist-tasks'] as const;
export const TONE: Record<string, Status> = { pending: 'pending', done: 'approved', not_applicable: 'inactive', waived: 'on_hold' };

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('ck.error.network') : server(error.key) ?? t('ck.error.generic');
    return t('ck.error.generic');
  };
}

/** Where the person does what an action kind asks for (forms and surveys are started by the button itself). */
const WHERE: Record<string, string> = { document: '/me/documents', policy: '/me/letters', bank_details: '/me/profile' };

/** Opens what a task of one's own asks for and that is not there yet. */
export function ActionButton({ id, kind }: { id: string; kind: string }) {
  const { t } = useText();
  const { writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useRefusal();
  const start = useMutation({ mutationFn: () => checklistsApi.startForm(id), onSuccess: (r) => navigate(`/people/forms/responses/${r.responseId}`), onError: (e) => toast.error(refusal(e)) });
  const link = WHERE[kind];
  if (link) return <Button variant="secondary" onPress={() => navigate(link)}>{t('ck.pre.goDo')}</Button>;
  if (kind !== 'form' && kind !== 'survey') return null;
  return <Button variant="secondary" isPending={start.isPending} isDisabled={!writable} onPress={() => start.mutate()}>{t('ck.pre.openForm')}</Button>;
}

export default function MyTasksScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  useDocumentTitle(t('ck.my.title'));
  const [openOnly, setOpenOnly] = useState(true);
  const [marking, setMarking] = useState<Task | null>(null);
  const list = useQuery({ queryKey: [...TASKS_KEY, 'mine'], queryFn: ({ signal }) => checklistsApi.myTasks(signal) });
  const refresh = () => queryClient.invalidateQueries({ queryKey: TASKS_KEY });
  const claim = useMutation({ mutationFn: (x: Task) => checklistsApi.claim(x.id), onSuccess: async () => { toast.success(t('ck.claimed')); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  const done = useMutation({ mutationFn: (x: Task) => checklistsApi.done(x.id, x.rowVersion), onSuccess: async () => { toast.success(t('ck.doneOk')); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  if (!can('hrm.checklist_items.read')) return <div className="erp-page"><PageHeader title={t('ck.my.title')} /><EmptyState title={t('ck.my.denied')} /></div>;
  const date = (d: string) => <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi>;
  const items = (list.data?.items ?? []).filter((x) => !openOnly || x.status === 'pending');
  const canWork = can('hrm.checklist_items.update') && writable;
  return (
    <div className="erp-page">
      <PageHeader title={t('ck.my.title')} description={t('ck.my.description')} />
      <div className="erp-stack">
        <Link to="/me/preboarding">{t('ck.pre.link')}</Link>
        <CheckboxField label={t('ck.my.openOnly')} isSelected={openOnly} onChange={setOpenOnly} />
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('ck.loadError')} message={refusal(list.error)} />}
        {list.data && items.length === 0 && <EmptyState title={t('ck.my.empty')}>{t('ck.my.empty.body')}</EmptyState>}
        {items.length > 0 && (
          <ScrollRegion label={t('ck.my.region')}>
            <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
              {items.map((x) => (
                <li key={x.id} className="erp-card erp-stack" aria-label={textIn(x.title, lang)}>
                  <div className="erp-row erp-wrap">
                    <strong><bdi>{textIn(x.title, lang)}</bdi></strong>
                    <StatusChip status={TONE[x.status] ?? 'inactive'} label={t(`ck.status.${x.status}` as MessageKey)} />
                    {x.overdue && <StatusChip status="blocked" label={t('ck.overdue')} />}
                    {x.isClearance && <StatusChip status="on_hold" label={t('ck.clearance')} />}
                  </div>
                  <span>{t('ck.task.employee', { no: x.employeeNo })} · {t(`ck.kind.${x.kind}` as MessageKey)} · {t('ck.task.due', { date: '' })}{date(x.dueDate)}</span>
                  {x.unclaimed && <span className="erp-muted">{t('ck.task.unclaimed')}</span>}
                  {x.actionKind && <span>{t(`ck.action.${x.actionKind}` as MessageKey)}{typeof x.actionDone === 'boolean' ? ` (${t(x.actionDone ? 'ck.pre.actionDone' : 'ck.pre.actionOpen')})` : ''}</span>}
                  {x.notes && <span>{t('ck.task.note', { note: x.notes })}</span>}
                  {x.status === 'pending' && (
                    <div className="erp-row erp-wrap">
                      {x.unclaimed && <Button variant="secondary" isDisabled={!canWork || claim.isPending} onPress={() => claim.mutate(x)}>{t('ck.act.claim')}</Button>}
                      {x.actionDone === false && x.actionKind
                        ? <ActionButton id={x.id} kind={x.actionKind} />
                        : <Button variant="primary" isDisabled={!canWork || done.isPending} onPress={() => done.mutate(x)}>{t('ck.act.done')}</Button>}
                      <Button variant="quiet" isDisabled={!canWork} onPress={() => setMarking(x)}>{t('ck.act.na')}</Button>
                    </div>
                  )}
                </li>))}
            </ul>
          </ScrollRegion>)}
      </div>
      {marking && <NoteDialog task={marking} mode="na" onOpenChange={(open) => { if (!open) setMarking(null); }} />}
    </div>
  );
}

/** Asks for the note that "not applicable" and "waive" need; the server refuses an empty one too. */
export function NoteDialog({ task, mode, onOpenChange }: { task: Task; mode: 'na' | 'waive'; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => (mode === 'na' ? checklistsApi.notApplicable(task.id, task.rowVersion, note.trim()) : checklistsApi.waive(task.id, task.rowVersion, note.trim())),
    onSuccess: async () => { toast.success(t(mode === 'na' ? 'ck.naOk' : 'ck.waivedOk')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = problem?.fieldErrors.note?.[0];
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t(mode === 'na' ? 'ck.na.title' : 'ck.waive.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || note.trim() === ''} onPress={() => send.mutate()}>{t(mode === 'na' ? 'ck.na.send' : 'ck.waive.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <p><bdi>{task.title.en ?? Object.values(task.title)[0] ?? ''}</bdi></p>
      <TextAreaField label={t(mode === 'na' ? 'ck.na.note' : 'ck.waive.note')} help={t('ck.note.seen')} isRequired value={note} onChange={setNote} maxLength={1000} error={field ? server(field) ?? field : null} />
    </Dialog>
  );
}
