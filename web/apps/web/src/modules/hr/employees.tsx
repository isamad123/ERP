// Employees (slice S1.21a Build item 1; FR-HRM-EMP-01, -07, FR-ADM-NAV-02, FR-ADM-UXA-01): the list of everyone in the caller's scope with search and filters (company, status, type, as-of date), saved views,
// export, and the buttons "Hire" (and "Unfinished hires" when there are any). What a person sees of each row is decided by the server (data scope, field security): a hidden field is simply not there.
// The hire form and the profile are loaded with their routes. "Import" opens the entry to the employee import (S1.21b).
import { lazy, Suspense, useEffect, useMemo, useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { orgUnits as unitApi } from '@erp/generated/api/org';
import { EngineProvider, ExportButton, SavedViews, useDocumentTitle, type EngineApi, type SavedView, type ViewDefinition } from '@erp/engine';
import { Avatar, Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, TextField } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { sendText } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { companyName, useShell } from '../../shell/context';
import { IsoDateField, nameOf, personName } from './employee-pickers';
import { BULK_PATH, DRAFTS_KEY, EMPLOYEES_PATH, EMPLOYMENT_STATUSES, EmploymentStatus, UNFINISHED_PATH, useRefusal } from './employees-common';
import './employees-messages';
import './employees.css';
import { everyPage } from '../../api/every-page';

const api: EngineApi = { send: sendText };
const Hire = lazy(() => import('./employee-hire'));
const SalaryStep = lazy(() => import('../payroll/salary-hire'));
const Bulk = lazy(() => import('./employee-bulk'));
const Profile = lazy(() => import('./employee-profile'));
const Lazy = ({ children }: { children: React.ReactNode }) => <Suspense fallback={<div className="erp-page"><Skeleton /></div>}>{children}</Suspense>;

export default function EmployeesScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<EmployeeList />} />
        <Route path="new" element={<Lazy><Hire /></Lazy>} />
        <Route path="new/salary/:id" element={<Lazy><SalaryStep /></Lazy>} />
        <Route path="bulk/*" element={<Lazy><Bulk /></Lazy>} />
        <Route path=":id" element={<Lazy><Profile /></Lazy>} />
      </Routes>
    </EngineProvider>
  );
}

const LIST_KEY = 'hrm.employee_list';

function useDebounced<T>(value: T, ms: number): T {
  const [out, setOut] = useState(value);
  useEffect(() => { const timer = window.setTimeout(() => setOut(value), ms); return () => window.clearTimeout(timer); }, [value, ms]);
  return out;
}

