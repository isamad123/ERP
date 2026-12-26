// The loan reports (slice S1.41 Build items 5 and 6; FR-HRM-LON-05, LON-07, GHR-06): the outstanding loans in the caller's data scope and the reconciliation of the loan ledger with the
// schedule per company and currency (D-43: no Finance ledger yet, so this report and the outbox events are the feed; Finance's own account is compared once Finance is in use).
// Amounts are salary-class data: a person without that field class sees the counts and the next installments only.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { parseDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs } from '@erp/ui';
import { formatDate, formatDecimal, formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { loansApi, type OutstandingRow, type ReconciliationCompany } from '../../api/loans';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import './loans-messages';
import './loans.css';

const PAGE = 50;

export default function LoanReportsScreen() {
  const { t } = useText();
  const { can, me, activeCompany } = useShell();
  useDocumentTitle(t('loan.rep.title'));
  const allowed = can('hrm.loan_reports.read');
  const [company, setCompany] = useState(activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '');
  const [tab, setTab] = useState('outstanding');
  if (!allowed) return <div className="erp-page"><PageHeader title={t('loan.rep.title')} /><EmptyState title={t('loan.rep.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('loan.rep.title')} />
      <div className="erp-stack">
        {me.companies.length > 1 && <SelectField label={t('loan.rep.company')} options={me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }))} value={company} onChange={setCompany} />}
        <Tabs label={t('loan.rep.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
          { id: 'outstanding', title: t('loan.rep.outstanding'), content: <Outstanding company={company} /> },
          { id: 'reconciliation', title: t('loan.rep.reconciliation'), content: <Reconciliation company={company} /> },
          { id: 'facts', title: t('loan.facts.title'), content: <Facts company={company} /> },
        ]} />
      </div>
    </div>
  );
}

function useFormatters() {
  const { numbers, locale, timeZone } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    day: (iso: string | null) => (iso ? formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers) : ''),
    count: (n: number) => formatInteger(n, numbers),
    money: (v: number | string | undefined, currency: string) => (v === undefined ? '' : formatMoney(String(v), currency, lang, numbers)),
  };
}

function Outstanding({ company }: { company: string }) {
  const { t } = useText();
  const f = useFormatters();
  const [offset, setOffset] = useState(0);
  const [stayedBehind, setStayedBehind] = useState(false);
  const report = useQuery({ queryKey: ['hrm', 'loan-reports', 'outstanding', company, offset, stayedBehind], queryFn: ({ signal }) => loansApi.outstanding(company, { limit: PAGE, offset, stayedBehind }, signal), enabled: !!company, retry: false });
  if (report.isPending) return <Skeleton lines={5} />;
  if (report.isError) return <ErrorPanel message={report.error instanceof ApiProblem && report.error.status === 403 ? t('loan.rep.denied') : t('loan.error.generic')} />;
  const { items, total } = report.data;
  const filter = <CheckboxField label={t('loan.rep.stayedBehind')} isSelected={stayedBehind} onChange={(v) => { setStayedBehind(v); setOffset(0); }} />;
  if (total === 0) return <div className="erp-stack">{filter}<EmptyState title={t('loan.rep.empty')} /></div>;
  const hidden = items.every((i: OutstandingRow) => i.balance === undefined);
  return (
    <div className="erp-stack">
      {filter}
      {hidden && <Banner tone="info">{t('loan.amounts.hidden')}</Banner>}
      <ScrollRegion label={t('loan.rep.outstanding')}>
        <table className="erp-table erp-loan-table">
          <caption className="erp-visually-hidden">{t('loan.rep.outstanding')}</caption>
          <thead><tr>
            <th scope="col">{t('loan.rep.col.loan')}</th><th scope="col">{t('loan.rep.col.employee')}</th><th scope="col">{t('loan.rep.col.type')}</th><th scope="col">{t('loan.col.status')}</th>
            {!hidden && <><th scope="col" className="erp-loan-num">{t('loan.rep.col.principal')}</th><th scope="col" className="erp-loan-num">{t('loan.rep.col.balance')}</th><th scope="col" className="erp-loan-num">{t('loan.rep.col.repayable')}</th></>}
            <th scope="col" className="erp-loan-num">{t('loan.rep.col.left')}</th><th scope="col">{t('loan.rep.col.next')}</th>
          </tr></thead>
          <tbody>
            {items.map((r) => (
              <tr key={r.loanId}>
                <td><Link href={`/payroll/loans/${r.loanId}`}><bdi>{r.loanNo}</bdi></Link></td>
                <td><bdi>{r.employeeNo}</bdi></td><td><bdi>{r.typeCode}</bdi></td><td>{t(`loan.status.${r.status}` as MessageKey)}{r.transferWaiting && <p className="erp-muted">{t(`loan.move.state.${r.transferWaiting}` as MessageKey, { no: '' })}</p>}</td>
                {!hidden && <><td className="erp-loan-num">{f.money(r.principal, r.currencyCode)}</td><td className="erp-loan-num">{f.money(r.balance, r.currencyCode)}</td><td className="erp-loan-num">{f.money(r.repayable, r.currencyCode)}</td></>}
                <td className="erp-loan-num">{f.count(r.installmentsLeft)}</td><td>{f.day(r.nextDue)}</td>
              </tr>))}
          </tbody>
        </table>
      </ScrollRegion>
      <div className="erp-row" role="navigation" aria-label={t('loan.rep.tabs')}>
        <Button variant="quiet" isDisabled={offset === 0} onPress={() => setOffset(Math.max(0, offset - PAGE))}>{t('loan.rep.prev')}</Button>
        <span role="status">{t('loan.rep.paging', { from: f.count(offset + 1), to: f.count(offset + items.length), total: f.count(total) })}</span>
        <Button variant="quiet" isDisabled={offset + items.length >= total} onPress={() => setOffset(offset + PAGE)}>{t('loan.rep.next')}</Button>
      </div>
    </div>
  );
}

