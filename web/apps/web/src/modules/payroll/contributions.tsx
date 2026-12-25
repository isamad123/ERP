// Contributions (slice S1.37 Build item 9; FR-HRM-PAY-20, GHR-06): the contribution summary of a run (per scheme and province, and the shares per employee) and the people of the
// company who may be missing a scheme's registration. Every figure is the server's (the calculation's own shares, read from each employee's frozen snapshot); an amount the person may not
// read is not in the answer and the screen says so, never a zero. Registrations themselves are recorded on the employee's statutory registrations tab (S1.20d), never from here.
import { useState } from 'react';
import { Link, useSearchParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, type Option } from '@erp/ui';
import { formatDate, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { contributionsApi, type ContributionSummary, type SchemeTotal } from '../../api/contributions';
import { useShell } from '../../shell/context';
import { isDenied, useAmount, useRefusal } from './contributions-support';
import PreviewTab from './contributions-preview';
import './pay-messages';
import './contributions.css';

const CALCULATED = new Set(['calculated', 'validated', 'in_review', 'approved', 'locked', 'paid', 'posted', 'closed']);

export default function ContributionsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('pay.contrib.title'));
  const tabs = [
    ...(can('hrm.pay.results.read') ? [{ id: 'summary', title: t('pay.contrib.tab.summary'), content: <SummaryTab /> }] : []),
    ...(can('hrm.employment_statutory_registrations.read') ? [{ id: 'missing', title: t('pay.contrib.tab.missing'), content: <MissingTab /> }] : []),
    ...(can('hrm.pay.results.read') && can('hrm.policies.read') ? [{ id: 'preview', title: t('pay.contrib.tab.preview'), content: <PreviewTab /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('pay.contrib.title')} description={t('pay.contrib.description')} />
      {tabs.length === 0 ? <EmptyState title={t('pay.contrib.denied')} /> : <Tabs label={t('pay.contrib.title')} tabs={tabs} />}
    </div>
  );
}

function SummaryTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const [params] = useSearchParams();
  const [run, setRun] = useState(() => params.get('run') ?? '');
  const [page, setPage] = useState(1);
  const runs = useQuery({ queryKey: ['hrm', 'contribution-runs'], queryFn: ({ signal }) => contributionsApi.runs(signal), retry: false });
  const summary = useQuery({ queryKey: ['hrm', 'contributions', run, page], enabled: run !== '', queryFn: ({ signal }) => contributionsApi.summary(run, null, page, signal), retry: false });
  if (runs.isPending) return <div className="erp-stack"><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('pay.contrib.loading')}</span></div>;
  if (runs.isError) return <ErrorPanel level={2} message={isDenied(runs.error) ? t('pay.contrib.denied') : refusal(runs.error)} />;
  const options: Option[] = runs.data.filter((r) => CALCULATED.has(r.status) || r.id === run).map((r) => ({ id: r.id, label: r.runNo }));
  return (
    <div className="erp-stack">
      <form className="erp-row erp-wrap" role="search" aria-label={t('pay.contrib.run')} onSubmit={(e) => e.preventDefault()}>
        <SelectField label={t('pay.contrib.run')} options={[{ id: '', label: t('pay.contrib.run.choose') }, ...options]} value={run} onChange={(v) => { setRun(v); setPage(1); }} />
      </form>
      {run === '' && <EmptyState title={t('pay.contrib.run.none')} />}
      {run !== '' && summary.isPending && <Skeleton lines={5} />}
      {summary.isError && (
        <ErrorPanel title={t('pay.contrib.error')} message={isDenied(summary.error) ? t('pay.contrib.denied') : refusal(summary.error)}
          action={isDenied(summary.error) ? null : <Button variant="primary" onPress={() => { void summary.refetch(); }}>{t('pay.contrib.retry')}</Button>} />
      )}
      {summary.data && <Summary data={summary.data} page={page} onPage={setPage} />}
    </div>
  );
}

