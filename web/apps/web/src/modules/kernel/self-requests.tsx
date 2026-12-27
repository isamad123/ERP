// "Sent for approval" (slice S1.95 item 1; FR-KRN-WFL-07; R-2901, R-2902, R-3000, R-3008): every request the person sent, of every document type, and the questions of its approvers with the box to answer them.
// The notice of a question opens `/sent-requests/<request>`: some documents have no page of their own, and no document's page shows a question. The server decides who may answer and when.
// What the person typed belongs to the page, not to the box: it stays until it was sent or they put it away, also when the question is gone meanwhile.
import { useRef, useState } from 'react';
import { Route, Routes, useParams } from 'react-router';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { MessageCircleQuestion } from 'lucide-react';
import { Banner, Button, CopyButton, EmptyState, Link, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, useToast, type Status } from '@erp/ui';
import { formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { sentRequests, type Question, type SentDetail, type SentRequest } from '../../api/self';
import { nameOf, type HistoryEntry, type Names } from '../../api/workflow';
import { usePageTitle } from '../../pages/errors';
import { useShell } from '../../shell/context';
import { HistoryRow } from './approvals-history';
import { Loaded, useSelfAnswer, useWhen } from './self-parts';
import './approvals.css';

const PATH = '/sent-requests';
const KEY = ['wf', 'sent'] as const;
const TONE: Record<string, Status> = { running: 'pending', returned: 'on_hold', approved: 'approved', rejected: 'rejected', cancelled: 'inactive' };
const FILTERS = ['open', 'approved', 'rejected', 'cancelled'] as const;
/** The server gives the newest requests of a list, never more than this. */
const MOST = 200;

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
function Waiting({ tasks }: { tasks: { stepKey: string; stepName: Names; overdue: boolean }[] }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  if (tasks.length === 0) return null;
  const steps = [...new Set(tasks.map((task) => nameOf(task.stepName, locale) || task.stepKey))].map((s) => isolate(s)).join(', ');
  return <span className="erp-muted">{t('self.sent.waitingFor', { steps })}{tasks.some((task) => task.overdue) && ` · ${t('self.sent.overdue')}`}</span>;
}

function SentList() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const when = useWhen();
  const [filter, setFilter] = useState<(typeof FILTERS)[number]>('open');
  usePageTitle(t('self.sent.title'));
  const list = useQuery({ queryKey: [...KEY, filter], queryFn: ({ signal }) => sentRequests.list(filter === 'open' ? undefined : filter, signal), refetchOnMount: 'always' });
  const full = (list.data?.length ?? 0) >= MOST;
  // A question about an older request than those in a full list is asked for on its own.
  const asked = useQuery({ queryKey: [...KEY, 'asked'], queryFn: ({ signal }) => sentRequests.asked(signal), enabled: full && filter === 'open', refetchOnMount: 'always' });
  const older = (items: SentRequest[]) => (full && filter === 'open' ? (asked.data ?? []).filter((r) => items.every((x) => x.id !== r.id)) : []);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('self.sent.title')} description={t('self.sent.description')} />
      <div className="erp-self-form">
        <SelectField label={t('self.sent.filter')} value={filter} onChange={(v) => setFilter(v as typeof filter)} options={FILTERS.map((id) => ({ id, label: t(id === 'open' ? 'self.sent.filter.open' : `self.sent.status.${id}`) }))} />
      </div>
      <Loaded query={list}>
        {(items) => (items.length === 0 ? <EmptyState title={t('self.sent.empty')}>{t(filter === 'open' ? 'self.sent.empty.open' : 'self.sent.empty.done')}</EmptyState> : (
          <>
            {full && <p className="erp-muted">{t('self.sent.newest', { count: formatInteger(MOST, numbers) })}</p>}
            <ul className="erp-self-list" aria-label={t('self.sent.title')}>
              {[...older(items), ...items].sort((a, b) => Number(b.questions.length > 0) - Number(a.questions.length > 0)).map((r) => (
                <li key={r.id}>
                  <div className="erp-self-main">
                    <Link href={`${PATH}/${r.id}`}><bdi>{nameOf(r.title, locale)}</bdi></Link>
                    <span className="erp-muted">{t('self.sent.sentOn', { date: when(r.startedAt) })}</span>
                    <Waiting tasks={r.currentTasks} />
                  </div>
                  <span className="erp-row erp-wrap">
                    {r.questions.length > 0 && <span className="erp-chip" data-tone="info"><MessageCircleQuestion size={14} aria-hidden="true" />{t('self.sent.question')}</span>}
                    <State status={r.status} />
                  </span>
                </li>
              ))}
            </ul>
          </>
        ))}
      </Loaded>
    </div>
  );
}

function SentRequestPage() {
  const { id = '' } = useParams();
  return <OneRequest key={id} id={id} />; // what was typed for one request never stands on another's page
}

/** The answer being written: its text and what the server said to it, or that nobody knows whether it arrived. */
interface Draft { text: string; refused: string | null }
const EMPTY: Draft = { text: '', refused: null };

