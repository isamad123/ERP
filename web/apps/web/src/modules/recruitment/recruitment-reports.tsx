// The recruitment reports and the costs of hiring (slice S1.66d item 21; FR-HRM-REC-14): time to fill, time in stage, source effectiveness, offer acceptance, pipeline conversion and cost per
// hire, as the server computes them (exact decimal text), and the costs a recruiter types per requisition, the only source of cost per hire. The server decides what is visible: the data scope
// of the requisition applies to every row, and no row names a person.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, DateField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { REPORT_CODES, reportsApi, type Cell, type ReportCode } from '../../api/recruitment-reports';
import { recruitmentApi } from '../../api/recruitment';
import { useShell } from '../../shell/context';
import './recruitment-reports-messages';

const exportApi: EngineApi = { send: sendText };
const KEY = ['hrm', 'recruitment', 'reports'];
const DATED: ReportCode[] = ['time_to_fill', 'offer_acceptance'];

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(e.key) ?? t('rrp.err.other') : t('rrp.err.other'));
}

const isoDay = (v: { toString(): string } | null) => (v ? v.toString() : null);

/** The text of a cell: a rate is a percent, a null is a dash; counts and exact decimals are shown as the server sent them. */
function show(key: string, value: Cell): string {
  if (value === null || value === undefined) return '–';
  if (key.endsWith('Rate')) return `${String(value)} %`;
  return String(value);
}

