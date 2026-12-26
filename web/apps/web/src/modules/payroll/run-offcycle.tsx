// The run page's holds and reversals part (slice S1.39b Build items 8, 9 and 10; FR-HRM-PAY-09, FR-XM-05): per employee of the run, hold the pay before review, ask for the release of a
// hold, and ask for the reversal of a locked result before it is paid (a correction run then pays the period again). The cancel action of an off-cycle run is here too. Reversal and release
// wait for a second person; the server refuses what its rules do not allow (paid, loans recovered, ...) and the refusal is shown in its words.
import { useMemo, useState } from 'react';
import { Link } from 'react-router';
import { keepPreviousData, useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offCycleApi, type HoldView, type RunResult } from '../../api/offcycle';
import type { RunSummary } from '../../api/payruns';
import { useShell } from '../../shell/context';
import { ReasonDialog, useAmount } from './offcycle-support';
import { RUNS_PATH } from './run-support';

export const HOLDABLE = ['created', 'inputs_imported', 'calculated', 'validated'];
const REVERSIBLE = ['locked'];
const CANCELLABLE = ['created', 'inputs_imported', 'calculated', 'validated'];
/** Results asked for at a time (S1.52b, R-525: a regular run of 50,000 employees is never read whole). */
export const RESULTS_PAGE = 200;

type Acting = { kind: 'hold'; result: RunResult } | { kind: 'release'; hold: HoldView } | { kind: 'reverse'; result: RunResult } | null;

