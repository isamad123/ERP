// The standard HR reports (slice S1.51b Build items 8 to 10; FR-HRM-RPT-02, RPT-04, GHR-06): the list of the reports the caller may open (from the report catalogue; the attendance, leave and payroll
// reports open on their own screens) and one runner for the six HR reports: filters named by the catalogue entry (and carried in the address, so a dashboard count arrives with its filters), a summary
// strip, a table of the answer's columns, paging and an export of exactly the filter shown. Unit, branch and location names come in each row; ids are never shown. Nothing here shows pay.
import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Route, Routes, useParams, useSearchParams } from 'react-router';
import { X } from 'lucide-react';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Button, DateField, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { hrReportsApi, HR_REPORT_CODES, type CatalogueEntry, type HrFilter, type ReportRow } from '../../api/hr-reports';
import { ApiProblem, sendText } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { CloneDialog } from './hr-report-clone';
import { MyReportViews, ReportViewBar, useReportViews, type ReportView } from './hr-report-views';
import { isDenied, useNumberText, useOrgNames } from './live-parts';
import { CODE_COLUMNS, DATE_COLUMNS, FILTER_NAMES, ISO_DAY, KNOWN_COLUMNS, KNOWN_VALUES, RUNNER, dayOf, filtersOf, isIdColumn, validDays } from './hr-dashboard-model';
import './hr-reports-messages';
import './hr-dashboard.css';

const exportApi: EngineApi = { send: sendText };
const PAGE = 100;
const compare = (a: unknown, b: unknown) => (typeof a === 'number' && typeof b === 'number' ? a - b : String(a ?? '').localeCompare(String(b ?? '')));
const ALL = 'all';
const KINDS: Record<string, string[]> = { movements: ['joiner', 'transfer', 'promotion', 'exit', 'other'], celebrations: ['birthday', 'work_anniversary'], expiries: ['contract_end', 'probation_end'] };

function useRefusalText() {
  const { server } = useText();
  const refusal = useRefusal();
  return (error: unknown): string => {
    if (error instanceof ApiProblem && error.status === 400) {
      const keys = Object.values(error.fieldErrors).flat();
      if (keys.length > 0) return keys.map((k) => server(k) ?? k).join(' ');
    }
    return refusal(error);
  };
}

/** The screen that runs a catalogue entry: the runner for an HR report, the module's own screen for the others. */
function screenOf(entry: CatalogueEntry): string | null {
  const after = (prefix: string) => (entry.api.startsWith(prefix) ? entry.api.slice(prefix.length) : null);
  const hr = after('/api/hrm/hr-reports/');
  if (hr) return `${RUNNER}/${hr}`;
  if (entry.api.startsWith('/api/hrm/attendance/reports/')) return '/time/reports';
  if (entry.api.startsWith('/api/hrm/leave/reports/')) return '/time/leave-admin/reports';
  if (entry.api.startsWith('/api/hrm/payroll-reports/')) return '/payroll/reports';
  return null;
}

export default function HrReportsScreen() {
  return <Routes><Route index element={<ReportList />} /><Route path=":code" element={<Runner />} /></Routes>;
}

