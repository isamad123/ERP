// Project timesheets (slice S1.90; FR-HRM-ATT-22): `/timesheets` with my week, the weeks sent, the reports and the lists of projects, each tab as the person's rights give it; `/timesheets/:id` is one
// version of a week, the link of the approvals inbox. The server checks everything again.
import { lazy, Suspense, useState } from 'react';
import { Route, Routes, useParams, useSearchParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import type { DateValue } from 'react-aria-components';
import { useDocumentTitle } from '@erp/engine';
import { Banner, DateField, EmptyState, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { timesheetsApi } from '../../api/timesheets';
import { useShell } from '../../shell/context';
import { Answer, Pager, SheetChip, TIMESHEETS_PATH, TS, useShow, WeekTable } from './timesheets-table';
import { MyWeek } from './timesheets-week';

const Reports = lazy(() => import('./timesheets-reports'));
const Projects = lazy(() => import('./timesheets-projects'));
const PAGE = 50;

export default function TimesheetsScreen() {
  return <Routes><Route index element={<Timesheets />} /><Route path=":id" element={<SentWeekPage />} /></Routes>;
}

function Timesheets() {
  const { t } = useText();
  const { can } = useShell();
  const [params, setParams] = useSearchParams();
  useDocumentTitle(t('ts.title'));
  const tabs = [
    ...(can('hrm.timesheets.create') ? [{ id: 'mine', title: t('ts.tab.mine'), content: <MyWeek /> }] : []),
    ...(can('hrm.timesheets.read') ? [{ id: 'sent', title: t('ts.tab.sent'), content: <SentWeeks /> }] : []),
    ...(can('hrm.timesheet_reports.read') ? [{ id: 'reports', title: t('ts.tab.reports'), content: <Suspense fallback={<Skeleton lines={6} />}><Reports /></Suspense> }] : []),
    ...(can('hrm.timesheet_projects.read') ? [{ id: 'projects', title: t('ts.tab.projects'), content: <Suspense fallback={<Skeleton lines={6} />}><Projects /></Suspense> }] : []),
  ];
  const shown = tabs.find((x) => x.id === params.get('tab')) ?? tabs[0];
  return (
    <div className="erp-page">
      <PageHeader title={t('ts.title')} description={t('ts.description')} />
      {shown ? <Tabs label={t('ts.title')} tabs={tabs} selectedKey={shown.id} onSelectionChange={(id) => { if (id !== shown.id) setParams({ tab: id }); }} /> : <EmptyState title={t('ts.denied')}>{t('ts.denied.body')}</EmptyState>}
    </div>
  );
}

const ANY = 'any';
function SentWeeks() {
  const { t } = useText();
  const { me } = useShell();
  const show = useShow();
  const [company, setCompany] = useState(ANY);
  const [status, setStatus] = useState(ANY);
  const [from, setFrom] = useState<DateValue | null>(null);
  const [to, setTo] = useState<DateValue | null>(null);
  const [offset, setOffset] = useState(0);
  const from0 = <T,>(set: (v: T) => void) => (v: T) => { set(v); setOffset(0); };
  const filter = { companyId: company === ANY ? null : company, status: status === ANY ? null : status, from: from?.toString(), to: to?.toString(), offset, limit: PAGE };
  const weeks = useQuery({ queryKey: [...TS, 'sent', filter], queryFn: ({ signal }) => timesheetsApi.sent(filter, signal), retry: false });
  return (
    <div className="erp-stack">
      <div className="erp-ts-fields" role="search" aria-label={t('ts.filters')}>
        {me.companies.length > 1 && <SelectField label={t('ts.company')} options={[{ id: ANY, label: t('ts.all') }, ...me.companies.map((c) => ({ id: c.id, label: show.name(c.name) || c.code }))]} value={company} onChange={from0(setCompany)} />}
        <SelectField label={t('ts.status')} options={[{ id: ANY, label: t('ts.all') }, ...(['submitted', 'approved', 'superseded'] as const).map((s) => ({ id: s, label: t(`ts.status.${s}`) }))]} value={status} onChange={from0(setStatus)} />
        <DateField label={t('ts.from')} value={from} onChange={from0(setFrom)} />
        <DateField label={t('ts.to')} value={to} onChange={from0(setTo)} />
      </div>
      <Answer query={weeks}>{(page) => (page.items.length === 0 ? <EmptyState title={t('ts.sent.none')}>{t('ts.sent.none.body')}</EmptyState> : (
        <>
          <ScrollRegion label={t('ts.tab.sent')}>
            <table className="erp-table">
              <caption className="erp-visually-hidden">{t('ts.tab.sent')}</caption>
              <thead><tr>{(['week', 'employee', 'status', 'version', 'hours', 'billable', 'sent'] as const).map((c) => <th key={c} scope="col">{t(`ts.col.${c}` as MessageKey)}</th>)}</tr></thead>
              <tbody>{page.items.map((w) => (
                <tr key={w.id}>
                  <th scope="row"><Link href={`${TIMESHEETS_PATH}/${w.id}`}>{t('ts.week.name', { from: show.day(w.weekStart), to: show.day(w.weekEnd) })}</Link></th>
                  <td><bdi>{w.employeeNo}</bdi> <bdi>{w.name}</bdi></td>
                  <td><SheetChip status={w.status} /></td>
                  <td>{show.count(w.versionNo)}</td>
                  <td>{show.hours(w.minutes)}</td>
                  <td>{show.hours(w.billableMinutes)}</td>
                  <td>{show.at(w.submittedAt)}</td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>
          <Pager total={page.total} offset={offset} size={PAGE} onOffset={setOffset} />
        </>))}</Answer>
    </div>
  );
}

function SentWeekPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const show = useShow();
  useDocumentTitle(t('ts.title'));
  const week = useQuery({ queryKey: [...TS, 'week', id], queryFn: ({ signal }) => timesheetsApi.week(id, signal), retry: false });
  const v = week.data;
  return (
    <div className="erp-page">
      <PageHeader title={v ? t('ts.week.of', { person: [v.employeeNo, v.name].filter(Boolean).join(' ') }) : t('ts.title')} description={v && t('ts.week.name', { from: show.day(v.weekStart), to: show.day(v.weekEnd) })}
        actions={<Link href={`${TIMESHEETS_PATH}?tab=sent`}>{t('ts.toList')}</Link>} />
      <Answer query={week}>{(w) => (
        <div className="erp-stack">
          <div className="erp-row"><SheetChip status={w.sheet.status} /><span className="erp-muted">{t('ts.version', { no: show.count(w.sheet.versionNo) })}</span></div>
          {w.sheet.correctionReason && <Banner tone="info" title={t('ts.correction.title', { no: w.sheet.versionNo })}><bdi dir="auto">{w.sheet.correctionReason}</bdi></Banner>}
          <WeekTable week={w} />
        </div>)}</Answer>
    </div>
  );
}
