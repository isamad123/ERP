// A person's review page (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): who reviews the person (named kinds list the reviewers; anonymous kinds show only counts, and nobody can look up a rater),
// the proposed peers waiting for a decision, adding a reviewer, and the results. This is also where the approvals inbox links a review sign-off.
import { useState, type ReactNode } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextAreaField, useToast, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { reviewsApi, type ParticipantReviews, type Proposal } from '../../api/reviews';
import type { ReviewType } from '../../api/performance';
import { talentApi } from '../../api/talent';
import { useShell } from '../../shell/context';
import { EmploymentPicker } from './performance-pickers';
import { ParticipantChip, isForbidden, isMissing, useFigure, usePerfMessage, usePerfRefusal, useWhen } from './performance-parts';
import { ResultsPanel } from './reviews-results';
import { REVIEWS, StatusWord, Who, useCycleList, useHeldBack, useTypeText } from './reviews-parts';
import { PersonPicker } from './talent-parts';
import './reviews.css';
import './reviews-messages';

export function ParticipantPage() {
  const { participantId = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const message = usePerfMessage();
  const allowed = can('hrm.review_participants.read');
  useDocumentTitle(t('rev.person.title'));
  const results = useQuery({ queryKey: ['hrm', 'reviews', 'results', participantId], queryFn: ({ signal }) => reviewsApi.results(participantId, signal), enabled: allowed && participantId !== '' });
  const reviewers = useQuery({ queryKey: ['hrm', 'reviews', 'reviewers', participantId], queryFn: ({ signal }) => reviewsApi.reviewers(participantId, signal), enabled: allowed && participantId !== '' });
  const back = <Button variant="secondary" onPress={() => { void navigate(REVIEWS); }}>{t('rev.back')}</Button>;
  const heading = <PageHeader title={t('rev.person.title')} actions={back} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  const missing = isMissing(results.error) && isMissing(reviewers.error);
  if (missing) return <div className="erp-page">{heading}<EmptyState title={t('rev.rate.notFound')}>{t('rev.person.notFound.body')}</EmptyState></div>;
  const subject = results.data?.subject;
  return (
    <div className="erp-page">
      <PageHeader title={subject ? t('rev.person.titleFor', { person: `${subject.employeeNo ?? ''} ${subject.name ?? ''}`.trim() }) : t('rev.person.title')}
        description={results.data?.cycle.name ? t('rev.person.cycle', { cycle: results.data.cycle.name }) : undefined}
        actions={back} />
      <div className="erp-stack">
        {results.data && <p className="erp-row erp-wrap"><ParticipantChip status={results.data.status} /></p>}
        {results.isPending && <Skeleton lines={5} />}
        {results.isError && (isForbidden(results.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('rev.results.error')} message={message(results.error)} action={<Button onPress={() => { void results.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {results.data && <ResultsPanel results={results.data} />}
        {reviewers.isPending && <Skeleton lines={4} />}
        {reviewers.isError && (isForbidden(reviewers.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('rev.reviewers.error')} message={message(reviewers.error)} action={<Button onPress={() => { void reviewers.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {reviewers.data && <ReviewerPanel data={reviewers.data} />}
      </div>
    </div>
  );
}

function ReviewerPanel({ data }: { data: ParticipantReviews }) {
  const { t } = useText();
  const { writable } = useShell();
  const typeText = useTypeText();
  const figure = useFigure();
  const heldBack = useHeldBack();
  const when = useWhen();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const [stopping, setStopping] = useState<ReviewType | null>(null);
  const [rejecting, setRejecting] = useState<Proposal | null>(null);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] });
  const decide = useMutation({
    mutationFn: (v: { id: string; approve: boolean }) => reviewsApi.decide(v.id, v.approve),
    onSuccess: async (_a, v) => { setProblem(null); toast.success(t(v.approve ? 'rev.reviewers.approved' : 'rev.reviewers.rejected')); await refresh(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  // It cannot be taken back, so without a clear answer it is "not known", and the page is read again before the next press (R-3585).
  const ending = useChange(useAnswerWords(t('perf.error.generic')), refresh);
  /** One request by its id, or all that is open of an anonymous kind. */
  const cancel = (what: string) => ending.run(() => (what === stopping ? reviewsApi.stopAsking(data.participantId, what as ReviewType) : reviewsApi.cancel(what)),
    async () => { toast.success(t('rev.reviewers.cancelled')); setStopping(null); await refresh(); });
  const manage = writable && data.canManage;
  return (
    <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-reviewers">
      <h2 id="erp-rev-reviewers">{t('rev.reviewers.title')}</h2>
      <p className="erp-small erp-muted">{t('rev.reviewers.help')}</p>
      {!stopping && (problem ?? ending.problem) && <Banner tone="danger">{problem ?? ending.problem}</Banner>}
      {data.groups.length === 0 && <p className="erp-muted">{t('rev.reviewers.none')}</p>}
      {data.groups.map((g, i) => (
        <section key={`${g.reviewType}-${i}`} className="erp-stack" aria-label={typeText(g.reviewType)}>
          <h3>{typeText(g.reviewType)}</h3>
          {g.anonymous ? (
            <>
              {g.invited !== null && <p>{t('rev.reviewers.invited', { count: figure(g.invited) })}</p>}
              {g.answered !== null
                ? <p>{t('rev.reviewers.answered', { count: figure(g.answered) })}</p>
                : <p className="erp-muted">{heldBack(g)}</p>}
              {manage && g.waiting && <div className="erp-row"><Button variant="secondary" onPress={() => { ending.clear(); setStopping(g.reviewType); }}>{t('rev.stop')}</Button></div>}
            </>
          ) : (
            <>
              {g.reviewers.length === 0 && <p className="erp-muted">{t('rev.reviewers.noneInGroup')}</p>}
              <ul className="erp-rev-list" aria-label={typeText(g.reviewType)}>
                {g.reviewers.map((r) => (
                  <li key={r.assignmentId}>
                    <Who person={r} /><StatusWord status={r.status} />
                    {r.dueDate && <span className="erp-small erp-muted">{t('perf.goal.due', { date: when.day(r.dueDate) })}</span>}
                    {manage && (r.status === 'pending' || r.status === 'proposed') && (
                      <Button variant="quiet" aria-label={t('rev.reviewers.cancelFor', { person: `${r.employeeNo ?? ''} ${r.name ?? ''}`.trim() })}
                        isDisabled={ending.busy} onPress={() => cancel(r.assignmentId)}>{t('perf.cancel')}</Button>)}
                  </li>))}
              </ul>
            </>)}
        </section>))}
      {data.proposals.length > 0 && (
        <section className="erp-stack" aria-label={t('rev.proposals.title')}>
          <h3>{t('rev.proposals.title')}</h3>
          <ul className="erp-rev-list">
            {data.proposals.map((p) => {
              const who = `${p.employeeNo ?? ''} ${p.name ?? ''}`.trim();
              return (
                <li key={p.assignmentId}>
                  <Who person={p} /><span className="erp-muted">{typeText(p.reviewType)}</span>
                  {manage && <>
                    <Button variant="primary" aria-label={t('rev.proposals.approveFor', { person: who })} isPending={decide.isPending && decide.variables?.id === p.assignmentId}
                      onPress={() => decide.mutate({ id: p.assignmentId, approve: true })}>{t('rev.proposals.approve')}</Button>
                    <Button variant="secondary" aria-label={t('rev.proposals.rejectFor', { person: who })} onPress={() => setRejecting(p)}>{t('rev.proposals.reject')}</Button>
                    <Button variant="quiet" aria-label={t('rev.reviewers.cancelFor', { person: who })} isDisabled={ending.busy} onPress={() => cancel(p.assignmentId)}>{t('perf.cancel')}</Button>
                  </>}
                </li>);
            })}
          </ul>
        </section>)}
      {writable && (data.canManage || data.canPropose) && <AddReviewer data={data} manage={data.canManage} />}
      {/* Peers are never named, so all that is open of the kind ends together, and nobody learns how many that were (R-3571). */}
      {stopping && (
        <Dialog title={t('rev.stop')} isOpen onOpenChange={(o) => { if (!o && !ending.busy) setStopping(null); }}
          actions={(close) => <>
            <Button variant="quiet" isDisabled={ending.busy} onPress={close}>{t('perf.cancel')}</Button>
            <Button variant="danger" isPending={ending.busy} onPress={() => cancel(stopping)}>{t('rev.stop')}</Button>
          </>}>
          {ending.problem && <Banner tone="danger">{ending.problem}</Banner>}
          <p>{t('rev.stop.body')}</p>
        </Dialog>)}
      {rejecting && <RejectDialog proposal={rejecting} onClose={() => setRejecting(null)} onDone={() => { setRejecting(null); void refresh(); }} />}
    </section>
  );
}

function AddReviewer({ data, manage }: { data: ParticipantReviews; manage: boolean }) {
  const { t } = useText();
  const { activeCompany, can, me } = useShell();
  const typeText = useTypeText();
  const message = usePerfMessage();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const { sorted } = useCycleList(true);
  // The kinds of the round, without one whose combined result is shown: nobody else is asked for it (R-3557).
  const kinds = data.groups.filter((g) => g.reviewType !== 'self' && !(g.anonymous && g.complete)).map((g) => g.reviewType);
  const [chosen, setType] = useState<ReviewType>('peer');
  const type = kinds.find((k) => k === chosen) ?? kinds[0];
  const [person, setPerson] = useState<Option | null>(null);
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [round, setRound] = useState(0);
  const companyId = sorted.find((c) => c.id === data.cycle.id)?.companyId ?? activeCompany?.id ?? me.defaultCompanyId ?? '';
  const add = useMutation({
    mutationFn: () => reviewsApi.addReviewer(data.participantId, { reviewType: type as ReviewType, reviewerEmploymentId: (person as Option).id }),
    onSuccess: async () => {
      setProblem(null); setPerson(null); setTried(false); setRound((n) => n + 1);
      toast.success(t(manage ? 'rev.add.done' : 'rev.add.proposed'));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] });
    },
    onError: (e) => setProblem(refusal(e).message),
  });
  // HR finds everybody of the company in its own list. Everybody else reads only their own record or team there, so they look a colleague up as for feedback, by the rule of the staff directory, while the company keeps one (G33, R-3270).
  const hr = can('hrm.review_cycles.manage');
  const directory = useQuery({ queryKey: ['hrm', 'directory', 'open'], enabled: !hr, retry: false, queryFn: async ({ signal }) => {
    try { return (await talentApi.colleagues('', signal)).enabled === true; } catch (e) { if (isForbidden(e)) return false; throw e; }
  } });
  const colleagues = directory.data === true;
  const missing = tried && !person ? t('rev.add.needPerson') : null;
  const title = manage ? t('rev.add.title') : t('rev.add.proposeTitle');
  const framed = (body: ReactNode) => <section className="erp-stack" aria-label={title}><h3>{title}</h3>{body}</section>;
  if (!type) return null;
  if (!hr && directory.isPending) return framed(<Skeleton lines={2} />);
  if (!hr && directory.isError) return framed(<ErrorPanel title={t('rev.add.lookupError')} message={message(directory.error)} action={<Button onPress={() => { void directory.refetch(); }}>{t('perf.retry')}</Button>} />);
  if (!manage && !colleagues) return framed(<p>{t('rev.add.noDirectory')}</p>);
  return framed(
    <>
      {!manage && <p className="erp-small erp-muted">{t('rev.add.proposeHelp')}</p>}
      {problem && <Banner tone="danger">{problem}</Banner>}
      <div className="erp-perf-fields">
        {manage && <SelectField label={t('rev.col.type')} value={type} onChange={(id) => setType(id as ReviewType)} options={kinds.map((x) => ({ id: x, label: typeText(x) }))} />}
        {colleagues ? <PersonPicker key={round} from="colleagues" label={t('rev.add.person')} isRequired value={person} onChange={setPerson} error={missing} />
          : <EmploymentPicker key={round} companyId={companyId} label={t('rev.add.person')} isRequired value={person} onChange={setPerson} error={missing} />}
      </div>
      <div className="erp-row">
        <Button variant="primary" isPending={add.isPending} onPress={() => { setTried(true); if (!person) return; setProblem(null); add.mutate(); }}>{manage ? t('rev.add.confirm') : t('rev.add.proposeConfirm')}</Button>
      </div>
    </>,
  );
}

function RejectDialog({ proposal, onClose, onDone }: { proposal: Proposal; onClose: () => void; onDone: () => void }) {
  const { t } = useText();
  const refusal = usePerfRefusal();
  const toast = useToast();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const reject = useMutation({
    mutationFn: () => reviewsApi.decide(proposal.assignmentId, false, reason.trim()),
    onSuccess: () => { toast.success(t('rev.reviewers.rejected')); onDone(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  return (
    <Dialog title={t('rev.proposals.rejectFor', { person: `${proposal.employeeNo ?? ''} ${proposal.name ?? ''}`.trim() })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="danger" isPending={reject.isPending} onPress={() => { setProblem(null); reject.mutate(); }}>{t('rev.proposals.rejectConfirm')}</Button>
      </>}>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <TextAreaField label={t('perf.field.reason')} maxLength={500} value={reason} onChange={setReason} />
    </Dialog>
  );
}