function Summary({ data, page, onPage }: { data: ContributionSummary; page: number; onPage: (n: number) => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const money = useAmount(data.currencyCode);
  const rate = (value: number | null | undefined) => (value === null || value === undefined ? '' : formatDecimal(String(value), numbers));
  if (data.schemes.length === 0) return <EmptyState title={t('pay.contrib.empty')} />;
  const hidden = data.schemes.some((s) => s.employee === undefined && s.employer === undefined);
  const partial = !hidden && data.schemes.some((s) => !s.complete);
  const pages = Math.max(1, Math.ceil(data.total / data.pageSize));
  return (
    <div className="erp-stack">
      {hidden && <Banner tone="info">{t('pay.contrib.hidden')}</Banner>}
      {partial && <Banner tone="warning">{t('pay.contrib.partial')}</Banner>}
      <ScrollRegion label={t('pay.contrib.schemes')}>
        <table className="erp-table erp-contrib-table">
          <caption className="erp-visually-hidden">{t('pay.contrib.schemes')}</caption>
          <thead>
            <tr>
              <th scope="col">{t('pay.contrib.scheme')}</th><th scope="col">{t('pay.contrib.purpose')}</th><th scope="col">{t('pay.contrib.region')}</th>
              <th scope="col">{t('pay.contrib.employees')}</th><th scope="col">{t('pay.contrib.employeeShare')}</th><th scope="col">{t('pay.contrib.employerShare')}</th>
            </tr>
          </thead>
          <tbody>
            {data.schemes.flatMap((s: SchemeTotal) => [
              <tr key={s.scheme}>
                <th scope="row">{s.scheme}</th><td>{t(`pay.contrib.purpose.${s.purpose}` as MessageKey)}</td><td />
                <td className="erp-contrib-num">{formatInteger(s.employees, numbers)}</td><td className="erp-contrib-num">{money(s.employee)}</td><td className="erp-contrib-num">{money(s.employer)}</td>
              </tr>,
              ...s.regions.filter((r) => r.region !== null).map((r) => (
                <tr key={`${s.scheme}:${r.region}`}>
                  <td /><td /><td>{r.region}</td><td className="erp-contrib-num">{formatInteger(r.employees, numbers)}</td><td className="erp-contrib-num">{money(r.employee)}</td><td className="erp-contrib-num">{money(r.employer)}</td>
                </tr>
              )),
            ])}
          </tbody>
        </table>
      </ScrollRegion>
      <ScrollRegion label={t('pay.contrib.people')}>
        <table className="erp-table erp-contrib-table">
          <caption className="erp-visually-hidden">{t('pay.contrib.people')}</caption>
          <thead>
            <tr>
              <th scope="col">{t('pay.contrib.employeeNo')}</th><th scope="col">{t('pay.contrib.scheme')}</th><th scope="col">{t('pay.contrib.region')}</th>
              <th scope="col">{t('pay.contrib.base')}</th><th scope="col">{t('pay.contrib.employeeRate')}</th><th scope="col">{t('pay.contrib.employeeShare')}</th>
              <th scope="col">{t('pay.contrib.employerRate')}</th><th scope="col">{t('pay.contrib.employerShare')}</th>
            </tr>
          </thead>
          <tbody>
            {data.items.map((row) => (
              <tr key={`${row.employmentId}:${row.scheme}`}>
                <th scope="row">{row.employeeNo}</th><td>{row.scheme}</td><td>{row.region ?? t('pay.contrib.region.none')}</td>
                <td className="erp-contrib-num">{money(row.base)}</td><td className="erp-contrib-num">{rate(row.employeeRate)}</td><td className="erp-contrib-num">{money(row.employee)}</td><td className="erp-contrib-num">{rate(row.employerRate)}</td><td className="erp-contrib-num">{money(row.employer)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      {pages > 1 && (
        <nav className="erp-row" aria-label={t('pay.contrib.people')}>
          <Button isDisabled={page <= 1} onPress={() => onPage(page - 1)}>{t('pay.contrib.previous')}</Button>
          <span role="status">{t('pay.contrib.page', { page: formatInteger(page, numbers), pages: formatInteger(pages, numbers) })}</span>
          <Button isDisabled={page >= pages} onPress={() => onPage(page + 1)}>{t('pay.contrib.next')}</Button>
        </nav>
      )}
    </div>
  );
}

function MissingTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { activeCompany } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const company = activeCompany?.id ?? '';
  const list = useQuery({ queryKey: ['hrm', 'contributions-missing', company], enabled: company !== '', queryFn: ({ signal }) => contributionsApi.missing(company, null, signal), retry: false });
  if (company === '') return <EmptyState title={t('pay.contrib.missing.noCompany')} />;
  if (list.isPending) return <div className="erp-stack"><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('pay.contrib.loading')}</span></div>;
  if (list.isError) {
    return <ErrorPanel title={t('pay.contrib.error')} message={isDenied(list.error) ? t('pay.contrib.denied') : refusal(list.error)}
      action={isDenied(list.error) ? null : <Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pay.contrib.retry')}</Button>} />;
  }
  return (
    <div className="erp-stack">
      <p>{t('pay.contrib.missing.intro', { company: activeCompany ? activeCompany.name[lang] ?? activeCompany.code : '', date: formatDate(list.data.asOf, lang, 'UTC', numbers) })}</p>
      {list.data.items.length === 0 ? <EmptyState title={t('pay.contrib.missing.empty')} /> : (
        <ScrollRegion label={t('pay.contrib.tab.missing')}>
          <table className="erp-table erp-contrib-table">
            <caption className="erp-visually-hidden">{t('pay.contrib.tab.missing')}</caption>
            <thead><tr><th scope="col">{t('pay.contrib.employeeNo')}</th><th scope="col">{t('pay.contrib.scheme')}</th><th scope="col">{t('pay.contrib.missing.reasons')}</th></tr></thead>
            <tbody>
              {list.data.items.map((item) => (
                <tr key={`${item.employmentId}:${item.scheme}`}>
                  <th scope="row"><Link to={`/people/employees/${item.employmentId}`} aria-label={t('pay.contrib.missing.open', { employee: item.employeeNo ?? '' })}>{item.employeeNo}</Link></th>
                  <td>{item.scheme}</td>
                  <td>{item.reasons.map((r) => t(`pay.contrib.missing.reason.${r}` as MessageKey)).join('; ')}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}