function Reconciliation({ company }: { company: string }) {
  const { t } = useText();
  const f = useFormatters();
  const report = useQuery({ queryKey: ['hrm', 'loan-reports', 'reconciliation', company], queryFn: ({ signal }) => loansApi.reconciliation(company, signal), enabled: !!company, retry: false });
  if (report.isPending) return <Skeleton lines={5} />;
  if (report.isError) return <ErrorPanel message={t('loan.error.generic')} />;
  if (report.data.companies.length === 0) return <EmptyState title={t('loan.rep.rec.none')} />;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('loan.rep.rec.note')}</p>
      {report.data.companies.map((c: ReconciliationCompany) => (
        <section key={`${c.companyId}-${c.currencyCode}`} className="erp-stack" aria-label={c.currencyCode}>
          <Banner tone={c.reconciles ? 'success' : 'danger'}>{c.reconciles ? t('loan.rep.rec.ok') : t('loan.rep.rec.bad', { count: f.count(c.differenceCount) })}</Banner>
          <dl className="erp-loan-facts">
            <dt>{t('loan.rep.rec.loans')}</dt><dd>{f.count(c.loans)}</dd>
            {c.disbursed !== undefined && <>
              <dt>{t('loan.rep.rec.disbursed')}</dt><dd>{f.money(c.disbursed, c.currencyCode)}</dd>
              <dt>{t('loan.rep.rec.recovered')}</dt><dd>{f.money(c.recovered, c.currencyCode)}</dd>
              <dt>{t('loan.rep.rec.expected')}</dt><dd>{f.money(c.expectedOutstanding, c.currencyCode)}</dd>
              <dt>{t('loan.rep.rec.outstanding')}</dt><dd><strong>{f.money(c.outstanding, c.currencyCode)}</strong></dd>
              <dt>{t('loan.rep.rec.scheduled')}</dt><dd>{f.money(c.scheduledPrincipalOutstanding, c.currencyCode)}</dd>
            </>}
          </dl>
          {c.differences && c.differences.length > 0 && (
            <ul>{c.differences.map((d) => <li key={d.loanId}><Link href={`/payroll/loans/${d.loanId}`}><bdi>{d.loanNo}</bdi></Link>: {t('loan.rep.rec.diff')} {f.money(d.difference, c.currencyCode)}</li>)}</ul>)}
        </section>))}
    </div>
  );
}

