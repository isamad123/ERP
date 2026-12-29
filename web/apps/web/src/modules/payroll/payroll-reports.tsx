// The payroll reports of a run (slice S1.40b Build item 10; FR-HRM-PAY-29, GHR-06, FR-ADM-DAT-04): choose a run and a report, read its rows and totals as the server worked them out, and export it through the
// export centre. Amounts are shown through the exact-decimal formatter; rows the person's field security hides are counted, not guessed at. Nothing is worked out in the browser.
import { lazy, Suspense, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, type Option } from '@erp/ui';
import { formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { sendText } from '../../api/client';
import { payslipsApi, type ReportAnswer } from '../../api/payslips';
import { useShell } from '../../shell/context';
import { isDenied, useRefusal } from './payslips-support';
import './payslips-messages';

// Loaded when its tab is opened: decisions where a rule was overridden (G7, R-3766).
const PayrollExceptions = lazy(() => import('./payroll-exceptions').then((m) => ({ default: m.PayrollExceptions })));
const exportApi: EngineApi = { send: sendText };
const PAGE = 200;
const FINAL = new Set(['locked', 'paid', 'posted', 'closed']);
const COUNTS = new Set(['employees', 'lines', 'inRun', 'withResult', 'withoutResult', 'paid', 'zeroOrNegativeNet', 'notInPayGroup']);

export default function PayrollReportsPage() {
  const { t } = useText();
  const [tab, setTab] = useState('runs');
  useDocumentTitle(t('rpt.title'));
  return (
    <div className="erp-page">
      <PageHeader title={t('rpt.heading')} />
      <Tabs label={t('rpt.heading')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        { id: 'runs', title: t('rpt.tab.runs'), content: tab === 'runs' ? <RunReports /> : null },
        { id: 'exceptions', title: t('rpt.tab.exceptions'), content: tab === 'exceptions' ? <Suspense fallback={<Skeleton lines={5} />}><PayrollExceptions /></Suspense> : null },
      ]} />
    </div>
  );
}

function RunReports() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const [run, setRun] = useState('');
  const [code, setCode] = useState('register');
  const [offset, setOffset] = useState(0);
  const runs = useQuery({ queryKey: ['hrm', 'report-runs'], queryFn: ({ signal }) => payslipsApi.runs(signal), retry: false });
  const catalogue = useQuery({ queryKey: ['hrm', 'payroll-reports'], queryFn: ({ signal }) => payslipsApi.reports(signal), retry: false });
  const report = useQuery({ queryKey: ['hrm', 'payroll-report', code, run, offset], enabled: run !== '', queryFn: ({ signal }) => payslipsApi.report(code, run, PAGE, offset, signal), retry: false });
  if (runs.isPending || catalogue.isPending || !runs.data || !catalogue.data) {
    const failed = runs.error ?? catalogue.error;
    if (!failed) return <div><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('rpt.loading')}</span></div>;
    return <ErrorPanel message={isDenied(failed) ? t('rpt.denied') : refusal(failed)} />;
  }
  const runOptions: Option[] = runs.data.items.filter((r) => FINAL.has(r.status)).map((r) => ({ id: r.id, label: r.runNo }));
  const reportOptions: Option[] = catalogue.data.reports.map((r) => ({ id: r.code, label: t(`rpt.code.${r.code}` as MessageKey) }));
  const info = catalogue.data.reports.find((r) => r.code === code);
  const exportColumns = (info?.columns ?? []).map((c) => ({ field: c.jsonName, label: t(`rpt.col.${c.jsonName}` as MessageKey) }));
  return (
      <div className="erp-stack">
        <form className="erp-row erp-wrap" role="search" aria-label={t('rpt.heading')} onSubmit={(e) => e.preventDefault()}>
          <SelectField label={t('rpt.run')} options={[{ id: '', label: t('rpt.run.choose') }, ...runOptions]} value={run} onChange={(v) => { setRun(v); setOffset(0); }} />
          <SelectField label={t('rpt.report')} options={reportOptions} value={code} onChange={(v) => { setCode(v); setOffset(0); }} />
          {can('itg.exports.run') && info && run && report.data && (
            <EngineProvider api={exportApi}>
              <ExportButton source={info.exportType} title={t(`rpt.code.${code}` as MessageKey)} companyId={null} columns={exportColumns} query={{ runId: run }} search={null} />
            </EngineProvider>
          )}
        </form>
        {run === '' && <EmptyState title={t('rpt.none')} />}
        {run !== '' && report.isPending && <Skeleton lines={5} />}
        {report.isError && <ErrorPanel title={t('rpt.error')} message={isDenied(report.error) ? t('rpt.denied') : refusal(report.error)} action={isDenied(report.error) ? null : <Button variant="primary" onPress={() => { void report.refetch(); }}>{t('rpt.retry')}</Button>} />}
        {report.data && <ReportTable data={report.data} offset={offset} onPage={setOffset} />}
      </div>
  );
}

