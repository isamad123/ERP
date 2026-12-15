// "Before your first day" and "New colleagues I look after" (slice S1.73b; FR-HRM-ONB-02, ONB-10): a new hire's own onboarding tasks with what each one asks for (a paper, a policy to accept,
// bank details, a form or survey, a check-in) and whether it is really done, the buddy, and, for a buddy, the new colleagues with counts and dates only. The server decides what is shown and
// refuses a task whose action is not done; a refusal is shown in the server's words.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { checklistsApi, type PreboardingItem, type Preboarding } from '../../api/checklists';
import { useShell } from '../../shell/context';
import { textIn } from './checklists-model';
import { TONE, useRefusal } from './my-tasks';
import './checklists-messages';

const KEY = ['hrm', 'preboarding'] as const;
/** Where the person does what an action kind asks for (forms and surveys are started by the page itself). */
const WHERE: Record<string, string> = { document: '/me/documents', policy: '/me/letters', bank_details: '/me/profile' };

export default function PreboardingScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  useDocumentTitle(t('ck.pre.title'));
  const page = useQuery({ queryKey: KEY, queryFn: ({ signal }) => checklistsApi.preboarding(signal), enabled: can('hrm.checklist_items.read') });
  const buddies = useQuery({ queryKey: [...KEY, 'buddies'], queryFn: ({ signal }) => checklistsApi.myBuddies(signal), enabled: can('hrm.onboarding_buddies.read_own') });
  const done = useMutation({
    mutationFn: (x: PreboardingItem) => checklistsApi.done(x.id, x.rowVersion),
    onSuccess: async () => { toast.success(t('ck.doneOk')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const open = useMutation({
    mutationFn: (x: PreboardingItem) => checklistsApi.startForm(x.id),
    onSuccess: (r) => navigate(`/people/forms/responses/${r.responseId}`),
    onError: (e) => toast.error(e instanceof ApiProblem ? refusal(e) : t('ck.error.generic')),
  });
  if (!can('hrm.checklist_items.read')) return <div className="erp-page"><PageHeader title={t('ck.pre.title')} /><EmptyState title={t('ck.my.denied')} /></div>;
  const date = (d: string) => <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi>;
  const employments = page.data?.employments ?? [];
  const mine = buddies.data?.items ?? [];

  const card = (e: Preboarding) => (
    <section key={e.employmentId} className="erp-card erp-stack" aria-label={e.employeeNo}>
      <div className="erp-row erp-wrap">
        <strong><bdi>{e.employeeNo}</bdi></strong>
        <span>{e.daysToJoining > 0 ? t('ck.pre.daysToGo', { days: e.daysToJoining }) : t('ck.pre.joined', { date: formatDate(`${e.joiningDate}T12:00:00Z`, lang, timeZone, numbers) })}</span>
        <span>{t('ck.pre.progress', { closed: e.progress.closed, total: e.progress.total })}</span>
      </div>
      <p>{e.buddy ? t('ck.pre.buddy', { name: e.buddy.name, no: e.buddy.employeeNo }) : t('ck.pre.noBuddy')}</p>
      <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
        {e.items.map((x) => {
          const link = x.actionKind ? WHERE[x.actionKind] : undefined;
          const asks = x.actionKind === 'form' || x.actionKind === 'survey';
          return (
            <li key={x.id} className="erp-card erp-stack" aria-label={textIn(x.title, lang)}>
              <div className="erp-row erp-wrap">
                <strong><bdi>{textIn(x.title, lang)}</bdi></strong>
                <StatusChip status={TONE[x.status] ?? 'inactive'} label={t(`ck.status.${x.status}` as MessageKey)} />
                {x.overdue && <StatusChip status="rejected" label={t('ck.overdue')} />}
              </div>
              <div>{t('ck.task.due', { date: formatDate(`${x.dueDate}T12:00:00Z`, lang, timeZone, numbers) })}</div>
              {x.actionKind && <div>{t(`ck.action.${x.actionKind}` as MessageKey)}{x.actionDone === null ? '' : ` — ${x.actionDone ? t('ck.pre.actionDone') : t('ck.pre.actionOpen')}`}</div>}
              {x.status === 'pending' && (
                <div className="erp-row erp-wrap">
                  {link && !x.actionDone && <Button variant="secondary" onPress={() => navigate(link)}>{t('ck.pre.goDo')}</Button>}
                  {asks && !x.actionDone && <Button variant="secondary" isPending={open.isPending} onPress={() => open.mutate(x)}>{t('ck.pre.openForm')}</Button>}
                  {can('hrm.checklist_items.update') && (x.actionDone !== false) && <Button variant="primary" isPending={done.isPending} onPress={() => done.mutate(x)}>{t('ck.act.done')}</Button>}
                </div>
              )}
            </li>
          );
        })}
      </ul>
    </section>
  );

  return (
    <div className="erp-page">
      <PageHeader title={t('ck.pre.title')} description={t('ck.pre.description')} />
      <div className="erp-stack">
        {page.isPending && <Skeleton />}
        {page.isError && <ErrorPanel title={t('ck.loadError')} message={refusal(page.error)} />}
        {page.data && employments.length === 0 && <EmptyState title={t('ck.pre.empty')}>{t('ck.pre.empty.body')}</EmptyState>}
        {employments.map(card)}
        {mine.length > 0 && (
          <section className="erp-stack" aria-label={t('ck.pre.buddyOf')}>
            <h2>{t('ck.pre.buddyOf')}</h2>
            {mine.map((b) => (
              <div key={b.employmentId} className="erp-card erp-row erp-wrap">
                <strong><bdi>{b.name}</bdi></strong>
                <bdi>{b.employeeNo}</bdi>
                <span>{t('ck.pre.joins', { date: formatDate(`${b.joiningDate}T12:00:00Z`, lang, timeZone, numbers) })}</span>
                <span>{t('ck.pre.counts', { open: b.openItems, overdue: b.overdueItems })}</span>
                {b.nextDue && <span>{t('ck.pre.nextDue')} {date(b.nextDue)}</span>}
              </div>
            ))}
          </section>
        )}
        {buddies.isError && <Banner tone="warning">{refusal(buddies.error)}</Banner>}
      </div>
    </div>
  );
}
