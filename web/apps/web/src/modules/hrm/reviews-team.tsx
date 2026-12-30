// Team reviews and outcomes (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02): who is reviewed in a cycle and how far each review is, HR's button that makes the self, manager and skip-level reviews,
// and the outcome suggestions with their bands. Outcomes are suggestions only: nothing here changes pay.
import { useEffect, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Link, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { reviewsApi, type Band, type CycleReviewRow, type Suggestion } from '../../api/reviews';
import type { ReviewType } from '../../api/performance';
import { useShell } from '../../shell/context';
import { ParticipantChip, isForbidden, useFigure, usePerfMessage, usePerfRefusal, useWhen } from './performance-parts';
import { CyclePicker, REVIEWS, Who, useCycleList } from './reviews-parts';
import './reviews.css';
import './reviews-messages';

function useChosenCycle(enabled: boolean) {
  const { list, sorted } = useCycleList(enabled);
  const [chosen, setChosen] = useState('');
  const cycle = sorted.find((c) => c.id === chosen) ?? sorted[0];
  return { list, sorted, cycle, setChosen };
}

function CyclesState({ list, count }: { list: ReturnType<typeof useCycleList>['list']; count: number }) {
  const { t } = useText();
  const message = usePerfMessage();
  if (list.isPending) return <Skeleton lines={4} />;
  if (list.isError) {
    return isForbidden(list.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
      : <ErrorPanel title={t('rev.team.error')} message={message(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('perf.retry')}</Button>} />;
  }
  return count === 0 ? <EmptyState title={t('rev.noCycle')}>{t('rev.noCycle.body')}</EmptyState> : null;
}

export function TeamReviews() {
  const { t } = useText();
  const { can, writable } = useShell();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const message = usePerfMessage();
  const figure = useFigure();
  const [made, setMade] = useState<{ self: number; manager: number; skip_level: number } | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const { list, sorted, cycle, setChosen } = useChosenCycle(true);
  const reviews = useQuery({ queryKey: ['hrm', 'reviews', 'cycle', cycle?.id ?? ''], queryFn: ({ signal }) => reviewsApi.cycleReviews(cycle?.id as string, signal), enabled: !!cycle });
  const generate = useMutation({
    mutationFn: () => reviewsApi.generate(cycle?.id as string),
    onSuccess: async (a) => { setProblem(null); setMade(a.created); await queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews'] }); },
    onError: (e) => { setMade(null); setProblem(refusal(e).message); },
  });
  const canGenerate = writable && can('hrm.review_cycles.manage') && !!cycle && cycle.status !== 'closed';
  const used = (type: ReviewType) => reviews.data?.cycle.reviewTypes.includes(type) ?? true;
  const mark = (type: ReviewType, done: boolean) => (used(type) ? (done ? t('rev.status.submitted') : t('rev.team.notYet')) : <span className="erp-muted">{t('rev.team.notUsed')}</span>);
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('rev.team.help')}</p>
      <CyclesState list={list} count={sorted.length} />
      {cycle && (
        <>
          <div className="erp-row erp-wrap">
            <CyclePicker cycles={sorted} value={cycle.id} onChange={(id) => { setChosen(id); setMade(null); setProblem(null); }} />
            {canGenerate && <Button variant="primary" isPending={generate.isPending} onPress={() => generate.mutate()}>{t('rev.team.generate')}</Button>}
          </div>
          {problem && <Banner tone="danger">{problem}</Banner>}
          {made && (
            <Banner tone="success" title={t('rev.team.generated')}>
              {t('rev.team.generatedBody', { self: figure(made.self), manager: figure(made.manager), skip: figure(made.skip_level) })}
            </Banner>)}
          {reviews.isPending && <Skeleton lines={6} />}
          {reviews.isError && (isForbidden(reviews.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
            : <ErrorPanel title={t('rev.team.error')} message={message(reviews.error)} action={<Button onPress={() => { void reviews.refetch(); }}>{t('perf.retry')}</Button>} />)}
          {reviews.data && reviews.data.items.length === 0 && <EmptyState title={t('rev.team.empty')}>{t('rev.team.empty.body')}</EmptyState>}
          {reviews.data && reviews.data.items.length > 0 && (
            <ScrollRegion label={t('rev.team.table')}>
              <table className="erp-table erp-perf-table">
                <caption className="erp-visually-hidden">{t('rev.team.table')}</caption>
                <thead><tr>
                  <th scope="col">{t('perf.field.employee')}</th><th scope="col">{t('perf.field.manager')}</th><th scope="col">{t('perf.field.status')}</th>
                  <th scope="col">{t('rev.type.self')}</th><th scope="col">{t('rev.type.manager')}</th><th scope="col">{t('rev.type.skip_level')}</th>
                  <th scope="col">{t('rev.team.peers')}</th><th scope="col">{t('rev.team.proposals')}</th><th scope="col">{t('rev.team.signoff')}</th>
                </tr></thead>
                <tbody>
                  {reviews.data.items.map((row) => (
                    <tr key={row.participantId}>
                      <th scope="row"><Link href={`${REVIEWS}/${row.participantId}`}><Who person={row} /></Link></th>
                      <td>{row.managerName ? <bdi>{row.managerName}</bdi> : <span className="erp-muted">{t('perf.none')}</span>}</td>
                      <td><ParticipantChip status={row.status} /></td>
                      <td>{mark('self', row.selfSubmitted)}</td>
                      <td>{mark('manager', row.managerSubmitted)}</td>
                      <td>{mark('skip_level', row.skipLevelSubmitted)}</td>
                      <td>{used('peer') && row.peersInvited !== null ? figure(row.peersInvited) : <span className="erp-muted">{t(used('peer') ? 'rev.team.hidden' : 'rev.team.notUsed')}</span>}</td>
                      <td>{figure(row.proposals)}</td>
                      <td><SignoffWord row={row} /></td>
                    </tr>))}
                </tbody>
              </table>
            </ScrollRegion>)}
        </>)}
    </div>
  );
}

function SignoffWord({ row }: { row: CycleReviewRow }) {
  const { t } = useText();
  const when = useWhen();
  if (row.acknowledgedAt) return <>{t('rev.team.acknowledged', { date: when.day(row.acknowledgedAt) })}</>;
  if (row.signedOffAt) return <>{t('rev.team.signedOff', { date: when.day(row.signedOffAt) })}</>;
  if (row.signoffWaiting) return <>{t('rev.team.signoffWaiting')}</>;
  return <span className="erp-muted">{t('rev.team.signoffNone')}</span>;
}

// ------------------------------------------------------------------------------------------------------------------ outcomes

const SUGGESTIONS: Suggestion[] = ['increment', 'bonus', 'promotion', 'none'];
interface BandRow { min: string; max: string; suggestion: Suggestion }
const toRows = (bands: Band[]): BandRow[] => bands.map((b) => ({ min: String(b.minScore), max: String(b.maxScore), suggestion: b.suggestion }));
const isNumber = (text: string): boolean => text.trim() !== '' && !Number.isNaN(Number(text));

export function OutcomesTab() {
  const { t } = useText();
  const { can } = useShell();
  const message = usePerfMessage();
  const figure = useFigure();
  const when = useWhen();
  const allowed = can('hrm.review_participants.outcomes');
  const { list, sorted, cycle, setChosen } = useChosenCycle(allowed);
  const outcomes = useQuery({ queryKey: ['hrm', 'reviews', 'outcomes', cycle?.id ?? ''], queryFn: ({ signal }) => reviewsApi.outcomes(cycle?.id as string, signal), enabled: allowed && !!cycle });
  const people = useQuery({ queryKey: ['hrm', 'reviews', 'cycle', cycle?.id ?? ''], queryFn: ({ signal }) => reviewsApi.cycleReviews(cycle?.id as string, signal), enabled: allowed && !!cycle });
  const names = useMemo(() => new Map((people.data?.items ?? []).map((p) => [p.employmentId, p])), [people.data]);
  if (!allowed) return <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>;
  return (
    <div className="erp-stack">
      <Banner tone="info">{t('rev.out.suggestionsOnly')}</Banner>
      <CyclesState list={list} count={sorted.length} />
      {cycle && (
        <>
          <CyclePicker cycles={sorted} value={cycle.id} onChange={setChosen} />
          {outcomes.isPending && <Skeleton lines={6} />}
          {outcomes.isError && (isForbidden(outcomes.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
            : <ErrorPanel title={t('rev.out.error')} message={message(outcomes.error)} action={<Button onPress={() => { void outcomes.refetch(); }}>{t('perf.retry')}</Button>} />)}
          {outcomes.data && (
            <>
              <BandEditor cycleId={cycle.id} bands={outcomes.data.bands} rulesSet={outcomes.data.rulesSet} closed={cycle.status === 'closed'} />
              {!outcomes.data.rulesSet && <p className="erp-muted" role="status">{t('rev.out.noRules')}</p>}
              {outcomes.data.items.length === 0 && <EmptyState title={t('rev.out.empty')}>{t('rev.out.empty.body')}</EmptyState>}
              {outcomes.data.items.length > 0 && (
                <ScrollRegion label={t('rev.out.table')}>
                  <table className="erp-table erp-perf-table">
                    <caption className="erp-visually-hidden">{t('rev.out.table')}</caption>
                    <thead><tr>
                      <th scope="col">{t('perf.field.employee')}</th><th scope="col">{t('rev.out.rating')}</th><th scope="col">{t('rev.out.score')}</th>
                      <th scope="col">{t('rev.out.suggestion')}</th><th scope="col">{t('rev.out.eligible')}</th>
                    </tr></thead>
                    <tbody>
                      {outcomes.data.items.map((o) => {
                        const person = names.get(o.employmentId);
                        return (
                          <tr key={o.participantId}>
                            <th scope="row">{person ? <Link href={`${REVIEWS}/${o.participantId}`}><Who person={person} /></Link> : <span className="erp-muted">{t('rev.out.unknownPerson')}</span>}</th>
                            <td>{o.finalRating ? <bdi>{o.finalRating}</bdi> : <span className="erp-muted">{t('perf.none')}</span>}
                              {o.ratingInForce && o.ratingInForce !== o.finalRating && <p className="erp-small">{t('rev.results.inForce', { rating: o.ratingInForce })}</p>}</td>
                            <td>{o.finalScore === null ? <span className="erp-muted">{t('perf.none')}</span> : figure(o.finalScore)}</td>
                            <td>{o.suggestion ? t(`rev.suggestion.${o.suggestion}` as MessageKey) : <span className="erp-muted">{t('rev.suggestion.none')}</span>}</td>
                            <td>{o.eligible ? t('rev.out.yes') : <><span>{t('rev.out.no')}</span> <ReasonText reason={o.notEligibleReason} /></>}
                              {o.signedOffAt && <span className="erp-small erp-muted"> {t('rev.team.signedOff', { date: when.day(o.signedOffAt) })}</span>}</td>
                          </tr>);
                      })}
                    </tbody>
                  </table>
                </ScrollRegion>)}
            </>)}
        </>)}
    </div>
  );
}

function ReasonText({ reason }: { reason: string | null }) {
  const { server } = useText();
  if (!reason) return null;
  return <span className="erp-small erp-muted">{server(reason) ?? server(`errors.hrm.performance.${reason}`) ?? reason}</span>;
}

function BandEditor({ cycleId, bands, rulesSet, closed }: { cycleId: string; bands: Band[]; rulesSet: boolean; closed: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const queryClient = useQueryClient();
  const refusal = usePerfRefusal();
  const [rows, setRows] = useState<BandRow[]>(() => toRows(bands));
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  useEffect(() => { setRows(toRows(bands)); setTried(false); }, [bands, cycleId]);
  const edit = writable && can('hrm.review_cycles.manage') && !closed;
  const save = useMutation({
    mutationFn: () => reviewsApi.saveRules(cycleId, rows.map((r) => ({ minScore: Number(r.min), maxScore: Number(r.max), suggestion: r.suggestion }))),
    onSuccess: async () => { setProblem(null); setSaved(true); await queryClient.invalidateQueries({ queryKey: ['hrm', 'reviews', 'outcomes'] }); },
    onError: (e) => { setSaved(false); setProblem(refusal(e).message); },
  });
  const update = (i: number, patch: Partial<BandRow>) => { setSaved(false); setRows((all) => all.map((r, n) => (n === i ? { ...r, ...patch } : r))); };
  const submit = () => {
    setTried(true);
    if (rows.some((r) => !isNumber(r.min) || !isNumber(r.max))) return;
    setProblem(null);
    save.mutate();
  };
  return (
    <section className="erp-card erp-perf-panel" aria-labelledby="erp-rev-bands">
      <h2 id="erp-rev-bands">{t('rev.bands.title')}</h2>
      <p className="erp-small erp-muted">{t('rev.bands.help')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {saved && <Banner tone="success">{t('rev.bands.saved')}</Banner>}
      {rows.length === 0 && <p className="erp-muted">{rulesSet ? t('rev.bands.none') : t('rev.bands.notSet')}</p>}
      {rows.map((r, i) => (
        <div key={i} className="erp-rev-band" role="group" aria-label={t('rev.bands.row', { number: i + 1 })}>
          <TextField label={t('rev.bands.min')} isCode inputMode="numeric" isDisabled={!edit} value={r.min} onChange={(v) => update(i, { min: v })}
            error={tried && !isNumber(r.min) ? t('rev.bands.needNumber') : null} />
          <TextField label={t('rev.bands.max')} isCode inputMode="numeric" isDisabled={!edit} value={r.max} onChange={(v) => update(i, { max: v })}
            error={tried && !isNumber(r.max) ? t('rev.bands.needNumber') : null} />
          <SelectField label={t('rev.out.suggestion')} isDisabled={!edit} value={r.suggestion} onChange={(id) => update(i, { suggestion: id as Suggestion })}
            options={SUGGESTIONS.map((s) => ({ id: s, label: t(`rev.suggestion.${s}` as MessageKey) }))} />
          {edit && <Button variant="quiet" aria-label={t('rev.bands.removeRow', { number: i + 1 })} onPress={() => { setSaved(false); setRows((all) => all.filter((_, n) => n !== i)); }}>{t('perf.cascade.remove')}</Button>}
        </div>))}
      {edit && (
        <div className="erp-row erp-wrap">
          <Button variant="secondary" onPress={() => { setSaved(false); setRows((all) => [...all, { min: '', max: '', suggestion: 'none' }]); }}>{t('rev.bands.add')}</Button>
          <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('rev.bands.save')}</Button>
        </div>)}
    </section>
  );
}