function EmployeeList() {
  const { t } = useText();
  const { can, writable, me, activeCompany } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const navigate = useNavigate();
  const refusal = useRefusal();
  useDocumentTitle(t('emp.title'));
  const [search, setSearch] = useState('');
  const [companyId, setCompanyId] = useState('all');
  const [status, setStatus] = useState('all');
  const [type, setType] = useState('all');
  const [asOf, setAsOf] = useState('');
  const [sort, setSort] = useState('employeeNo');
  const [view, setView] = useState('');
  const text = useDebounced(search, 300);
  const filters = { ...(companyId !== 'all' ? { companyId } : {}), ...(status !== 'all' ? { status } : {}), ...(type !== 'all' ? { employeeType: type } : {}), ...(asOf ? { asOf } : {}) };
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const units = useQuery({ queryKey: ['hrm', 'pick', 'all-units'], queryFn: () => everyPage((page) => unitApi.list(page)) });
  const unitName = useMemo(() => new Map((units.data ?? []).map((u) => [u.id, nameOf(u.nameI18n, lang, u.code)])), [units.data, lang]);
  const drafts = useQuery({ queryKey: DRAFTS_KEY, queryFn: ({ signal }) => employeesApi.drafts(signal), enabled: can('hrm.employments.create') });
  const list = useInfiniteQuery({
    queryKey: ['hrm', 'employees', text, filters, sort],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => employeesApi.list({ ...(text.trim() ? { search: text.trim() } : {}), ...filters, sort, ...(pageParam ? { after: pageParam } : {}), limit: 50 }, signal),
    getNextPageParam: (last) => last.next ?? undefined,
  });
  const rows = list.data?.pages.flatMap((p) => p.items) ?? [];
  const date = (d: string | null | undefined) => (d ? <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi> : '');
  const definition: ViewDefinition = { search, filters: { companyId, status, employeeType: type, asOf }, sort };
  const apply = (v: SavedView | null) => {
    setView(v?.id ?? '');
    const d = v?.definition;
    setSearch(d?.search ?? ''); setCompanyId(d?.filters?.companyId || 'all'); setStatus(d?.filters?.status || 'all'); setType(d?.filters?.employeeType || 'all'); setAsOf(d?.filters?.asOf ?? ''); setSort(d?.sort ?? 'employeeNo');
  };
  if (!can('hrm.employments.read')) return <div className="erp-page"><PageHeader title={t('emp.title')} /><EmptyState title={t('emp.denied')} /></div>;
  const waiting = drafts.data?.length ?? 0;
  return (
    <div className="erp-page">
      <PageHeader title={t('emp.title')} description={t('emp.description')}
        actions={<>
          {can('itg.exports.run') && <ExportButton source="hrm.employments" title={t('emp.title')} companyId={activeCompany?.id ?? null} search={text.trim() || null} sort={sort}
            query={{ companyId: companyId !== 'all' ? companyId : undefined, status: status !== 'all' ? status : undefined }}
            columns={[{ field: 'employeeNo', label: t('emp.col.number') }, { field: 'companyId', label: t('emp.col.company') }, { field: 'joiningDate', label: t('emp.col.joined') }, { field: 'status', label: t('emp.col.status') }]} />}
          {can('hrm.bulk_updates.create') && can('hrm.pay_groups.read') && <Button variant="secondary" onPress={() => { void navigate(BULK_PATH); }}>{t('emp.act.payGroup')}</Button>}
          {can('hrm.employments.create') && can('itg.imports.manage') && <Button variant="secondary" onPress={() => { void navigate('/people/import'); }}>{t('emp.act.import')}</Button>}
          {can('hrm.employments.create') && <Button variant="primary" isDisabled={!writable} onPress={() => { void navigate(`${EMPLOYEES_PATH}/new`); }}>{t('emp.act.hire')}</Button>}
        </>} />
      {waiting > 0 && (
        <Banner tone="info" title={t('emp.drafts.banner', { count: waiting })} action={<Link href={UNFINISHED_PATH}>{t('emp.drafts.open')}</Link>}>{null}</Banner>
      )}
      <SavedViews listKey={LIST_KEY} current={view} definition={definition} canShare={can('cfg.saved_views.share')} onApply={apply} />
      <div className="erp-emp-filters erp-card erp-emp-filter-card">
        <TextField label={t('emp.filter.search')} value={search} onChange={setSearch} help={t('emp.filter.search.help')} />
        <SelectField label={t('emp.filter.company')} options={[{ id: 'all', label: t('emp.filter.any') }, ...me.companies.map((c) => ({ id: c.id, label: companyName(c, lang), detail: c.code }))]} value={companyId} onChange={setCompanyId} />
        <SelectField label={t('emp.filter.status')} options={[{ id: 'all', label: t('emp.filter.any') }, ...EMPLOYMENT_STATUSES.map((s) => ({ id: s, label: t(`emp.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
        <SelectField label={t('emp.filter.type')} options={[{ id: 'all', label: t('emp.filter.any') }, ...(catalogue.data?.employeeTypes ?? []).map((x) => ({ id: x.code, label: nameOf(x.name, lang, x.code) }))]} value={type} onChange={setType} />
        <IsoDateField label={t('emp.filter.asOf')} value={asOf} onChange={setAsOf} />
        <SelectField label={t('emp.filter.sort')} options={[{ id: 'employeeNo', label: t('emp.sort.number') }, { id: 'joiningDate', label: t('emp.sort.joined') }]} value={sort} onChange={setSort} />
      </div>
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} />}
      {list.isSuccess && (rows.length === 0 ? <EmptyState title={t('emp.empty')}>{t('emp.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('emp.title')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.title')}>
            <thead><tr>
              <th scope="col">{t('emp.col.name')}</th><th scope="col">{t('emp.col.number')}</th><th scope="col">{t('emp.col.company')}</th><th scope="col">{t('emp.col.unit')}</th>
              <th scope="col">{t('emp.col.title')}</th><th scope="col">{t('emp.col.manager')}</th><th scope="col">{t('emp.col.status')}</th><th scope="col">{t('emp.col.joined')}</th><th scope="col">{t('emp.col.type')}</th>
            </tr></thead>
            <tbody>
              {rows.map((r) => (
                <tr key={r.id}>
                  <th scope="row">
                    <div className="erp-emp-who">
                      <Avatar name={personName(r) || r.employeeNo} />
                      <div>
                        <Link href={`${EMPLOYEES_PATH}/${r.id}`} aria-label={t('emp.open', { name: personName(r) || r.employeeNo })}><bdi>{personName(r) || r.employeeNo}</bdi></Link>
                        {r.person?.nameLocal && <div className="erp-emp-local" lang="ur"><bdi>{r.person.nameLocal}</bdi></div>}
                      </div>
                    </div>
                  </th>
                  <td><bdi>{r.employeeNo}</bdi></td>
                  <td>{companyName(me.companies.find((c) => c.id === r.companyId) ?? null, lang)}</td>
                  <td>{r.orgUnitId ? unitName.get(r.orgUnitId) ?? '' : ''}</td>
                  <td>{r.title ?? ''}</td>
                  <td>{r.managerName ?? ''}</td>
                  <td><EmploymentStatus status={r.status} /></td>
                  <td>{date(r.joiningDate)}</td>
                  <td>{nameOf(catalogue.data?.employeeTypes?.find((x) => x.code === r.employeeType)?.name, lang, r.employeeType)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {list.hasNextPage && <Button variant="secondary" isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('emp.more')}</Button>}
    </div>
  );
}
