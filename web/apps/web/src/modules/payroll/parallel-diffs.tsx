// The differences and the report of a comparison (slice S1.62a; FR-HRM-PAY-35, FR-XM-32, GHR-06): the rows with their class and the server's hints, accepting with a reason and handing a row to a person, and
// the head figures with their tables (no chart: tables only), the export through the export engine and the print through the browser (R-656). Amounts are shown only when the server sent them.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Printer } from 'lucide-react';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { DIFFERENCE_CLASSES, parallelApi, type Difference, type DifferenceFilter, type ParallelRun } from '../../api/parallel';
import { useRefusal, useShown } from './parallel-common';
import { useShell } from '../../shell/context';
import './runs.css';
import './parallel.css';

const KEY = ['hrm', 'parallel'];
const PAGE = 50;
const exportApi: EngineApi = { send: sendText };

function Failed({ error, retry, label }: { error: unknown; retry: () => void; label: string }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('par.denied') : label} reference={error instanceof ApiProblem ? error.reference : null} action={denied ? undefined : <Button variant="secondary" onPress={retry}>{t('par.retry')}</Button>} />;
}

export function Differences({ run, companyId }: { run: ParallelRun; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const [klass, setKlass] = useState<string | null>(null);
  const [accepted, setAccepted] = useState<boolean | null>(null);
  const [unexplained, setUnexplained] = useState(false);
  const [offset, setOffset] = useState(0);
  const [picked, setPicked] = useState<string[]>([]);
  const filter: DifferenceFilter = { class: klass, accepted, unexplained, offset, limit: PAGE };
  const page = useQuery({ queryKey: [...KEY, 'differences', run.id, run.compareNo, klass, accepted, unexplained, offset], queryFn: ({ signal }) => parallelApi.differences(run.id, filter, signal) });
  const mayWrite = writable && can('hrm.parallel_runs.manage', companyId) && run.status === 'compared';
  const refilter = (fn: () => void) => { fn(); setOffset(0); setPicked([]); };
  if (run.status === 'draft' || run.status === 'imported') return <EmptyState title={t('par.diff.notCompared')} />;
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap erp-par-filters">
        <SelectField label={t('par.diff.filter.class')} options={[{ id: '', label: t('par.diff.filter.all') }, ...DIFFERENCE_CLASSES.map((c) => ({ id: c, label: t(`par.class.${c}` as MessageKey) }))]} value={klass ?? ''} onChange={(id) => refilter(() => setKlass(id || null))} />
        <SelectField label={t('par.diff.filter.accepted')} options={[{ id: '', label: t('par.diff.filter.all') }, { id: 'yes', label: t('par.diff.accepted.yes') }, { id: 'no', label: t('par.diff.accepted.no') }]}
          value={accepted === null ? '' : accepted ? 'yes' : 'no'} onChange={(id) => refilter(() => setAccepted(id === '' ? null : id === 'yes'))} />
        <CheckboxField label={t('par.diff.filter.unexplained')} isSelected={unexplained} onChange={(on) => refilter(() => setUnexplained(on))} />
      </div>
      {mayWrite && (
        <div className="erp-row erp-wrap">
          <AcceptDialog run={run} ids={picked} accept onDone={() => setPicked([])} />
          <AcceptDialog run={run} ids={picked} accept={false} onDone={() => setPicked([])} />
          <AssignDialog run={run} ids={picked} onDone={() => setPicked([])} />
          <span className="erp-muted" role="status">{t('par.diff.picked', { count: picked.length })}</span>
        </div>
      )}
      {page.isPending ? <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('par.loading')}</span></>
        : page.isError ? <Failed error={page.error} retry={() => { void page.refetch(); }} label={t('par.error')} />
        : page.data.items.length === 0 ? <EmptyState title={t('par.diff.empty')} />
        : (
          <>
            <ScrollRegion label={t('par.diff.table')}>
              <table className="erp-table erp-run-table">
                <caption className="erp-visually-hidden">{t('par.diff.table')}</caption>
                <thead>
                  <tr>
                    {mayWrite && <th scope="col"><span className="erp-visually-hidden">{t('par.diff.col.select')}</span></th>}
                    <th scope="col">{t('par.diff.col.employee')}</th><th scope="col">{t('par.diff.col.component')}</th><th scope="col">{t('par.diff.col.class')}</th>
                    <th scope="col" className="erp-par-num">{t('par.diff.col.legacy')}</th><th scope="col" className="erp-par-num">{t('par.diff.col.ours')}</th><th scope="col" className="erp-par-num">{t('par.diff.col.difference')}</th>
                    <th scope="col">{t('par.diff.col.hints')}</th><th scope="col">{t('par.diff.col.state')}</th>
                  </tr>
                </thead>
                <tbody>
                  {page.data.items.map((d) => <Row key={`${d.id}-${d.rowVersion}`} d={d} selectable={mayWrite} isPicked={picked.includes(d.id)}
                    onPick={(on) => setPicked((p) => (on ? [...p, d.id] : p.filter((x) => x !== d.id)))} />)}
                </tbody>
              </table>
            </ScrollRegion>
            <div className="erp-row erp-wrap">
              <Button variant="secondary" isDisabled={offset === 0} onPress={() => { setOffset(Math.max(0, offset - PAGE)); setPicked([]); }}>{t('par.diff.prev')}</Button>
              <span className="erp-muted" role="status">{t('par.diff.range', { from: shown.count(offset + 1), to: shown.count(offset + page.data.items.length), total: shown.count(page.data.total) })}</span>
              <Button variant="secondary" isDisabled={offset + PAGE >= page.data.total} onPress={() => { setOffset(offset + PAGE); setPicked([]); }}>{t('par.diff.next')}</Button>
            </div>
          </>
        )}
    </div>
  );
}