function ReportTable({ data, offset, onPage }: { data: ReportAnswer; offset: number; onPage: (n: number) => void }) {
  const { t, has } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const show = (value: string | number | boolean | null | undefined, salary: boolean): string => {
    if (value === null || value === undefined || value === '') return '';
    if (typeof value === 'boolean') return value ? t('rpt.yes') : t('rpt.no');
    return salary && typeof value === 'number' ? formatMoney(String(value), data.currencyCode, lang, numbers) : typeof value === 'number' ? formatInteger(value, numbers) : value;
  };
  const totals = Object.entries(data.totals);
  return (
    <section aria-label={t('rpt.rows')} className="erp-stack">
      <Banner tone="info">{t('rpt.readonly', { run: data.runNo, status: data.runStatus })} {t('rpt.total', { count: formatInteger(data.total, numbers) })}</Banner>
      {data.hiddenRows > 0 && <Banner tone="warning">{t('rpt.hidden', { count: formatInteger(data.hiddenRows, numbers) })}</Banner>}
      {data.rows.length === 0 ? <EmptyState title={t('rpt.empty')} /> : (
        <ScrollRegion label={t('rpt.rows')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t(`rpt.code.${data.code}` as MessageKey)}</caption>
            <thead><tr>{data.columns.map((c) => <th key={c.jsonName} scope="col">{t(`rpt.col.${c.jsonName}` as MessageKey)}</th>)}</tr></thead>
            <tbody>
              {data.rows.map((row, i) => (
                <tr key={i}>{data.columns.map((c, j) => (j === 0 ? <th key={c.jsonName} scope="row"><bdi>{show(row[c.jsonName], false)}</bdi></th> : <td key={c.jsonName}><bdi>{c.jsonName === 'status' && has(`rpt.tot.status_${row.status}`) ? t(`rpt.tot.status_${row.status}` as MessageKey) : show(row[c.jsonName], c.fieldClass === 'salary')}</bdi></td>))}</tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {totals.length > 0 && (
        <>
          <h2 className="erp-h3">{t('rpt.totals')}</h2>
          <dl className="erp-run-facts">{totals.map(([k, v]) => <div key={k}><dt>{has(`rpt.tot.${k}`) ? t(`rpt.tot.${k}` as MessageKey) : k}</dt><dd><bdi>{typeof v !== 'number' ? String(v ?? '') : COUNTS.has(k) || k.startsWith('status_') ? formatInteger(v, numbers) : formatMoney(String(v), data.currencyCode, lang, numbers)}</bdi></dd></div>)}</dl>
        </>
      )}
      {(offset > 0 || data.rows.length === PAGE) && (
        <div className="erp-row">
          <Button variant="secondary" isDisabled={offset === 0} onPress={() => onPage(Math.max(0, offset - PAGE))}>{'‹'}</Button>
          <Button variant="secondary" isDisabled={data.rows.length < PAGE} onPress={() => onPage(offset + PAGE)}>{t('rpt.more')}</Button>
        </div>
      )}
    </section>
  );
}
