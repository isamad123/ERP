// Every company's payroll on one screen (slice S1.75b, R-2069; FR-HRM-PAY-37, FR-XM-27, GHR-06): per company its pay groups with the period that holds the chosen day, the runs with their
// stage, open problems, payments and journal. An amount is one run's, in its own currency, and only what the server sends; nothing is added up across companies.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { nameIn, useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatInteger, formatMoney, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payApi, type CompanyPayRow, type CompanyRun } from '../../api/pay';
import { companyName, useShell } from '../../shell/context';
import { PeriodRatesDialog, useDay } from './pay-rates';
import { RUNS_PATH, RUN_CHIP, useCodeText } from './run-support';
import './pay-messages';
import './runs-messages';

export default function PayCompaniesScreen() {
  const { t } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  useDocumentTitle(t('pay.co.title'));
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [rates, setRates] = useState<CompanyPayRow | null>(null);
  const overview = useQuery({ queryKey: ['hrm', 'pay', 'companies', day?.toString() ?? ''], queryFn: () => payApi.companies(day?.toString() ?? null), refetchOnMount: 'always' });
  const problem = overview.error instanceof ApiProblem ? overview.error : null;
  const items = overview.data?.items ?? [];
  const companies = [...new Set(items.map((i) => i.companyId))];
  const name = (id: string) => { const c = me.companies.find((x) => x.id === id); return c ? companyName(c, locale) : id; };
  return (
    <div className="erp-page">
      <PageHeader title={t('pay.co.title')} description={t('pay.co.description')} />
      <DateField label={t('pay.co.day')} help={t('pay.co.day.help')} value={day} onChange={(v) => setDay(v ? parseDate(v.toString()) : null)} />
      {overview.isPending && <Skeleton lines={6} />}
      {overview.isError && <ErrorPanel message={problem?.status === 403 ? t('pay.co.denied') : t('pay.co.loadError')} reference={problem?.reference ?? null}
        action={<Button variant="primary" onPress={() => { void overview.refetch(); }}>{t('common.retry')}</Button>} />}
      {overview.isSuccess && items.length === 0 && <EmptyState title={t('pay.co.empty')}>{t('pay.co.empty.help')}</EmptyState>}
      {overview.data?.more && <Banner tone="info">{t('pay.co.more')}</Banner>}
      {companies.map((id) => (
        <section key={id} className="erp-stack" aria-label={name(id)}>
          <h2><bdi>{name(id)}</bdi></h2>
          <ScrollRegion className="erp-table-scroll" label={t('pay.co.table', { company: name(id) })}>
            <table className="erp-table" aria-label={t('pay.co.table', { company: name(id) })}>
              <thead><tr>
                <th scope="col">{t('pay.co.col.group')}</th><th scope="col">{t('pay.co.col.period')}</th><th scope="col">{t('pay.co.col.run')}</th><th scope="col">{t('pay.co.col.problems')}</th>
                <th scope="col">{t('pay.co.col.total')}</th><th scope="col">{t('pay.co.col.payments')}</th><th scope="col">{t('pay.co.col.journal')}</th>
              </tr></thead>
              <tbody>{items.filter((i) => i.companyId === id).map((row) => <GroupRows key={row.payGroupId} row={row} onRates={() => setRates(row)} />)}</tbody>
            </table>
          </ScrollRegion>
        </section>))}
      {rates?.period && <PeriodRatesDialog periodId={rates.period.id} group={rates.code} onClose={() => setRates(null)} />}
    </div>
  );
}

function GroupRows({ row, onRates }: { row: CompanyPayRow; onRates: () => void }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const day = useDay();
  const span = Math.max(1, row.runs.length);
  const head = <>
    <th scope="rowgroup" rowSpan={span}><span className="erp-stack"><span className="erp-code">{row.code}</span><span className="erp-small erp-muted">{nameIn(row.nameI18n, locale)}, <bdi>{row.currencyCode}</bdi></span></span></th>
    <td rowSpan={span}>
      <span className="erp-stack">
        <span>{row.period ? `${day(row.period.startDate)} – ${day(row.period.endDate)}` : t('pay.co.noPeriod')}</span>
        {row.missingRates.length > 0 && <StatusChip status="blocked" label={t('pay.co.missing', { currencies: row.missingRates.join(', ') })} />}
        {row.period && can('hrm.pay_period_rates.read', row.companyId) && (
          <span className="erp-row"><Button variant="quiet" aria-label={t('pay.rate.open.aria', { period: day(row.period.startDate), group: row.code })} onPress={onRates}>{t('pay.rate.open')}</Button></span>)}
      </span>
    </td></>;
  if (row.runs.length === 0) return <tr>{head}<td colSpan={5}><span className="erp-muted">{t('pay.co.noRun')}</span></td></tr>;
  return row.runs.map((run, n) => <tr key={run.id}>{n === 0 && head}<RunCells run={run} /></tr>);
}

function RunCells({ run }: { run: CompanyRun }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const codes = useCodeText();
  const count = (n: number) => formatInteger(n, numbers);
  const problems = [
    run.incomplete > 0 && t('pay.co.problems.incomplete', { count: count(run.incomplete) }),
    run.blocking > 0 && t('pay.co.problems.blocking', { count: count(run.blocking) }),
    run.warnings > 0 && t('pay.co.problems.warnings', { count: count(run.warnings) }),
  ].filter((x) => x !== false);
  return (
    <>
      <td><span className="erp-stack"><Link className="erp-link" to={`${RUNS_PATH}/${run.id}`} aria-label={t('pay.co.openRun', { run: run.runNo })}><bdi>{run.runNo}</bdi></Link>
        <StatusChip status={RUN_CHIP[run.status] ?? 'info'} label={codes.stage(run.status)} /></span></td>
      <td>{problems.length === 0 ? <span className="erp-muted">{t('pay.co.problems.none')}</span> : <span className="erp-stack">{problems.map((p) => <span key={p}>{p}</span>)}</span>}</td>
      <td>{run.totals?.net === null || run.totals?.net === undefined ? '' : formatMoney(String(run.totals.net), run.currencyCode, locale === 'ur' ? 'ur' : 'en', numbers)}</td>
      <td>{run.payments === null ? '' : run.payments.batches === 0 ? <span className="erp-muted">{t('pay.co.payments.none')}</span>
        : t('pay.co.payments.paid', { paid: count(run.payments.paid), count: count(run.payments.batches) })}</td>
      <td>{!run.journal || run.journal.waiting + run.journal.exported === 0 ? '' : t(run.journal.waiting > 0 ? 'pay.co.journal.waiting' : 'pay.co.journal.exported')}</td>
    </>
  );
}
