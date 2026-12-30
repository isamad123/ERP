// The results of a person's review (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): named reviewers with their answers read only, and for an anonymous kind (peer, 360) either a plain "withheld" notice
// or the group's figures and comments with no name. Nothing is worked out here: scores, averages and counts are shown as the server sent them. Nothing of a withheld group is on the page.
// The manager and HR read the answers before the sign-off too, marked as not signed off, here and in the approval of the sign-off (slice G33); the person reviewed gets no answers before it.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { reviewsApi, type ResultGroup, type Results, type ResultsShown } from '../../api/reviews';
import type { FormBlock, FormView } from '../../api/forms';
import { useShell } from '../../shell/context';
import { FormFill } from '../hr/forms-fill';
import { labelIn } from '../hr/forms-model';
import { useFigure, usePerfRefusal, useWhen } from './performance-parts';
import { useHeldBack, useTypeText } from './reviews-parts';
import './reviews.css';
import './reviews-messages';

const shown = (results: Results): results is ResultsShown => 'groups' in results;

export function ResultsPanel({ results }: { results: Results }) {
  const { t } = useText();
  return (
    <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-results">
      <h2 id="erp-rev-results">{t('rev.results.title')}</h2>
      <ResultsAnswers results={results} />
      {shown(results) && <SignoffPart results={results} />}
    </section>
  );
}

/** What the answer holds, without the steps of the sign-off: on the page of the review and in the approval. */
export function ResultsAnswers({ results }: { results: Results }) {
  const { t } = useText();
  if (!shown(results)) return <EmptyState title={t('rev.results.notReleased.me')}>{t('rev.results.notReleased.me.body')}</EmptyState>;
  return (
    <>
      {!results.released && <Banner tone="info" title={t('rev.results.notSignedOff')}>{t('rev.results.notSignedOff.body')}</Banner>}
      <FinalBox results={results} />
      {results.groups.length === 0 && <p className="erp-muted">{t('rev.results.noGroups')}</p>}
      {results.form && results.groups.map((g, i) => <Group key={`${g.reviewType}-${i}`} group={g} form={results.form as FormView} />)}
    </>
  );
}

/** The part of the form the reviewer was asked: the person their own sections, everybody else the reviewer's. */
const asked = (form: FormView, reviewType: string): FormView => {
  const role = reviewType === 'self' ? 'employee' : 'manager';
  return { ...form, blocks: form.blocks.filter((b) => !b.access?.length || b.access.includes(role)) };
};

function FinalBox({ results }: { results: ResultsShown }) {
  const { t } = useText();
  const figure = useFigure();
  if (!results.final && results.managerScore === null) return null;
  return (
    <div className="erp-rev-final" role="group" aria-label={t('rev.results.final')}>
      {results.final && results.final.rating !== null && <span>{t('rev.results.finalRating', { rating: String(results.final.rating) })}</span>}
      {results.final?.inForce && results.final.inForce !== results.final.rating && <strong>{t('rev.results.inForce', { rating: results.final.inForce })}</strong>}
      {results.final && results.final.score !== null && <span>{t('rev.results.finalScore', { score: figure(results.final.score) })}</span>}
      {results.managerScore !== null && <span>{t('rev.results.managerScore', { score: figure(results.managerScore) })}</span>}
    </div>
  );
}

function Group({ group, form }: { group: ResultGroup; form: FormView }) {
  const { t } = useText();
  const typeText = useTypeText();
  const figure = useFigure();
  const heldBack = useHeldBack();
  const when = useWhen();
  const title = typeText(group.reviewType);
  if (!group.anonymous) {
    return (
      <section className="erp-stack" aria-label={title}>
        <h3>{title}</h3>
        {group.items.length === 0 && <p className="erp-muted">{t('rev.results.noAnswers')}</p>}
        {group.items.map((item) => (
          <div key={item.assignmentId} className="erp-rev-item" role="group" aria-label={t('rev.results.byReviewer', { type: title, name: item.name ?? '' })}>
            <p className="erp-row erp-wrap">
              <strong><bdi>{item.name ?? ''}</bdi></strong>
              {item.submittedAt && <span className="erp-muted">{t('rev.results.submittedOn', { date: when.day(item.submittedAt) })}</span>}
              {item.score !== null && <span>{t('rev.results.score', { score: figure(item.score) })}</span>}
            </p>
            {item.answersHidden || !item.answers ? <p className="erp-muted">{t('rev.results.hiddenFromYou')}</p>
              : <FormFill view={asked(form, group.reviewType)} answers={item.answers} readOnly />}
          </div>))}
      </section>);
  }
  if (group.withheld) {
    return (
      <section className="erp-stack" aria-label={title}>
        <h3>{title}</h3>
        <Banner tone={group.minRespondents > 0 ? 'info' : 'warning'}>{heldBack(group)}</Banner>
      </section>);
  }
  return (
    <section className="erp-stack" aria-label={title}>
      <h3>{title}</h3>
      <p>{t('rev.results.answered', { answered: figure(group.answered), invited: figure(group.invited) })}</p>
      {group.answersHidden && <p className="erp-muted">{t('rev.results.hiddenFromYou')}</p>}
      {!group.answersHidden && group.averageScore !== null && <p>{t('rev.results.average', { score: figure(group.averageScore) })}</p>}
      {!group.answersHidden && group.blocks && group.blocks.length > 0 && (
        <ul className="erp-rev-list" aria-label={t('rev.results.blocks', { type: title })}>
          {group.blocks.map((b) => <li key={b.blockId}><BlockLine block={b} form={form} /></li>)}
        </ul>)}
      {!group.answersHidden && group.comments && group.comments.length > 0 && (
        <ul className="erp-rev-list" aria-label={t('rev.results.comments', { type: title })}>
          {group.comments.map((c, i) => (
            <li key={`${c.blockId}-${i}`}><blockquote className="erp-rev-comment">{c.text}</blockquote></li>))}
        </ul>)}
    </section>);
}

