// My reviews and the rate page (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): the reviews the person is asked to give, the link to their own review, and one review to answer. The server decides what
// may be answered and shows the person reviewed only; for an anonymous kind (peer, 360) the notice says the rater's name is never shown with the answers.
import { useEffect, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { Answers } from '../../api/forms';
import { performanceApi } from '../../api/performance';
import { reviewsApi } from '../../api/reviews';
import { useShell } from '../../shell/context';
import { FormFill } from '../hr/forms-fill';
import { compact } from '../hr/forms-model';
import { CycleChip, ParticipantChip, isForbidden, isMissing, usePerfMessage, usePerfRefusal, useWhen } from './performance-parts';
import { REVIEWS, StatusWord, Who, useTypeText } from './reviews-parts';
import './reviews.css';
import './reviews-messages';

export function MyReviews() {
  const { t } = useText();
  const { can } = useShell();
  const navigate = useNavigate();
  const typeText = useTypeText();
  const message = usePerfMessage();
  const when = useWhen();
  const respond = can('hrm.review_assignments.respond');
  const inbox = useQuery({ queryKey: ['hrm', 'reviews', 'inbox'], queryFn: ({ signal }) => reviewsApi.inbox(signal), enabled: respond });
  const mine = useQuery({ queryKey: ['hrm', 'performance', 'my'], queryFn: ({ signal }) => performanceApi.my(signal) });
  const own = (mine.data?.cycles ?? []).filter((c) => c.participantId);
  return (
    <div className="erp-stack">
      <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-inbox">
        <h2 id="erp-rev-inbox">{t('rev.inbox.title')}</h2>
        <p className="erp-small erp-muted">{t('rev.inbox.help')}</p>
        {!respond && <EmptyState title={t('rev.inbox.noRight')}>{t('rev.inbox.noRight.body')}</EmptyState>}
        {respond && inbox.isPending && <Skeleton lines={4} />}
        {respond && inbox.isError && (isForbidden(inbox.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : <ErrorPanel title={t('rev.inbox.error')} message={message(inbox.error)} action={<Button onPress={() => { void inbox.refetch(); }}>{t('perf.retry')}</Button>} />)}
        {inbox.data && inbox.data.length === 0 && <EmptyState title={t('rev.inbox.empty')}>{t('rev.inbox.empty.body')}</EmptyState>}
        {inbox.data && inbox.data.length > 0 && (
          <ScrollRegion label={t('rev.inbox.title')}>
            <table className="erp-table erp-perf-table">
              <caption className="erp-visually-hidden">{t('rev.inbox.title')}</caption>
              <thead><tr>
                <th scope="col">{t('rev.col.person')}</th><th scope="col">{t('rev.col.type')}</th><th scope="col">{t('perf.field.cycle')}</th><th scope="col">{t('rev.col.due')}</th>
                <th scope="col">{t('perf.field.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('perf.field.actions')}</span></th>
              </tr></thead>
              <tbody>
                {inbox.data.map((i) => (
                  <tr key={i.assignmentId}>
                    <th scope="row"><Who person={i.subject} /></th>
                    <td>{typeText(i.reviewType)}</td>
                    <td><bdi>{i.cycleName}</bdi></td>
                    <td>{i.dueDate ? when.day(i.dueDate) : <span className="erp-muted">{t('perf.none')}</span>}</td>
                    <td><StatusWord status={i.status} /></td>
                    <td>
                      {i.answerable
                        ? <Button variant="primary" aria-label={t('rev.inbox.openFor', { person: `${i.subject.employeeNo ?? ''} ${i.subject.name ?? ''}`.trim(), type: typeText(i.reviewType) })}
                            onPress={() => { void navigate(`${REVIEWS}/rate/${i.assignmentId}`); }}>{t('rev.inbox.open')}</Button>
                        : <span className="erp-muted">{i.status === 'submitted' ? t('rev.status.submitted') : i.status === 'declined' ? t('rev.status.declined') : t('rev.inbox.closed')}</span>}
                    </td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </section>
      <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-own">
        <h2 id="erp-rev-own">{t('rev.own.title')}</h2>
        <p className="erp-small erp-muted">{t('rev.own.help')}</p>
        {mine.isPending && <Skeleton lines={2} />}
        {mine.isError && !isForbidden(mine.error) && <ErrorPanel title={t('rev.own.error')} message={message(mine.error)} action={<Button onPress={() => { void mine.refetch(); }}>{t('perf.retry')}</Button>} />}
        {(mine.isSuccess && own.length === 0 || (mine.isError && isForbidden(mine.error))) && <p className="erp-muted">{t('rev.own.empty')}</p>}
        {own.length > 0 && (
          <ul className="erp-rev-list" aria-label={t('rev.own.title')}>
            {own.map((c) => (
              <li key={c.cycleId}>
                <Link href={`${REVIEWS}/${c.participantId}`}>{t('rev.own.view', { cycle: c.name })}</Link>
                <CycleChip status={c.status} />
                {c.participantStatus && <ParticipantChip status={c.participantStatus} />}
              </li>))}
          </ul>)}
      </section>
    </div>
  );
}

export function RatePage() {
  const { assignmentId = '' } = useParams();
  const { t } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const typeText = useTypeText();
  const refusal = usePerfRefusal();
  const when = useWhen();
  const [answers, setAnswers] = useState<Answers>({});
  const [declining, setDeclining] = useState(false);
  const allowed = can('hrm.review_assignments.respond');
  useDocumentTitle(t('rev.rate.title'));
  const detail = useQuery({ queryKey: ['hrm', 'reviews', 'form', assignmentId], queryFn: ({ signal }) => reviewsApi.form(assignmentId, signal), enabled: allowed && assignmentId !== '' });
  useEffect(() => { if (detail.data) setAnswers(detail.data.answers); }, [detail.data]);
  const done = async (text: string) => { toast.success(text); await queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] }); };
  const save = useMutation({
    mutationFn: () => { if (!detail.data) throw new Error('no review'); return reviewsApi.saveAnswers(assignmentId, compact(answers), detail.data.rowVersion); },
    onSuccess: () => done(t('rev.rate.saved')),
  });
  const submit = useMutation({
    mutationFn: async () => { if (!detail.data) throw new Error('no review'); await reviewsApi.saveAnswers(assignmentId, compact(answers), detail.data.rowVersion); return reviewsApi.submit(assignmentId); },
    onSuccess: async () => { await done(t('rev.rate.submitted')); void navigate(REVIEWS); },
  });
  const heading = <PageHeader title={t('rev.rate.title')} actions={<Button variant="secondary" onPress={() => { void navigate(REVIEWS); }}>{t('rev.back')}</Button>} />;
  if (!allowed) return <div className="erp-page">{heading}<EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState></div>;
  if (detail.isPending) return <div className="erp-page">{heading}<Skeleton lines={8} /></div>;
  if (detail.isError) {
    return (
      <div className="erp-page">{heading}
        {isForbidden(detail.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
          : isMissing(detail.error) ? <EmptyState title={t('rev.rate.notFound')}>{t('rev.rate.notFound.body')}</EmptyState>
            : <ErrorPanel title={t('rev.rate.error')} message={refusal(detail.error).message} action={<Button onPress={() => { void detail.refetch(); }}>{t('perf.retry')}</Button>} />}
      </div>);
  }
  const r = detail.data;
  const problem = save.error ?? submit.error;
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const hasFields = Object.keys(fields).length > 0;
  const banner = problem ? (hasFields ? t('rev.rate.fix') : refusal(problem).message) : null;
  const editable = r.canEdit && writable;
  return (
    <div className="erp-page">
      {heading}
      <div className="erp-stack">
        <p className="erp-row erp-wrap">
          <strong>{t('rev.rate.about', { type: typeText(r.reviewType) })}</strong> <Who person={r.subject} />
          <StatusWord status={r.status} />
          <span className="erp-muted"><bdi>{r.cycleName}</bdi></span>
          {r.dueDate && <span className="erp-muted">{t('perf.goal.due', { date: when.day(r.dueDate) })}</span>}
        </p>
        {r.isAnonymous && <Banner tone="info" title={t('rev.rate.anonymous')}>{t('rev.rate.anonymous.body')}</Banner>}
        {banner && <Banner tone="danger">{banner}</Banner>}
        {!r.canEdit && <Banner tone="info">{t(r.status === 'submitted' ? 'rev.rate.readOnly.submitted' : 'rev.rate.readOnly')}</Banner>}
        {r.form.blocks.length === 0
          ? <EmptyState title={t('rev.rate.noBlocks')} />
          : <FormFill view={r.form} answers={answers} onChange={(block, value) => setAnswers((a) => ({ ...a, [block]: value }))} readOnly={!editable} errors={fields} />}
        {editable && (
          <div className="erp-row erp-wrap">
            <Button variant="secondary" isPending={save.isPending} onPress={() => save.mutate()}>{t('rev.rate.save')}</Button>
            <Button variant="primary" isPending={submit.isPending} onPress={() => submit.mutate()}>{t('rev.rate.submit')}</Button>
            {r.reviewType === 'peer' && <Button variant="quiet" onPress={() => setDeclining(true)}>{t('rev.rate.decline')}</Button>}
          </div>)}
      </div>
      {declining && <DeclineDialog assignmentId={assignmentId} onClose={() => setDeclining(false)} onDone={() => { void queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] }); void navigate(REVIEWS); }} />}
    </div>
  );
}

function DeclineDialog({ assignmentId, onClose, onDone }: { assignmentId: string; onClose: () => void; onDone: () => void }) {
  const { t } = useText();
  const refusal = usePerfRefusal();
  const toast = useToast();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const decline = useMutation({
    mutationFn: () => reviewsApi.decline(assignmentId, reason.trim()),
    onSuccess: () => { toast.success(t('rev.rate.declined')); onDone(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  return (
    <Dialog title={t('rev.rate.declineTitle')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="danger" isPending={decline.isPending} onPress={() => { setProblem(null); decline.mutate(); }}>{t('rev.rate.declineConfirm')}</Button>
      </>}>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <p>{t('rev.rate.declineHelp')}</p>
      <TextAreaField label={t('rev.rate.declineReason')} maxLength={500} value={reason} onChange={setReason} />
    </Dialog>
  );
}