export function HoldsReversalsPart({ run, onChanged }: { run: RunSummary; onChanged: () => Promise<unknown> }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const amount = useAmount();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const [acting, setActing] = useState<Acting>(null);
  const [search, setSearch] = useState('');
  const asked = search.trim();
  const results = useInfiniteQuery({
    queryKey: ['hrm', 'payrun', run.id, 'results', asked],
    queryFn: ({ pageParam, signal }) => offCycleApi.results(run.id, pageParam, RESULTS_PAGE, asked, signal),
    initialPageParam: 0,
    getNextPageParam: (last) => last.next ?? null,
    placeholderData: keepPreviousData, // the search field stays while a search loads
  });
  const items = useMemo<RunResult[]>(() => results.data?.pages.flatMap((p) => p.items) ?? [], [results.data]);
  const holds = useQuery({ queryKey: ['hrm', 'payrun', run.id, 'holds'], queryFn: ({ signal }) => offCycleApi.holds(null, run.payGroupId, signal), enabled: can('hrm.salary_holds.read') });
  const reversals = useQuery({ queryKey: ['hrm', 'payrun', run.id, 'reversals'], queryFn: ({ signal }) => offCycleApi.reversals(run.id, signal) });
  const early = run.kind === 'early_salary'; // no salary hold, and a reversed early payment is not paid again by a correction run (R-2103)
  const mayHold = writable && !early && can('hrm.pay.hold.manage');
  const mayReverse = writable && can('hrm.pay.result.reverse');
  const refreshed = async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'payrun', run.id] }); await onChanged(); };

  if (results.isPending || reversals.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ofc.loading')}</span></>;
  if (results.isError || reversals.isError) {
    const error = results.error ?? reversals.error;
    const denied = error instanceof ApiProblem && error.status === 403;
    return <ErrorPanel message={denied ? t('ofc.denied') : t('ofc.error')} reference={error instanceof ApiProblem ? error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void results.refetch(); void reversals.refetch(); }}>{t('ofc.retry')}</Button>} />;
  }
  const runHolds = (holds.data?.items ?? []).filter((h) => h.heldFromRunId === run.id);
  const reversed = new Set(reversals.data.items.map((r) => r.resultId));
  // Active holds of people not among the rows shown (a large run is shown a page at a time): released from here (S1.52b review finding 1).
  const shown = new Set(items.map((r) => r.employmentId));
  const otherHolds = runHolds.filter((h) => h.status === 'active' && !shown.has(h.employmentId));
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t(early ? 'ofc.run.help.early' : 'ofc.run.help')}</p>
      <div className="erp-filters" role="search" aria-label={t('ofc.run.search')}>
        <TextField label={t('ofc.run.search')} value={search} onChange={setSearch} />
      </div>
      {items.length === 0 ? <EmptyState title={asked ? t('ofc.run.noMatch') : t('ofc.run.empty')} /> : (
        <ScrollRegion label={t('ofc.run.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ofc.run.table')}</caption>
            <thead><tr><th scope="col">{t('ofc.col.employee')}</th><th scope="col">{t('ofc.hold.net')}</th><th scope="col">{t('ofc.col.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('ofc.col.actions')}</span></th></tr></thead>
            <tbody>
              {items.map((r) => {
                const hold = runHolds.find((h) => h.employmentId === r.employmentId && h.status === 'active');
                const who = r.employeeNo ?? '';
                return (
                  <tr key={r.id}>
                    <td><bdi>{who}</bdi>{r.correctsResultId && <><br /><span className="erp-muted">{t('ofc.run.corrects')}</span></>}</td>
                    <td>{r.net === undefined ? <span className="erp-muted">{t('ofc.hidden')}</span> : amount(r.net, run.currencyCode)}</td>
                    <td>
                      {reversed.has(r.id) ? <StatusChip status="inactive" label={t('ofc.run.reversed')} /> : hold ? <StatusChip status="on_hold" label={t('ofc.hold.status.active')} /> : null}
                    </td>
                    <td>
                      <div className="erp-row erp-wrap">
                        {mayHold && !hold && !reversed.has(r.id) && HOLDABLE.includes(run.status) && (
                          <Button variant="secondary" aria-label={t('ofc.run.hold.aria', { employee: who })} onPress={() => setActing({ kind: 'hold', result: r })}>{t('ofc.run.hold')}</Button>
                        )}
                        {mayHold && hold && (
                          <Button variant="secondary" aria-label={t('ofc.hold.release.aria', { employee: who })} onPress={() => setActing({ kind: 'release', hold })}>{t('ofc.hold.release')}</Button>
                        )}
                        {mayReverse && !reversed.has(r.id) && REVERSIBLE.includes(run.status) && (
                          <Button variant="secondary" aria-label={t('ofc.run.reverse.aria', { employee: who })} onPress={() => setActing({ kind: 'reverse', result: r })}>{t('ofc.run.reverse')}</Button>
                        )}
                      </div>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {results.hasNextPage && (
        <div className="erp-row">
          <Button variant="secondary" isDisabled={results.isFetchingNextPage} onPress={() => { void results.fetchNextPage(); }}>{t('ofc.run.more')}</Button>
        </div>
      )}
      {otherHolds.length > 0 && (
        <section aria-label={t('ofc.run.otherHolds')} className="erp-stack">
          <h3 className="erp-h4">{t('ofc.run.otherHolds')}</h3>
          <ul className="erp-stack">
            {otherHolds.map((h) => (
              <li key={h.id} className="erp-row erp-wrap">
                <bdi>{h.employeeNo}</bdi>
                <StatusChip status="on_hold" label={t('ofc.hold.status.active')} />
                {mayHold && <Button variant="secondary" aria-label={t('ofc.hold.release.aria', { employee: h.employeeNo })} onPress={() => setActing({ kind: 'release', hold: h })}>{t('ofc.hold.release')}</Button>}
              </li>
            ))}
          </ul>
        </section>
      )}

      <section aria-label={t('ofc.run.reversals')} className="erp-stack">
        <h3 className="erp-h4">{t('ofc.run.reversals')}</h3>
        {reversals.data.items.length === 0 ? <p className="erp-muted">{t('ofc.run.reversals.empty')}</p> : (
          <ScrollRegion label={t('ofc.run.reversals')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ofc.run.reversals')}</caption>
              <thead><tr><th scope="col">{t('ofc.col.employee')}</th><th scope="col">{t('ofc.reason')}</th><th scope="col">{t('ofc.run.reversedAt')}</th>{!early && <th scope="col">{t('ofc.run.correctedBy')}</th>}</tr></thead>
              <tbody>
                {reversals.data.items.map((v) => (
                  <tr key={v.id}>
                    <td><bdi>{v.employeeNo}</bdi></td>
                    <td><bdi>{v.reason}</bdi></td>
                    <td>{formatDateTime(v.reversedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</td>
                    {!early && <td>{v.correctedBy ? <Link className="erp-link" to={`${RUNS_PATH}/${v.correctedBy}`}>{t('ofc.run.correctedBy.link')}</Link> : <span className="erp-muted">{t('ofc.run.correctedBy.none')}</span>}</td>}
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </section>

      {acting?.kind === 'hold' && (
        <ReasonDialog title={t('ofc.run.hold.title')} help={t('ofc.run.hold.help', { employee: acting.result.employeeNo ?? '' })} action={t('ofc.run.hold')} onClose={() => setActing(null)}
          send={(reason) => offCycleApi.hold(run.id, acting.result.employmentId, reason)}
          onDone={async () => { setActing(null); toast.success(t('ofc.run.hold.done')); await refreshed(); }} />
      )}
      {acting?.kind === 'release' && (
        <ReasonDialog title={t('ofc.hold.release.title')} help={t('ofc.hold.release.help.before', { employee: acting.hold.employeeNo })} action={t('ofc.send')} onClose={() => setActing(null)}
          send={(reason) => offCycleApi.release(acting.hold.id, reason)}
          onDone={async () => { setActing(null); toast.success(t('ofc.sentForApproval')); await refreshed(); }} />
      )}
      {acting?.kind === 'reverse' && (
        <ReasonDialog title={t('ofc.run.reverse.title')} help={t(early ? 'ofc.run.reverse.help.early' : 'ofc.run.reverse.help', { employee: acting.result.employeeNo ?? '' })} action={t('ofc.send')} onClose={() => setActing(null)}
          send={(reason) => offCycleApi.reverse(acting.result.id, reason)}
          onDone={async () => { setActing(null); toast.success(t('ofc.sentForApproval')); await refreshed(); }} />
      )}
    </div>
  );
}

/** Cancel an off-cycle run before review (a regular run is never cancelled here; its period closes with it). */
export function CancelRunButton({ run, onDone }: { run: RunSummary; onDone: () => Promise<unknown> }) {
  const { t } = useText();
  const toast = useToast();
  const { can, writable } = useShell();
  const [open, setOpen] = useState(false);
  if (run.kind === 'regular' || !CANCELLABLE.includes(run.status) || run.calculation?.running || !writable || !can('hrm.pay.run')) return null;
  return (
    <>
      <Button variant="secondary" onPress={() => setOpen(true)}>{t('ofc.run.cancelRun')}</Button>
      {open && (
        <ReasonDialog title={t('ofc.run.cancelRun.title')} help={t('ofc.run.cancelRun.help')} action={t('ofc.run.cancelRun')} onClose={() => setOpen(false)}
          send={(reason) => offCycleApi.cancelRun(run.id, reason)}
          onDone={async () => { setOpen(false); toast.success(t('ofc.run.cancelRun.done')); await onDone(); }} />
      )}
    </>
  );
}