function OneRequest({ id }: { id: string }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me } = useShell();
  const when = useWhen();
  const { refusal, unclear } = useSelfAnswer();
  const toast = useToast();
  const client = useQueryClient();
  const [draft, setDraft] = useState(EMPTY);
  const [pending, setPending] = useState(false);
  const oneKey = [...KEY, 'one', id];
  const detail = useQuery({ queryKey: oneKey, queryFn: ({ signal }) => sentRequests.detail(id, signal), retry: false, refetchOnMount: 'always' });
  const asked = useQuery({ queryKey: [...KEY, 'asked'], queryFn: ({ signal }) => sentRequests.asked(signal), refetchOnMount: 'always' });
  usePageTitle(t('self.sent.title'));
  const historyTitle = useRef<HTMLHeadingElement>(null);
  const name = detail.data ? nameOf(detail.data.request.title, locale) : t('self.sent.title');
  const back = [{ label: t('self.sent.title'), href: PATH }, { label: name }];
  // Somebody else's request is not answered here, even for a reader who may see it (an approver, an administrator).
  const gone = detail.data ? detail.data.request.requesterUserId !== me.userId : detail.error instanceof ApiProblem && [400, 404].includes(detail.error.status);
  if (gone) {
    return (
      <div className="erp-page">
        <PageHeader title={t('self.sent.title')} breadcrumbs={[{ label: t('self.sent.title'), href: PATH }, { label: t('self.sent.gone') }]} />
        <EmptyState title={t('self.sent.gone')} action={<Link href={PATH}>{t('self.sent.back')}</Link>}>{t('self.sent.gone.body')}</EmptyState>
      </div>
    );
  }
  const questions = asked.data?.find((r) => r.id === id)?.questions ?? [];
  const answers = (text: string) => (client.getQueryData<SentDetail>(oneKey)?.history ?? []).filter((h) => h.event === 'info_answered' && h.actorId === me.userId && h.details.answer === text).length;
  const arrived = (text: string) => {
    setDraft((d) => (d.text.trim() === text ? EMPTY : { ...EMPTY, text: d.text }));
    toast.success(t('self.sent.answer.done'));
    historyTitle.current?.focus(); // the box goes away: the keyboard goes on at the history, where the answer now stands
  };
  const send = async () => {
    const text = draft.text.trim();
    const before = answers(text);
    setPending(true);
    setDraft((d) => ({ ...d, refused: null }));
    let lost = false;
    try {
      await sentRequests.answer(id, text);
      arrived(text);
    } catch (e) {
      lost = unclear(e);
      setDraft((d) => ({ ...d, refused: refusal(e, t('self.unsure')) }));
    }
    // Whatever came back, the page shows what the server has now: the question may have been answered in another tab, or the request decided.
    await client.invalidateQueries({ queryKey: ['wf'] });
    setPending(false);
    if (lost && answers(text) > before) arrived(text); // no answer came, but the history now holds it
  };
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={name} breadcrumbs={back} />
      <Loaded query={detail}>
        {({ request, tasks, history }) => (
          <>
            <div className="erp-row erp-wrap">
              <State status={request.status} />
              <span className="erp-muted">{t('self.sent.sentOn', { date: when(request.startedAt) })}</span>
              <Waiting tasks={tasks.filter((x) => x.status === 'pending').map((x) => ({ ...x, overdue: !!x.dueAt && new Date(x.dueAt) <= new Date() }))} />
            </div>
            {request.status === 'returned' && <p>{t('self.sent.returned.help')}</p>}
            {request.status === 'running' && asked.isPending && <Skeleton lines={2} />}
            {request.status === 'running' && asked.isLoadingError && <Loaded query={asked}>{() => null}</Loaded>}
            {questions.length > 0 ? <Answer questions={questions} history={history} draft={draft} pending={pending} onType={(text) => setDraft((d) => ({ ...d, text }))} onSend={() => { void send(); }} />
              : asked.data && draft.text.trim() && !pending && (
                <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-unsent">
                  <h2 id="self-unsent">{t('self.sent.unsent')}</h2>
                  {draft.refused && <Banner tone="danger">{draft.refused}</Banner>}
                  <p>{t('self.sent.unsent.help')}</p>
                  <blockquote className="erp-self-question"><bdi>{draft.text}</bdi></blockquote>
                  <div className="erp-row erp-wrap"><CopyButton text={draft.text} /><Button onPress={() => setDraft(EMPTY)}>{t('common.close')}</Button></div>
                </section>
              )}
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

function Answer({ questions, history, draft, pending, onType, onSend }: { questions: Question[]; history: HistoryEntry[]; draft: Draft; pending: boolean; onType: (text: string) => void; onSend: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const when = useWhen();
  const [needed, setNeeded] = useState(false);
  const names = new Map(history.filter((h) => h.actorId && h.actorName).map((h) => [h.actorId, h.actorName as string]));
  const count = questions.length;
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-questions">
      <h2 id="self-questions">{t('self.sent.questions', { count })}</h2>
      {questions.map((q) => {
        const name = q.askedBy ? names.get(q.askedBy) : undefined;
        return (
          <figure key={q.taskId} className="erp-stack erp-self-question">
            <blockquote className="erp-self-question"><bdi>{q.question || t('self.sent.noText')}</bdi></blockquote>
            <figcaption className="erp-muted">{name ? t('self.sent.askedBy', { name: isolate(name), date: when(q.askedAt) }) : t('self.sent.askedAt', { date: when(q.askedAt) })}</figcaption>
          </figure>
        );
      })}
      {draft.refused && <Banner tone="danger">{draft.refused}</Banner>}
      <TextAreaField label={t('self.sent.answer')} help={t(count > 1 ? 'self.sent.answer.many' : 'self.sent.answer.one')} value={draft.text} onChange={(v) => { onType(v); setNeeded(false); }} isRequired
        error={needed ? t('self.sent.answer.needed') : null} maxLength={2000} isDisabled={!writable} />
      <div><Button variant="primary" isPending={pending} isDisabled={!writable} onPress={() => { if (draft.text.trim()) onSend(); else setNeeded(true); }}>{t('self.sent.answer.send')}</Button></div>
    </section>
  );
}
