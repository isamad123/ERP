// "Sent for approval" (slice S1.95 item 1; FR-KRN-WFL-07; R-2901, R-2902): every request the person sent, of every document type, and the questions of its approvers with the box to answer them.
// The notice of a question opens `/sent-requests/<request>`: some documents have no page of their own, and no document's page shows a question. The server decides who may answer and when.
import { useRef, useState } from 'react';
import { Route, Routes, useParams } from 'react-router';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { MessageCircleQuestion } from 'lucide-react';
import { Button, EmptyState, Link, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { sentRequests, type SentRequest } from '../../api/self';
import { nameOf, type HistoryEntry } from '../../api/workflow';
import { usePageTitle } from '../../pages/errors';
import { useShell } from '../../shell/context';
import { HistoryRow } from './approvals-history';
import { Loaded, useSelfRefusal, useWhen } from './self-parts';
import './approvals.css';

const PATH = '/sent-requests';
const KEY = ['wf', 'sent'] as const;
const TONE: Record<string, Status> = { running: 'pending', returned: 'on_hold', approved: 'approved', rejected: 'rejected', cancelled: 'inactive' };
const FILTERS = ['open', 'approved', 'rejected', 'cancelled'] as const;

export default function SentRequestsScreen() {
  return (
    <Routes>
      <Route index element={<SentList />} />
      <Route path=":id" element={<SentRequestPage />} />
    </Routes>
  );
}

function State({ status }: { status: string }) {
  const { t } = useText();
  return <StatusChip status={TONE[status] ?? 'info'} label={TONE[status] ? t(`self.sent.status.${status}` as MessageKey) : status} />;
}

/** Whom it waits for: the steps now open, never a person's name (the server names none here). */
function Waiting({ request }: { request: SentRequest }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  if (request.currentTasks.length === 0) return null;
  const steps = [...new Set(request.currentTasks.map((task) => nameOf(task.stepName, locale) || task.stepKey))].map((s) => isolate(s)).join(', ');
  return <span className="erp-muted">{t('self.sent.waitingFor', { steps })}{request.currentTasks.some((task) => task.overdue) && ` · ${t('self.sent.overdue')}`}</span>;
}

function SentList() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const when = useWhen();
  const [filter, setFilter] = useState<(typeof FILTERS)[number]>('open');
  usePageTitle(t('self.sent.title'));
  const list = useQuery({ queryKey: [...KEY, filter], queryFn: ({ signal }) => sentRequests.list(filter === 'open' ? undefined : filter, signal), refetchOnMount: 'always' });
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('self.sent.title')} description={t('self.sent.description')} />
      <div className="erp-self-form">
        <SelectField label={t('self.sent.filter')} value={filter} onChange={(v) => setFilter(v as typeof filter)} options={FILTERS.map((id) => ({ id, label: t(`self.sent.filter.${id}`) }))} />
      </div>
      <Loaded query={list}>
        {(items) => (items.length === 0 ? <EmptyState title={t('self.sent.empty')}>{t(filter === 'open' ? 'self.sent.empty.open' : 'self.sent.empty.done')}</EmptyState> : (
          <ul className="erp-self-list" aria-label={t('self.sent.title')}>
            {[...items].sort((a, b) => Number(b.questions.length > 0) - Number(a.questions.length > 0)).map((r) => (
              <li key={r.id}>
                <div className="erp-self-main">
                  <Link href={`${PATH}/${r.id}`}><bdi>{nameOf(r.title, locale)}</bdi></Link>
                  <span className="erp-muted">{t('self.sent.sentOn', { date: when(r.startedAt) })}</span>
                  <Waiting request={r} />
                </div>
                <span className="erp-row erp-wrap">
                  {r.questions.length > 0 && <span className="erp-chip" data-tone="info"><MessageCircleQuestion size={14} aria-hidden="true" />{t('self.sent.question')}</span>}
                  <State status={r.status} />
                </span>
              </li>
            ))}
          </ul>
        ))}
      </Loaded>
    </div>
  );
}

