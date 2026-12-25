// The results of a person's review (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): named reviewers with their answers read only, and for an anonymous kind (peer, 360) either a plain "withheld" notice
// or the group's figures and comments with no name. Nothing is worked out here: scores, averages and counts are shown as the server sent them. Nothing of a withheld group is on the page.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { reviewsApi, type ResultGroup, type ResultsReleased, type Results } from '../../api/reviews';
import type { FormBlock, FormView } from '../../api/forms';
import { useShell } from '../../shell/context';
import { FormFill } from '../hr/forms-fill';
import { labelIn } from '../hr/forms-model';
import { useFigure, usePerfRefusal, useWhen } from './performance-parts';
import { useTypeText } from './reviews-parts';
import './reviews.css';
import './reviews-messages';

export function ResultsPanel({ results }: { results: Results }) {
  const { t } = useText();
  if (!results.released) {
    return (
      <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-results">
        <h2 id="erp-rev-results">{t('rev.results.title')}</h2>
        <EmptyState title={t(results.subjectIsMe ? 'rev.results.notReleased.me' : 'rev.results.notReleased')}>{t(results.subjectIsMe ? 'rev.results.notReleased.me.body' : 'rev.results.notReleased.body')}</EmptyState>
        <SignoffPart results={results} />
      </section>);
  }
  return (
    <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-results">
      <h2 id="erp-rev-results">{t('rev.results.title')}</h2>
      <FinalBox results={results} />
      {results.groups.length === 0 && <p className="erp-muted">{t('rev.results.noGroups')}</p>}
      {results.groups.map((g, i) => <Group key={`${g.reviewType}-${i}`} group={g} form={results.form} />)}
      <SignoffPart results={results} />
    </section>
  );
}

function FinalBox({ results }: { results: ResultsReleased }) {
  const { t } = useText();
  const figure = useFigure();
  if (!results.final && results.managerScore === null) return null;
  return (
    <div className="erp-rev-final" role="group" aria-label={t('rev.results.final')}>
      {results.final && results.final.rating !== null && <span>{t('rev.results.finalRating', { rating: String(results.final.rating) })}</span>}
      {results.final && results.final.score !== null && <span>{t('rev.results.finalScore', { score: figure(results.final.score) })}</span>}
      {results.managerScore !== null && <span>{t('rev.results.managerScore', { score: figure(results.managerScore) })}</span>}
    </div>
  );
}

function Group({ group, form }: { group: ResultGroup; form: FormView }) {
  const { t } = useText();
  const typeText = useTypeText();
  const figure = useFigure();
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
            {item.answersHidden ? <p className="erp-muted">{t('rev.results.hiddenFromYou')}</p>
              : <FormFill view={form} answers={item.answers} readOnly />}
          </div>))}
      </section>);
  }
  if (group.withheld) {
    return (
      <section className="erp-stack" aria-label={title}>
        <h3>{title}</h3>
        <Banner tone="info">{t('rev.results.withheld', { min: figure(group.minRespondents) })}</Banner>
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

function SignoffPart({ results }: { results: Results }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const when = useWhen();
  const [asked, setAsked] = useState(false);
  const [comment, setComment] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const signoff = results.released ? results.signoff : null;
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] });
  const request = useMutation({
    mutationFn: () => reviewsApi.requestSignoff(results.participantId),
    onSuccess: async () => { setProblem(null); setAsked(true); toast.success(t('rev.signoff.asked')); await refresh(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  const acknowledge = useMutation({
    mutationFn: () => reviewsApi.acknowledge(results.participantId, comment.trim()),
    onSuccess: async () => { setProblem(null); toast.success(t('rev.signoff.acknowledged')); await refresh(); },
    onError: (e) => setProblem(refusal(e).message),
  });
  const waiting = asked || signoff?.waiting === true;
  const signedOff = !!signoff?.signedOffAt;
  const canAsk = writable && !results.subjectIsMe && can('hrm.review_participants.signoff') && !waiting && !signedOff && results.status !== 'signed_off';
  const canAcknowledge = writable && results.subjectIsMe && can('hrm.review_participants.acknowledge') && signedOff && !signoff?.acknowledgedAt;
  if (!canAsk && !canAcknowledge && !waiting && !signedOff) return null;
  return (
    <div className="erp-stack" role="group" aria-label={t('rev.signoff.title')}>
      <h3>{t('rev.signoff.title')}</h3>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {waiting && !signedOff && <Banner tone="info">{t('rev.signoff.waiting')}</Banner>}
      {signedOff && <p>{t('rev.signoff.signedOff', { date: when.day(signoff?.signedOffAt) })}</p>}
      {signoff?.acknowledgedAt && <p>{t('rev.signoff.acknowledgedOn', { date: when.day(signoff.acknowledgedAt) })}{signoff.comment ? <> <bdi>{signoff.comment}</bdi></> : null}</p>}
      {canAsk && <div className="erp-row"><Button variant="primary" isPending={request.isPending} onPress={() => request.mutate()}>{t('rev.signoff.ask')}</Button></div>}
      {canAcknowledge && (
        <>
          <TextAreaField label={t('rev.signoff.comment')} maxLength={2000} value={comment} onChange={setComment} />
          <div className="erp-row"><Button variant="primary" isPending={acknowledge.isPending} onPress={() => acknowledge.mutate()}>{t('rev.signoff.acknowledge')}</Button></div>
        </>)}
    </div>
  );
}
