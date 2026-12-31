// The task reports (slice S1.67c Build item 20; FR-HRM-TFA-55 to -58, RPT-06): the seven reports of the catalogue, aggregated by default, each with the definition of every measure
// it shows (what is counted and between which recorded moments). A report that names people needs the individual-analytics permission and says so in the server's words. A count
// of task events or of positions is never offered as a measure of work (TFA-56): the page says so once, plainly. The export is the export centre's, from the same readers.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Banner, Button, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, type Option } from '@erp/ui';
import { formatDecimal, formatInteger, formatMonth, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { DateValue } from 'react-aria-components';
import { sendText } from '../../api/client';
import { REPORT_CODES, tasksApi, type ReportCode } from '../../api/tasks';
import { useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import { useCompanyChoice } from './live-parts';
import { fractionToPercent, MINUTE_COLUMNS, RATE_COLUMNS } from './tasks-model';
import { isDenied, TASKS_KEY, useRefusal, useWhen } from './tasks-parts';
import './tasks-messages';

const exportApi: EngineApi = { send: sendText };
const PAGE = 100;
const ONE_PERSON: ReportCode = 'employee_activity';

export default function TaskReportsScreen() {
  const { t, server } = useText();
  const { can } = useShell();
  const { numbers } = useLocaleSettings();
  const when = useWhen();
  const refusal = useRefusal();
  useDocumentTitle(t('tf.reports.title'));
  const { company, setCompany, options } = useCompanyChoice();
  const [code, setCode] = useState<ReportCode>('assignment_completion');
  const [group, setGroup] = useState('');
  const [from, setFrom] = useState<DateValue | null>(null);
  const [to, setTo] = useState<DateValue | null>(null);
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const [person, setPerson] = useState<Option | null>(null);
  // The activity of one person is for who may see the figures of individuals; it is asked for only once the person is chosen (G33).
  const codes = REPORT_CODES.filter((c) => c !== ONE_PERSON || can('hrm.tasks.analytics_individual'));
  const ofOne = code === ONE_PERSON;
  const filter = { companyId: company, from: from?.toString(), to: to?.toString(), groupBy: group || undefined, employmentId: ofOne ? person?.id : undefined, search: search.trim() || undefined, limit: PAGE, offset: page * PAGE };
  const report = useQuery({ queryKey: [...TASKS_KEY, 'report', code, filter], queryFn: ({ signal }) => tasksApi.report(code, filter, signal), enabled: can('hrm.tasks.reports.read') && !!company && (!ofOne || !!person), retry: false });
  if (!can('hrm.tasks.reports.read')) return <div className="erp-page"><PageHeader title={t('tf.reports.title')} /><EmptyState title={t('tf.reports.denied')} /></div>;
  const data = report.data;
  const cell = (column: string, value: unknown): React.ReactNode => {
    if (value === null || value === undefined || value === '') return '';
    if (RATE_COLUMNS.includes(column)) { const pct = fractionToPercent(String(value)); return pct === null ? <bdi>{String(value)}</bdi> : <bdi>{formatDecimal(pct, numbers, 1)}%</bdi>; }
    if (typeof value === 'number') return formatInteger(value, numbers);
    if (column === 'group' && data?.group === 'month' && typeof value === 'string') return <bdi>{formatMonth(value, when.lang, numbers)}</bdi>;
    if (typeof value === 'string' && /^\d{4}-\d{2}-\d{2}T/.test(value)) return when.moment(value);
    if (typeof value === 'string' && ['status', 'priority', 'kind', 'fromStatus', 'toStatus'].includes(column)) return t(`tf.report.value.${value}` as MessageKey);
    if (typeof value === 'string' && /^-?\d+(\.\d+)?$/.test(value) && MINUTE_COLUMNS.includes(column)) return <bdi>{formatDecimal(value, numbers, 1)}</bdi>;
    return <bdi>{String(value)}</bdi>;
  };
  return (
    <div className="erp-page">
      <PageHeader title={t('tf.reports.title')} description={t('tf.reports.description')} />
      <Banner tone="info" title={t('tf.reports.notProductivity')}>{t('tf.reports.notProductivity.body')}</Banner>
      <form className="erp-row erp-wrap" role="search" aria-label={t('tf.filters')} onSubmit={(e) => e.preventDefault()}>
        {options.length > 1 && <SelectField label={t('tf.filter.company')} options={options} value={company} onChange={(v) => { setCompany(v); setPage(0); }} />}
        <SelectField label={t('tf.reports.report')} value={code} onChange={(v) => { setCode(v as ReportCode); setGroup(''); setPage(0); }} options={codes.map((c) => ({ id: c, label: t(`tf.report.${c}` as MessageKey) }))} />
        {ofOne && <EmployeePicker label={t('tf.reports.person')} help={t('tf.reports.person.help')} mode="employment" value={person} onChange={(v) => { setPerson(v); setPage(0); }} isRequired />}
        {data && data.groups.length > 0 && <SelectField label={t('tf.reports.groupBy')} value={group || data.group || data.groups[0] || ''} onChange={(v) => { setGroup(v); setPage(0); }} options={data.groups.map((g) => ({ id: g, label: t(`tf.reports.group.${g}` as MessageKey) }))} />}
        <DateField label={t('tf.map.from')} value={from} onChange={(v) => { setFrom(v); setPage(0); }} />
        <DateField label={t('tf.map.to')} value={to} onChange={(v) => { setTo(v); setPage(0); }} />
        <TextField label={t('tf.filter.search')} value={search} onChange={(v) => { setSearch(v); setPage(0); }} maxLength={100} />
        {can('itg.exports.run') && data && (
          <EngineProvider api={exportApi}>
            <ExportButton source={`hrm.rpt_tfa_${code}`} title={t(`tf.report.${code}` as MessageKey)} companyId={company || null} columns={data.columns.map((c) => ({ field: c, label: t(`tf.reports.col.${c}` as MessageKey) }))}
              query={{ companyId: company, from: filter.from, to: filter.to, groupBy: group || data.group || undefined, employmentId: filter.employmentId }} search={filter.search ?? null} />
          </EngineProvider>
        )}
      </form>
      <p className="erp-small">{t(`tf.report.${code}.about` as MessageKey)}</p>
      {ofOne && !person ? <EmptyState title={t('tf.reports.person.choose')} /> : report.isPending && <Skeleton lines={6} />}
      {report.isError && <ErrorPanel title={t('tf.loadError')} message={isDenied(report.error) ? t('tf.reports.refused') : refusal(report.error)} />}
      {data && data.items.length === 0 && <EmptyState title={t('tf.reports.empty')} />}
      {data && data.items.length > 0 && (
        <ScrollRegion label={t('tf.reports.region')}>
          <table className="erp-table" aria-label={t(`tf.report.${code}` as MessageKey)}>
            <thead><tr>{data.columns.map((c) => <th key={c} scope="col">{t(`tf.reports.col.${c}` as MessageKey)}</th>)}</tr></thead>
            <tbody>{data.items.map((row, i) => <tr key={i}>{data.columns.map((c, j) => (j === 0 ? <th key={c} scope="row">{cell(c, row[c])}</th> : <td key={c}>{cell(c, row[c])}</td>))}</tr>)}</tbody>
          </table>
        </ScrollRegion>)}
      {data && data.total > PAGE && (
        <div className="erp-row">
          <Button variant="quiet" isDisabled={page === 0} onPress={() => setPage(page - 1)}>{t('tf.page.previous')}</Button>
          <Button variant="quiet" isDisabled={(page + 1) * PAGE >= data.total} onPress={() => setPage(page + 1)}>{t('tf.page.next')}</Button>
        </div>)}
      {data && data.definitions.length > 0 && (
        <section className="erp-stack" aria-label={t('tf.reports.definitions')}>
          <h3>{t('tf.reports.definitions')}</h3>
          <dl className="erp-facts">{data.definitions.map((d) => <><dt key={`${d.code}-t`}>{t(`tf.reports.measure.${d.code}` as MessageKey)}</dt><dd key={`${d.code}-d`}>{server(d.definitionKey) ?? d.definitionKey}</dd></>)}</dl>
        </section>)}
    </div>
  );
}