function BlockLine({ block, form }: { block: NonNullable<Extract<ResultGroup, { withheld: false }>['blocks']>[number]; form: FormView }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const figure = useFigure();
  const def: FormBlock | undefined = form.blocks.find((b) => b.id === block.blockId);
  const name = def ? labelIn(def.label, locale === 'ur' ? 'ur' : 'en') : block.blockId;
  return (
    <span>
      <strong><bdi>{name}</bdi></strong>{' '}
      {block.average !== null && <span>{t('rev.results.blockAverage', { average: figure(block.average), count: figure(block.count) })}</span>}
      {block.average === null && <span>{t('rev.results.blockCount', { count: figure(block.count) })}</span>}
      {block.counts && Object.entries(block.counts).map(([k, n]) => <span key={k}>{' '}{t('rev.results.blockChoice', { choice: optionLabel(def, k, locale === 'ur' ? 'ur' : 'en'), count: figure(n) })}</span>)}
    </span>
  );
}

const optionLabel = (def: FormBlock | undefined, code: string, lang: string): string => {
  const o = def?.options?.find((x) => x.code === code);
  return o ? labelIn(o.label, lang) || code : code;
};

// ------------------------------------------------------------------------------------------------------------------ sign-off

function SignoffPart({ results }: { results: ResultsShown }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const when = useWhen();
  const [requested, setRequested] = useState(false);
  const [comment, setComment] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const signoff = results.signoff;
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] });
  const request = useMutation({
    mutationFn: () => reviewsApi.requestSignoff(results.participantId),
    onSuccess: async () => { setProblem(null); setRequested(true); toast.success(t('rev.signoff.asked')); await refresh(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  const acknowledge = useMutation({
    mutationFn: () => reviewsApi.acknowledge(results.participantId, comment.trim()),
    onSuccess: async () => { setProblem(null); toast.success(t('rev.signoff.acknowledged')); await refresh(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  const waiting = requested || signoff.waiting;
  const signedOff = !!signoff.signedOffAt;
  const canAsk = writable && !results.subjectIsMe && can('hrm.review_participants.signoff') && !waiting && !signedOff && results.status !== 'signed_off';
  const canAcknowledge = writable && results.subjectIsMe && can('hrm.review_participants.acknowledge') && signedOff && !signoff.acknowledgedAt;
  if (!canAsk && !canAcknowledge && !waiting && !signedOff) return null;
  return (
    <div className="erp-stack" role="group" aria-label={t('rev.team.signoff')}>
      <h3>{t('rev.team.signoff')}</h3>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {waiting && !signedOff && <Banner tone="info">{t('rev.signoff.waiting')}</Banner>}
      {signedOff && <p>{t('rev.signoff.signedOff', { date: when.day(signoff.signedOffAt) })}</p>}
      {signoff.acknowledgedAt && <p>{t('rev.signoff.acknowledgedOn', { date: when.day(signoff.acknowledgedAt) })}{signoff.comment ? <> <bdi>{signoff.comment}</bdi></> : null}</p>}
      {canAsk && <div className="erp-row"><Button variant="primary" isPending={request.isPending} onPress={() => request.mutate()}>{t('rev.signoff.ask')}</Button></div>}
      {canAcknowledge && (
        <>
          <TextAreaField label={t('rev.signoff.comment')} maxLength={2000} value={comment} onChange={setComment} />
          <div className="erp-row"><Button variant="primary" isPending={acknowledge.isPending} onPress={() => acknowledge.mutate()}>{t('rev.signoff.acknowledge')}</Button></div>
        </>)}
    </div>
  );
}