function ReportList() {
  const { t, server } = useText();
  const { can } = useShell();
  const refusal = useRefusalText();
  useDocumentTitle(t('hrRep.title'));
  const allowed = can('hrm.reports.hr.read');
  const catalogue = useQuery({ queryKey: ['hrm', 'hr-reports', 'catalogue'], queryFn: ({ signal }) => hrReportsApi.catalogue(signal), enabled: allowed, staleTime: 300_000 });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('hrRep.title')} /><EmptyState title={t('hrRep.denied')} /></div>;
  const reports = (catalogue.data?.entries ?? []).filter((e) => e.kind === 'report').map((e) => ({ entry: e, href: screenOf(e) })).filter((r): r is { entry: CatalogueEntry; href: string } => r.href !== null);
  const own = reports.filter((r) => r.href.startsWith(`${RUNNER}/`));
  const other = reports.filter((r) => !r.href.startsWith(`${RUNNER}/`));
  const group = (title: string, rows: typeof reports): ReactNode => rows.length === 0 ? null : (
    <section className="erp-stack" aria-label={title}>
      <h2 className="erp-h3">{title}</h2>
      <ul className="erp-hrd-report-list">
        {rows.map(({ entry, href }) => {
          const name = server(entry.nameKey) ?? entry.code;
          return (
            <li key={entry.code} className="erp-card erp-hrd-report-card">
              <Link href={href} aria-label={t('hrRep.openReport', { name })}><strong><bdi>{name}</bdi></strong></Link>
              <span className="erp-muted">{server(entry.descriptionKey) ?? ''}</span>
            </li>
          );
        })}
      </ul>
    </section>
  );
  return (
    <div className="erp-page">
      <PageHeader title={t('hrRep.title')} description={t('hrRep.description')} />
      <div className="erp-stack">
        {catalogue.isPending && <Skeleton lines={4} />}
        {catalogue.isError && (isDenied(catalogue.error)
          ? <EmptyState title={t('hrRep.denied')} />
          : <ErrorPanel title={t('hrRep.loadError')} message={refusal(catalogue.error)} action={<Button variant="primary" onPress={() => { void catalogue.refetch(); }}>{t('common.retry')}</Button>} />)}
        {catalogue.data && reports.length === 0 && <EmptyState title={t('hrRep.empty')}>{t('hrRep.empty.body')}</EmptyState>}
        <MyReportViews codes={own.map((r) => r.entry.code.slice(3))} base={RUNNER} names={(code) => server(own.find((r) => r.entry.code === `hr.${code}`)?.entry.nameKey ?? '') ?? code} />
        {group(t('hrRep.group.hr'), own)}
        {group(t('hrRep.group.other'), other)}
      </div>
    </div>
  );
}