function SentRequestPage() {
  const { t } = useText();
  const { id = '' } = useParams();
  const { locale } = useLocaleSettings();
  const { me } = useShell();
  const when = useWhen();
  const detail = useQuery({ queryKey: [...KEY, 'one', id], queryFn: ({ signal }) => sentRequests.detail(id, signal), retry: false, refetchOnMount: 'always' });
  // The open requests name the questions that wait; a finished one is not among them and has none.
  const open = useQuery({ queryKey: [...KEY, 'open'], queryFn: ({ signal }) => sentRequests.list(undefined, signal), refetchOnMount: 'always' });
  usePageTitle(t('self.sent.title'));
  const historyTitle = useRef<HTMLHeadingElement>(null);
  const name = detail.data ? nameOf(detail.data.request.title, locale) : t('self.sent.title');
  const back = [{ label: t('self.sent.title'), href: PATH }, { label: name }];
  // Somebody else's request is not answered here, even for a reader who may see it (an approver, an administrator).
  const gone = (detail.error instanceof ApiProblem && [400, 404].includes(detail.error.status)) || (detail.data && detail.data.request.requesterUserId !== me.userId);
  if (gone) {
    return (
      <div className="erp-page">
        <PageHeader title={t('self.sent.title')} breadcrumbs={[{ label: t('self.sent.title'), href: PATH }, { label: t('self.sent.gone') }]} />
        <EmptyState title={t('self.sent.gone')} action={<Link href={PATH}>{t('self.sent.back')}</Link>}>{t('self.sent.gone.body')}</EmptyState>
      </div>
    );
  }
  const mine = open.data?.find((r) => r.id === id);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={name} breadcrumbs={back} />
      <Loaded query={detail}>
        {({ request, history }) => (
          <>
            <div className="erp-row erp-wrap">
              <State status={request.status} />
              <span className="erp-muted">{t('self.sent.sentOn', { date: when(request.startedAt) })}</span>
              {mine && <Waiting request={mine} />}
            </div>
            {request.status === 'returned' && <p>{t('self.sent.returned.help')}</p>}
            {request.status === 'running' && open.isPending && <Skeleton lines={2} />}
            {request.status === 'running' && open.isError && <Loaded query={open}>{() => null}</Loaded>}
            {mine && mine.questions.length > 0 && <Answer request={mine} history={history} onAnswered={() => historyTitle.current?.focus()} />}
            <div><Link href={request.link}>{t('self.sent.open')}</Link></div>
            <section className="erp-stack" aria-labelledby="self-history">
              <h2 id="self-history" ref={historyTitle} tabIndex={-1}>{t('self.sent.history')}</h2>
              <ol className="erp-history">{history.map((h) => <HistoryRow key={h.id} entry={h} />)}</ol>
            </section>
          </>
        )}
      </Loaded>
    </div>
  );
}

function Answer({ request, history, onAnswered }: { request: SentRequest; history: HistoryEntry[]; onAnswered: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const when = useWhen();
  const refusal = useSelfRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const [text, setText] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const names = new Map(history.filter((h) => h.actorId && h.actorName).map((h) => [h.actorId, h.actorName as string]));
  const count = request.questions.length;
  const send = async () => {
    const answer = text.trim();
    if (!answer) return setError(t('self.sent.answer.needed'));
    setPending(true);
    setError(null);
    try {
      await sentRequests.answer(request.id, answer);
      setText('');
      toast.success(t('self.sent.answer.done'));
      onAnswered(); // the box goes away: the keyboard goes on at the history, where the answer now stands
    } catch (e) {
      setError(refusal(e));
    } finally {
      setPending(false);
      // Whatever came back, the page shows what the server has now: the question may have been answered in another tab, or the request decided.
      await client.invalidateQueries({ queryKey: ['wf'] });
    }
  };
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-questions">
      <h2 id="self-questions">{t('self.sent.questions', { count })}</h2>
      {request.questions.map((q) => {
        const name = q.askedBy ? names.get(q.askedBy) : undefined;
        return (
          <figure key={q.taskId} className="erp-stack erp-self-question">
            <blockquote className="erp-self-question"><bdi>{q.question || t('self.sent.noText')}</bdi></blockquote>
            <figcaption className="erp-muted">{name ? t('self.sent.askedBy', { name: isolate(name), date: when(q.askedAt) }) : t('self.sent.askedAt', { date: when(q.askedAt) })}</figcaption>
          </figure>
        );
      })}
      <TextAreaField label={t('self.sent.answer')} help={t(count > 1 ? 'self.sent.answer.many' : 'self.sent.answer.one')} value={text} onChange={(v) => { setText(v); setError(null); }} isRequired error={error} maxLength={2000} isDisabled={!writable} />
      <div><Button variant="primary" isPending={pending} isDisabled={!writable} onPress={() => { void send(); }}>{t('self.sent.answer.send')}</Button></div>
    </section>
  );
}