function Row({ d, selectable, isPicked, onPick }: { d: Difference; selectable: boolean; isPicked: boolean; onPick: (on: boolean) => void }) {
  const { t } = useText();
  const shown = useShown();
  const label = `${d.employeeNo ?? d.employeeKey ?? ''} ${d.isNet ? t('par.net') : d.componentCode ?? ''}`.trim();
  const amount = (v: Difference['legacyAmount']) => (v === undefined ? t('par.notShown') : shown.money(v, d.currencyCode));
  return (
    <tr>
      {selectable && <td><CheckboxField label={t('par.diff.select', { name: label })} isSelected={isPicked} onChange={onPick} /></td>}
      <th scope="row">{d.employeeNo ?? d.employeeKey ?? ''}{d.employeeNo && d.employeeKey && d.employeeKey !== d.employeeNo ? <span className="erp-muted"> · {d.employeeKey}</span> : null}</th>
      <td>{d.isNet ? t('par.net') : d.componentCode ?? ''}</td>
      <td>{t(`par.class.${d.class}` as MessageKey)}</td>
      <td className="erp-par-num">{amount(d.legacyAmount)}</td>
      <td className="erp-par-num">{amount(d.ourAmount)}</td>
      <td className="erp-par-num">{amount(d.difference)}</td>
      <td>
        {d.hints && d.hints.length > 0 ? (
          <ul className="erp-par-hint">
            {d.hints.map((h) => (
              <li key={h.code}>{t(`par.hint.${h.code}` as MessageKey)}{Object.keys(h.evidence ?? {}).length > 0 ? <span className="erp-muted"> ({Object.entries(h.evidence).map(([k, v]) => `${k}: ${String(v)}`).join(', ')})</span> : null}</li>
            ))}
          </ul>
        ) : null}
      </td>
      <td>
        {d.accepted ? <>{t('par.diff.accepted.yes')}{d.acceptedReason ? <span className="erp-muted"> · {d.acceptedReason}</span> : null}</> : t('par.diff.accepted.no')}
        {d.assignedTo ? <div className="erp-muted">{t('par.diff.assigned', { who: d.assignedTo })}{d.comment ? ` · ${d.comment}` : ''}</div> : null}
      </td>
    </tr>
  );
}