function Runner() {
  const { code = '' } = useParams();
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { can, me, activeCompany } = useShell();
  const text = useNumberText();
  const refusal = useRefusalText();
  const [params] = useSearchParams();
  const allowed = can('hrm.reports.hr.read');
  const known = (HR_REPORT_CODES as readonly string[]).includes(code);
  // The filters start from the address (a dashboard count arrives with them) and are then the person's to change.
  const [state, setState] = useState<Record<string, string>>(() => ({ ...(code === 'strength' ? { groupBy: 'unit' } : {}), ...filtersOf(params) } as Record<string, string>));
  const [offset, setOffset] = useState(0);
  const [cloning, setCloning] = useState(false);
  const [changing, setChanging] = useState<ReportView | null>(null);
  const views = useReportViews(code, allowed && known);
  // The view in hand: the one chosen here, else the one the address names (a link from the list of reports), opened once when the views arrive.
  const [viewId, setViewId] = useState<string | null>(null);
  const view = views.data?.find((v) => v.id === viewId) ?? null;
  const open = (next: ReportView | null) => {
    setViewId(next?.id ?? null);
    setState(next ? { ...(next.definition.filters ?? {}) } : { ...(code === 'strength' ? { groupBy: 'unit' } : {}) });
    setOffset(0);
  };
  const wanted = params.get('view');
  const [followed, setFollowed] = useState(false);
  if (!followed && wanted && views.data) {
    setFollowed(true);
    const found = views.data.find((v) => v.id === wanted);
    if (found) open(found);
  }
  const company = state.companyId ?? activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '';
  const names = useOrgNames(company, allowed);
  const catalogue = useQuery({ queryKey: ['hrm', 'hr-reports', 'catalogue'], queryFn: ({ signal }) => hrReportsApi.catalogue(signal), enabled: allowed && known, staleTime: 300_000 });
  const entry = catalogue.data?.entries.find((e) => e.code === `hr.${code}`);
  const name = entry ? server(entry.nameKey) ?? code : known ? code : t('hrRep.notFound');
  useDocumentTitle(name);
  const shows = new Set(entry?.filters ?? []);
  const daysOk = !state.days || validDays(state.days) !== null;
  const filter: HrFilter = { companyId: company || undefined };
  for (const n of FILTER_NAMES) {
    const v = state[n];
    if (n === 'companyId' || !v || !shows.has(n)) continue;
    if (n === 'days' && !daysOk) continue;
    if ((n === 'ageFrom' || n === 'ageTo') && !/^\d{1,3}$/.test(v)) continue;
    (filter as Record<string, string>)[n] = v;
  }
  // A kind of employee the customer added has its own name in the catalogue (gap part G3, B17).
  const ownKinds = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, retry: false, enabled: allowed });
  const report = useQuery({
    queryKey: ['hrm', 'hr-reports', code, filter, offset],
    queryFn: ({ signal }) => hrReportsApi.report(code, filter, { limit: PAGE, offset }, signal),
    enabled: allowed && known && !!entry,
  });
  const back = <Link href={RUNNER}>{t('hrRep.back')}</Link>;
  if (!allowed) return <div className="erp-page"><PageHeader title={t('hrRep.title')} /><EmptyState title={t('hrRep.denied')} /></div>;
  if (!known || (catalogue.data && !entry)) return <div className="erp-page"><PageHeader title={t('hrRep.notFound')} /><EmptyState title={t('hrRep.notFound')}>{t('hrRep.notFound.body')}</EmptyState>{back}</div>;
  const set = (n: string, v: string) => { setState((s) => ({ ...s, [n]: v })); setOffset(0); };
  const date = (n: string, label: string) => (shows.has(n) ? <DateField key={n} label={label} value={dayOf(state[n])} onChange={(v) => set(n, v ? v.toString() : '')} /> : null);
  const unitOptions = [{ id: ALL, label: t('hrRep.all') }, ...names.units];
  const kindOptions = KINDS[code];
  const valueText = (v: string) => (KNOWN_VALUES.has(v) ? t(`hrRep.value.${v}` as MessageKey) : ownKinds.data?.employeeTypes?.find((k) => k.code === v)?.name[locale === 'ur' ? 'ur' : 'en'] ?? v);
  const label = (c: string) => (KNOWN_COLUMNS.has(c) ? t(`hrRep.col.${c}` as MessageKey) : c);
  const offered = (entry?.columns ?? Object.keys(report.data?.items[0] ?? {})).filter((c) => !isIdColumn(c));
  const kept = view?.definition.columns?.map((c) => c.field).filter((c) => offered.includes(c)) ?? [];
  const columns = kept.length > 0 ? kept : offered;
  const cell = (c: string, row: ReportRow): ReactNode => {
    const v = row[c];
    if (c === 'dateOfBirth' && (v === null || v === undefined || v === '')) return <><span aria-hidden="true">—</span><span className="erp-visually-hidden">{t('hrRep.notAvailable')}</span></>;
    if (v === null || v === undefined || v === '') return '';
    if (typeof v === 'boolean') return '';
    if (typeof v === 'number') return text.count(v);
    if (DATE_COLUMNS.has(c) && ISO_DAY.test(v)) return text.date(v);
    if (CODE_COLUMNS.has(c)) return valueText(v);
    return v;
  };
  const summaryLabel = (key: string): string => {
    const dot = key.indexOf('.');
    if (dot < 0) return KNOWN_COLUMNS.has(key) ? t(`hrRep.col.${key}` as MessageKey) : key;
    const group = key.slice(0, dot);
    const value = key.slice(dot + 1);
    return `${['type', 'movement', 'kind', 'status', 'result'].includes(group) ? t(`hrRep.sumgroup.${group}` as MessageKey) : group}: ${valueText(value)}`;
  };
  const data = report.data;
  // The reports take no sort from the server: a saved sort orders the rows of the page shown (R-3850).
  const sort = view?.definition.sort ?? null;
  const rows = data && sort && columns.includes(sort.field) ? [...data.items].sort((a, b) => (sort.direction === 'desc' ? -1 : 1) * compare(a[sort.field], b[sort.field])) : data?.items ?? [];
  const pageOnly = !!sort && !!data && (offset > 0 || data.next !== null);
  const exportColumns = columns.map((c) => ({ field: c, label: label(c) }));
  const exportQuery = Object.fromEntries(Object.entries(filter).filter(([, v]) => v !== undefined)) as Record<string, string>;
  const shown = data ? { from: offset + 1, to: offset + data.items.length } : null;
  const carried = ['gradeId', 'branchId'].filter((n) => shows.has(n) && state[n]);
  return (
    <div className="erp-page">
      <PageHeader title={name} description={entry ? server(entry.descriptionKey) ?? undefined : undefined} />
      <div className="erp-stack">
        {back}
        <form className="erp-row erp-hrd-filters" role="search" aria-label={t('hrRep.filters')} onSubmit={(e) => e.preventDefault()}>
          {me.companies.length > 1 && shows.has('companyId') && <SelectField label={t('hrRep.company')} options={me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }))} value={company} onChange={(v) => { set('companyId', v); set('unitId', ''); set('locationId', ''); }} />}
          {date('asOf', t('hrRep.asOf'))}
          {date('from', t('hrRep.from'))}
          {date('to', t('hrRep.to'))}
          {shows.has('days') && <TextField label={t('hrRep.days')} value={state.days ?? ''} onChange={(v) => set('days', v)} inputMode="numeric" isCode maxLength={3} error={daysOk ? undefined : t('hrRep.days.error')} />}
          {shows.has('groupBy') && <SelectField label={t('hrRep.groupBy')} options={['unit', 'grade', 'location', 'branch'].map((g) => ({ id: g, label: t(`hrRep.groupBy.${g}` as MessageKey) }))} value={state.groupBy || 'unit'} onChange={(v) => set('groupBy', v)} />}
          {shows.has('unitId') && <SelectField label={t('hrRep.unit')} options={unitOptions} value={state.unitId || ALL} onChange={(v) => set('unitId', v === ALL ? '' : v)} />}
          {shows.has('locationId') && <SelectField label={t('hrRep.location')} options={[{ id: ALL, label: t('hrRep.all') }, ...names.locations]} value={state.locationId || ALL} onChange={(v) => set('locationId', v === ALL ? '' : v)} />}
          {shows.has('kind') && (kindOptions
            ? <SelectField label={t('hrRep.kind')} options={[{ id: ALL, label: t('hrRep.all') }, ...kindOptions.map((k) => ({ id: k, label: valueText(k) }))]} value={state.kind || ALL} onChange={(v) => set('kind', v === ALL ? '' : v)} />
            : <TextField label={t('hrRep.kind')} value={state.kind ?? ''} onChange={(v) => set('kind', v)} isCode />)}
          {shows.has('status') && <TextField label={t('hrRep.status')} value={state.status ?? ''} onChange={(v) => set('status', v)} isCode />}
          {shows.has('gender') && <SelectField label={t('hrRep.gender')} options={[{ id: ALL, label: t('hrRep.all') }, ...['male', 'female', 'other'].map((g) => ({ id: g, label: valueText(g) }))]} value={state.gender || ALL} onChange={(v) => set('gender', v === ALL ? '' : v)} />}
          {shows.has('ageFrom') && <TextField label={t('hrRep.ageFrom')} value={state.ageFrom ?? ''} onChange={(v) => set('ageFrom', v)} inputMode="numeric" isCode maxLength={3} />}
          {shows.has('ageTo') && <TextField label={t('hrRep.ageTo')} value={state.ageTo ?? ''} onChange={(v) => set('ageTo', v)} inputMode="numeric" isCode maxLength={3} />}
          {shows.has('search') && <TextField label={t('hrRep.search')} value={state.search ?? ''} onChange={(v) => set('search', v)} />}
          {entry && data && columns.length > 0 && <Button variant="secondary" onPress={() => setCloning(true)}>{t('hrRep.clone.open')}</Button>}
          {can('itg.exports.run') && entry && data && (
            <EngineProvider api={exportApi}>
              <ExportButton source={entry.exportType} title={name} companyId={company || null} columns={exportColumns} query={exportQuery} search={filter.search ?? null} />
            </EngineProvider>
          )}
        </form>
        <ReportViewBar code={code} views={views.data ?? []} current={view} onOpen={open} onChange={setChanging} />
        {cloning && <CloneDialog code={code} columns={offered} label={label} filters={exportQuery} onOpenChange={setCloning} />}
        {changing && <CloneDialog code={code} columns={offered} label={label} filters={exportQuery} view={changing} onOpenChange={(o) => { if (!o) setChanging(null); }} />}
        {pageOnly && <p className="erp-muted">{t('hrRep.views.pageSort')}</p>}
        {carried.length > 0 && (
          <div className="erp-hrd-chips">
            {carried.map((n) => <Button key={n} variant="quiet" icon={<X size={16} aria-hidden="true" />} onPress={() => set(n, '')}>{`${t(`hrRep.carried.${n}` as MessageKey)} · ${t('hrRep.carried.remove')}`}</Button>)}
          </div>
        )}
        {(catalogue.isPending || (report.isPending && report.fetchStatus !== 'idle')) && <Skeleton lines={5} />}
        {catalogue.isError && !isDenied(catalogue.error) && <ErrorPanel title={t('hrRep.loadError')} message={refusal(catalogue.error)} action={<Button variant="primary" onPress={() => { void catalogue.refetch(); }}>{t('common.retry')}</Button>} />}
        {report.isError && (isDenied(report.error)
          ? <EmptyState title={t('hrRep.denied')} />
          : <ErrorPanel title={t('hrRep.error.generic')} message={refusal(report.error)} action={<Button variant="primary" onPress={() => { void report.refetch(); }}>{t('common.retry')}</Button>} />)}
        {data?.summary && Object.keys(data.summary).length > 0 && (
          <dl className="erp-hrd-summary" aria-label={t('hrRep.summary')}>
            {Object.entries(data.summary).map(([key, value]) => <div key={key} className="erp-card erp-hrd-summary-item"><dt>{summaryLabel(key)}</dt><dd>{text.count(value)}</dd></div>)}
          </dl>
        )}
        {data && (data.items.length === 0 ? <EmptyState title={t('hrRep.empty.rows')}>{t('hrRep.empty.rows.body')}</EmptyState> : (
          <>
            <ScrollRegion className="erp-hrd-scroll" label={t('hrRep.table', { name })}>
              <table className="erp-table erp-hrd-table">
                <caption className="erp-visually-hidden">{name}</caption>
                <thead><tr>{columns.map((c) => <th key={c} scope="col">{label(c)}</th>)}</tr></thead>
                <tbody>{rows.map((row, i) => <tr key={String(row.employmentId ?? row.groupId ?? row.eventId ?? '') + String(row.kind ?? '') + i}>{columns.map((c) => <td key={c}><bdi>{cell(c, row)}</bdi></td>)}</tr>)}</tbody>
              </table>
            </ScrollRegion>
            <div className="erp-row">
              {shown && <span className="erp-muted">{t('hrRep.page', { from: text.count(shown.from), to: text.count(shown.to) })}{data.total !== null ? ` · ${t('hrRep.total', { count: text.count(data.total) })}` : ''}</span>}
              {offset > 0 && <Button variant="secondary" onPress={() => setOffset(Math.max(0, offset - PAGE))}>{t('hrRep.previous')}</Button>}
              {data.next !== null && <Button variant="secondary" onPress={() => setOffset(data.next as number)}>{t('hrRep.next')}</Button>}
            </div>
          </>
        ))}
      </div>
    </div>
  );
}