export function ReportsTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can } = useShell();
  const [code, setCode] = useState<ReportCode>('time_to_fill');
  const [from, setFrom] = useState<string | null>(null);
  const [to, setTo] = useState<string | null>(null);
  const report = useQuery({
    queryKey: [...KEY, code, companyId, from, to],
    queryFn: ({ signal }) => reportsApi.run(code, { companyId, from: DATED.includes(code) ? from : null, to: DATED.includes(code) ? to : null }, signal),
  });
  const rows = report.data;
  return (
    <div className="erp-stack">
      <div className="erp-careers-actions">
        <SelectField label={t('rrp.report')} options={REPORT_CODES.map((c) => ({ id: c, label: t(`rrp.name.${c}` as 'rrp.name.time_to_fill') }))} value={code} onChange={(v) => v && setCode(v as ReportCode)} />
        {DATED.includes(code) && (
          <>
            <DateField label={t('rrp.from')} value={from ? parseDate(from) : null} onChange={(v) => setFrom(isoDay(v))} />
            <DateField label={t('rrp.to')} value={to ? parseDate(to) : null} onChange={(v) => setTo(isoDay(v))} />
          </>
        )}
        {can('itg.exports.run') && rows && (
          <EngineProvider api={exportApi}>
            <ExportButton source={`hrm.rpt_rec_${code}`} title={t(`rrp.name.${code}` as 'rrp.name.time_to_fill')} companyId={companyId || null} columns={rows.columns.filter((c) => c !== 'stageId').map((c) => ({ field: c, label: t(`rrp.col.${c}` as 'rrp.col.status') }))}
              query={{ companyId, from: DATED.includes(code) ? from : null, to: DATED.includes(code) ? to : null }} />
          </EngineProvider>
        )}
      </div>
      <p className="erp-muted">{t(`rrp.help.${code}` as 'rrp.help.time_to_fill')}</p>
      {report.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('rrp.loading')}</span></>}
      {report.isError && <ErrorPanel message={report.error instanceof ApiProblem && report.error.status === 403 ? t('rrp.denied') : t('rrp.error')} reference={report.error instanceof ApiProblem ? report.error.reference : null} action={<Button onPress={() => { void report.refetch(); }}>{t('rrp.retry')}</Button>} />}
      {rows && rows.items.length === 0 && <EmptyState title={t('rrp.empty')} />}
      {rows && rows.items.length > 0 && (
        <ScrollRegion label={t(`rrp.name.${code}` as 'rrp.name.time_to_fill')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t(`rrp.name.${code}` as 'rrp.name.time_to_fill')}</caption>
            <thead><tr>{rows.columns.map((c) => <th key={c} scope="col">{t(`rrp.col.${c}` as 'rrp.col.status')}</th>)}</tr></thead>
            <tbody>{rows.items.map((r, i) => <tr key={i}>{rows.columns.map((c) => <td key={c}>{show(c, r[c] ?? null)}</td>)}</tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      {rows?.summary && <Summary summary={rows.summary} />}
      {can('hrm.recruitment_reports.read', companyId) && <Costs companyId={companyId} />}
    </div>
  );
}

function Summary({ summary }: { summary: Record<string, unknown> }) {
  const { t } = useText();
  const flat = Object.entries(summary).filter(([, v]) => !Array.isArray(v) && typeof v !== 'object');
  const byCurrency = Array.isArray(summary['byCurrency']) ? (summary['byCurrency'] as Record<string, Cell>[]) : [];
  return (
    <section aria-labelledby="rrp-summary">
      <h3 id="rrp-summary">{t('rrp.summary')}</h3>
      <dl className="erp-careers-grid">
        {flat.map(([k, v]) => <div key={k}><dt>{t(`rrp.col.${k}` as 'rrp.col.status')}</dt><dd>{show(k, v as Cell)}</dd></div>)}
      </dl>
      {byCurrency.map((c) => (
        <p key={String(c['currencyCode'])}>{String(c['currencyCode'])}: {t('rrp.col.totalCost')} {String(c['totalCost'])}, {t('rrp.col.hires')} {String(c['hires'])}, {t('rrp.col.costPerHire')} {show('costPerHire', c['costPerHire'] ?? null)}</p>
      ))}
    </section>
  );
}

/** The costs of one requisition: typed by people, the only source of cost per hire. */
function Costs({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const requisitions = useQuery({ queryKey: [...KEY, 'requisitions', companyId], queryFn: ({ signal }) => recruitmentApi.requisitions(companyId, null, signal) });
  const [requisition, setRequisition] = useState<string | null>(null);
  const costs = useQuery({ queryKey: [...KEY, 'costs', requisition], queryFn: ({ signal }) => reportsApi.costs(requisition ?? '', signal), enabled: requisition !== null });
  const [kind, setKind] = useState('');
  const [amount, setAmount] = useState('');
  const [day, setDay] = useState<string | null>(null);
  const [note, setNote] = useState('');
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: KEY }); };
  const add = useMutation({
    mutationFn: () => reportsApi.addCost(requisition ?? '', { kind: kind.trim(), amount: amount.trim(), incurredOn: day ?? '', note: note.trim() || null }),
    onSuccess: async () => { setKind(''); setAmount(''); setNote(''); await refresh(); },
  });
  const remove = useMutation({ mutationFn: (id: string) => reportsApi.removeCost(requisition ?? '', id), onSuccess: refresh });
  const mayType = writable && can('hrm.requisition_costs.manage', companyId);
  return (
    <section aria-labelledby="rrp-costs" className="erp-stack">
      <h3 id="rrp-costs">{t('rrp.costs')}</h3>
      <p className="erp-muted">{t('rrp.costsHelp')}</p>
      <SelectField label={t('rrp.requisition')} options={(requisitions.data?.items ?? []).filter((r) => r.requisitionNo).map((r) => ({ id: r.id, label: `${r.requisitionNo} · ${r.jobTitle}` }))} value={requisition} onChange={setRequisition} />
      {requisition && costs.isPending && <Skeleton lines={2} />}
      {costs.isError && <Banner tone="danger">{refusal(costs.error)}</Banner>}
      {costs.data && costs.data.items.length === 0 && <EmptyState title={t('rrp.costsEmpty')} />}
      {costs.data && costs.data.items.length > 0 && (
        <ScrollRegion label={t('rrp.costs')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rrp.costs')}</caption>
            <thead><tr><th scope="col">{t('rrp.col.kind')}</th><th scope="col">{t('rrp.col.amount')}</th><th scope="col">{t('rrp.col.incurredOn')}</th><th scope="col">{t('rrp.col.note')}</th><th scope="col"><span className="erp-visually-hidden">{t('rrp.actions')}</span></th></tr></thead>
            <tbody>
              {costs.data.items.map((c) => (
                <tr key={c.id}>
                  <td>{c.kind}</td><td>{c.amount} {c.currencyCode}</td><td>{c.incurredOn}</td><td>{c.note ?? ''}</td>
                  <td>{mayType && <Button variant="quiet" isPending={remove.isPending} onPress={() => remove.mutate(c.id)}>{t('rrp.remove')}</Button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {requisition && mayType && (
        <div className="erp-stack">
          <TextField label={t('rrp.col.kind')} value={kind} onChange={setKind} maxLength={40} />
          <TextField label={t('rrp.col.amount')} value={amount} onChange={setAmount} inputMode="numeric" help={t('rrp.amountHelp')} />
          <DateField label={t('rrp.col.incurredOn')} value={day ? parseDate(day) : null} onChange={(v) => setDay(isoDay(v))} />
          <TextField label={t('rrp.col.note')} value={note} onChange={setNote} maxLength={1000} />
          {(add.isError || remove.isError) && <Banner tone="danger">{refusal(add.error ?? remove.error)}</Banner>}
          <div><Button variant="primary" isPending={add.isPending} isDisabled={!kind.trim() || !amount.trim() || !day} onPress={() => add.mutate()}>{t('rrp.add')}</Button></div>
        </div>
      )}
    </section>
  );
}