function AcceptDialog({ run, ids, accept, onDone }: { run: ParallelRun; ids: string[]; accept: boolean; onDone: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => parallelApi.accept(run.id, ids, reason.trim(), accept),
    onSuccess: async () => { toast.success(t(accept ? 'par.accept.done' : 'par.unaccept.done')); setReason(''); onDone(); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const title = t(accept ? 'par.accept' : 'par.unaccept');
  return (
    <Dialog title={title} trigger={<Button variant="secondary" isDisabled={ids.length === 0}>{title}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('par.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={!reason.trim()} onPress={() => save.mutate(undefined, { onSuccess: close })}>{t('par.accept.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p>{t('par.accept.intro', { count: ids.length })}</p>
        <TextField label={t('par.accept.reason')} isRequired value={reason} onChange={setReason} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}

function AssignDialog({ run, ids, onDone }: { run: ParallelRun; ids: string[]; onDone: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [who, setWho] = useState('');
  const [comment, setComment] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => parallelApi.assign(run.id, ids, who.trim() || null, comment.trim() || null),
    onSuccess: async () => { toast.success(t('par.assign.done')); setWho(''); setComment(''); onDone(); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('par.assign')} trigger={<Button variant="secondary" isDisabled={ids.length === 0}>{t('par.assign')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('par.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={!who.trim() && !comment.trim()} onPress={() => save.mutate(undefined, { onSuccess: close })}>{t('par.assign.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p>{t('par.accept.intro', { count: ids.length })}</p>
        <TextField label={t('par.assign.who')} help={t('par.assign.who.help')} value={who} onChange={setWho} />
        <TextField label={t('par.assign.comment')} value={comment} onChange={setComment} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}

export function ReportPanel({ run, companyId }: { run: ParallelRun; companyId: string }) {
  const { t } = useText();
  const { can } = useShell();
  const shown = useShown();
  const report = useQuery({ queryKey: [...KEY, 'report', run.id, run.compareNo, run.status], queryFn: ({ signal }) => parallelApi.report(run.id, signal), enabled: run.status === 'compared' || run.status === 'signed_off' || run.status === 'superseded' });
  if (run.status === 'draft' || run.status === 'imported') return <EmptyState title={t('par.diff.notCompared')} />;
  if (report.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('par.loading')}</span></>;
  if (report.isError) return <Failed error={report.error} retry={() => { void report.refetch(); }} label={t('par.error')} />;
  const r = report.data;
  const h = r.head;
  const currency = r.run.currencyCode;
  const lang = shown.lang;
  return (
    <div className="erp-stack" role="region" aria-label={t('par.report.title')}>
      <div className="erp-row erp-wrap erp-par-noprint">
        {can('itg.exports.run') && (
          <EngineProvider api={exportApi}>
            <ExportButton source="hrm.rpt_parallel_differences" title={t('par.report.export.title')} companyId={companyId} query={{ parallelRunId: run.id }}
              columns={[
                { field: 'employeeNo', label: t('par.diff.col.employee') }, { field: 'componentCode', label: t('par.diff.col.component') }, { field: 'class', label: t('par.diff.col.class') },
                { field: 'legacyAmount', label: t('par.diff.col.legacy') }, { field: 'ourAmount', label: t('par.diff.col.ours') }, { field: 'difference', label: t('par.diff.col.difference') },
              ]} />
          </EngineProvider>
        )}
        <Button variant="secondary" icon={<Printer size={16} aria-hidden="true" className="erp-mirror" />} onPress={() => { window.print(); }}>{t('par.report.print')}</Button>
      </div>
      <h2>{t('par.report.heading', { label: r.run.legacyLabel, version: shown.count(r.run.versionNo) })}</h2>
      <dl className="erp-run-facts" aria-label={t('par.report.head')}>
        <dt>{t('par.report.employees')}</dt><dd>{shown.count(h.employees)}</dd>
        <dt>{t('par.report.matching')}</dt><dd>{shown.count(h.matching)}</dd>
        <dt>{t('par.report.within')}</dt><dd>{shown.count(h.withinTolerance)}</dd>
        <dt>{t('par.report.accepted')}</dt><dd>{shown.count(h.accepted)}</dd>
        <dt>{t('par.report.differing')}</dt><dd>{shown.count(h.differing)}</dd>
        <dt>{t('par.report.percent')}</dt><dd>{h.matchingFraction === null ? t('par.notShown') : t('par.percent', { value: shown.fraction(h.matchingFraction) })}</dd>
        <dt>{t('par.report.netDifference')}</dt><dd>{h.totalNetDifference === null || h.totalNetDifference === undefined ? t('par.notShown') : shown.money(h.totalNetDifference, currency)}</dd>
        {h.acceptedRows > 0 && <><dt>{t('par.report.acceptedNet')}</dt><dd>{h.acceptedNetDifference === null ? t('par.notShown') : shown.money(h.acceptedNetDifference, currency)}</dd></>}
        <dt>{t('par.report.unexplained')}</dt><dd>{shown.count(h.unexplained)}</dd>
        <dt>{t('par.report.tolerance')}</dt>
        <dd>{r.tolerance.tolerancePercent === null || r.tolerance.tolerancePercent === undefined ? t('par.tolerance.none') : t('par.percent', { value: shown.percentOfFraction(r.tolerance.tolerancePercent) })}
          {r.tolerance.toleranceAmount !== null && r.tolerance.toleranceAmount !== undefined ? ` · ${shown.money(r.tolerance.toleranceAmount, currency)}` : ''}</dd>
      </dl>
      <ScrollRegion label={t('par.report.byClass')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('par.report.byClass')}</caption>
          <thead><tr><th scope="col">{t('par.diff.col.class')}</th><th scope="col" className="erp-par-num">{t('par.report.rows')}</th></tr></thead>
          <tbody>{DIFFERENCE_CLASSES.filter((c) => (h.byClass[c] ?? 0) > 0).map((c) => <tr key={c}><th scope="row">{t(`par.class.${c}` as MessageKey)}</th><td className="erp-par-num">{shown.count(h.byClass[c] ?? 0)}</td></tr>)}</tbody>
        </table>
      </ScrollRegion>
      <ScrollRegion label={t('par.report.byComponent')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('par.report.byComponent')}</caption>
          <thead><tr><th scope="col">{t('par.diff.col.component')}</th><th scope="col" className="erp-par-num">{t('par.report.rows')}</th><th scope="col" className="erp-par-num">{t('par.report.attention')}</th><th scope="col" className="erp-par-num">{t('par.report.unexplained')}</th><th scope="col" className="erp-par-num">{t('par.report.totalDifference')}</th></tr></thead>
          <tbody>
            {r.byComponent.map((c) => (
              <tr key={c.componentId}><th scope="row">{c.code}</th><td className="erp-par-num">{shown.count(c.rows)}</td><td className="erp-par-num">{shown.count(c.needAttention)}</td><td className="erp-par-num">{shown.count(c.unexplained)}</td>
                <td className="erp-par-num">{c.totalDifference === null || c.totalDifference === undefined ? t('par.notShown') : shown.money(c.totalDifference, currency)}</td></tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      <ScrollRegion label={t('par.report.byUnit')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('par.report.byUnit')}</caption>
          <thead><tr><th scope="col">{t('par.report.unit')}</th><th scope="col" className="erp-par-num">{t('par.report.employees')}</th><th scope="col" className="erp-par-num">{t('par.report.unexplained')}</th></tr></thead>
          <tbody>{r.byUnit.map((u) => <tr key={u.unitId}><th scope="row">{u.name?.[lang] ?? Object.values(u.name ?? {})[0] ?? u.code}</th><td className="erp-par-num">{shown.count(u.employees)}</td><td className="erp-par-num">{shown.count(u.unexplained)}</td></tr>)}</tbody>
        </table>
      </ScrollRegion>
      <h3>{t('par.report.unexplainedList')}</h3>
      {r.unexplained.length === 0 ? <EmptyState title={t('par.report.noneUnexplained')} /> : (
        <>
          <ScrollRegion label={t('par.report.unexplainedList')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('par.report.unexplainedList')}</caption>
              <thead><tr><th scope="col">{t('par.diff.col.employee')}</th><th scope="col">{t('par.diff.col.component')}</th><th scope="col">{t('par.diff.col.class')}</th><th scope="col" className="erp-par-num">{t('par.diff.col.difference')}</th></tr></thead>
              <tbody>
                {r.unexplained.map((d) => (
                  <tr key={d.id}><th scope="row">{d.employeeNo ?? d.employeeKey ?? ''}</th><td>{d.isNet ? t('par.net') : d.componentCode ?? ''}</td><td>{t(`par.class.${d.class}` as MessageKey)}</td>
                    <td className="erp-par-num">{d.difference === undefined ? t('par.notShown') : shown.money(d.difference, d.currencyCode)}</td></tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {h.unexplained > r.unexplainedShown && <p className="erp-muted">{t('par.report.shown', { shown: shown.count(r.unexplainedShown), total: shown.count(h.unexplained) })}</p>}
        </>
      )}
    </div>
  );
}