/** S1.75d (FR-HRM-LON-06, R-2054): facts for a tax professional; the page says that nothing is worked out from them. */
function Facts({ company }: { company: string }) {
  const { t } = useText();
  const f = useFormatters();
  const { numbers } = useLocaleSettings();
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const report = useQuery({ queryKey: ['hrm', 'loan-reports', 'facts', company, from, to], queryFn: ({ signal }) => loansApi.benefitFacts(company, from, to, signal), enabled: !!company && !!from && !!to && from <= to, retry: false });
  const data = report.data;
  const percent = (v: number) => formatDecimal(String(v), numbers);
  const code = data?.benchmark.tableCode;
  const hidden = !!data && data.items.length > 0 && data.items.every((i) => i.closingBalance === undefined);
  return (
    <div className="erp-stack">
      <Banner tone="info">{t('loan.facts.note')}</Banner>
      <div className="erp-row erp-wrap">
        <DateField label={t('loan.facts.from')} isRequired value={from ? parseDate(from) : null} onChange={(v) => setFrom(v ? v.toString() : '')} />
        <DateField label={t('loan.facts.to')} isRequired value={to ? parseDate(to) : null} onChange={(v) => setTo(v ? v.toString() : '')} />
      </div>
      {report.isLoading && <Skeleton lines={5} />}
      {report.isError && <ErrorPanel message={report.error instanceof ApiProblem && report.error.status === 403 ? t('loan.rep.denied') : t('loan.error.generic')} />}
      {data && (
        <>
          <section aria-label={t('loan.facts.benchmark')}>
            <h2>{t('loan.facts.benchmark')}</h2>
            {!code ? <p>{t('loan.facts.benchmark.none')}</p> : data.benchmark.versions.length === 0 ? <p>{t('loan.facts.benchmark.missing', { code })}</p>
              : <ul>{data.benchmark.versions.map((v) => <li key={v.versionId}>{t('loan.facts.benchmark.version', { code, day: f.day(v.validFrom), rates: v.rows.filter((r) => r.rate !== null).map((r) => percent(r.rate as number)).join(', ') })}</li>)}</ul>}
          </section>
          {hidden && <Banner tone="info">{t('loan.amounts.hidden')}</Banner>}
          {data.items.length === 0 ? <EmptyState title={t('loan.facts.empty')} /> : (
            <ScrollRegion label={t('loan.facts.title')}>
              <table className="erp-table erp-loan-table"><caption className="erp-visually-hidden">{t('loan.facts.title')}</caption>
                <thead><tr><th scope="col">{t('loan.rep.col.loan')}</th><th scope="col">{t('loan.rep.col.employee')}</th><th scope="col">{t('loan.rep.col.type')}</th><th scope="col" className="erp-loan-num">{t('loan.facts.rate')}</th>
                  {!hidden && <><th scope="col" className="erp-loan-num">{t('loan.facts.opening')}</th><th scope="col" className="erp-loan-num">{t('loan.facts.closing')}</th><th scope="col" className="erp-loan-num">{t('loan.facts.interest')}</th></>}</tr></thead>
                <tbody>{data.items.map((r) => (
                  <tr key={r.loanId}><td><Link href={`/payroll/loans/${r.loanId}`}><bdi>{r.loanNo}</bdi></Link></td><td><bdi>{r.employeeNo}</bdi></td><td><bdi>{r.typeCode}</bdi></td><td className="erp-loan-num">{percent(r.annualInterestPercent)}</td>
                    {!hidden && <><td className="erp-loan-num">{f.money(r.openingBalance, r.currencyCode)}</td><td className="erp-loan-num">{f.money(r.closingBalance, r.currencyCode)}</td><td className="erp-loan-num">{f.money(r.interestCharged, r.currencyCode)}</td></>}</tr>))}
                </tbody>
              </table>
            </ScrollRegion>)}
        </>)}
    </div>
  );
}
