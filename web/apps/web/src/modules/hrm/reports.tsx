// The attendance reports (slice S1.30b Build item 6; FR-HRM-ATT-19, FR-HRM-RPT-05): seven reports of the caller's scope with filters, a table of the answer's columns, the
// summary strip, paging and an export of exactly the filter shown (the export centre makes the file as the person, with the same scope and field security).
// Nothing here shows pay. Dates left empty mean the server's default (the last 30 days, or this month for the monthly reports).
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Button, DateField, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, TextField, ScrollRegion } from '@erp/ui';
import { formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { attendanceReportsApi, REPORT_CODES, type ReportFilter, type ReportRow } from '../../api/attendance-reports';
import { sendText } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { isDenied, useCompanyChoice, useNumberText, useOrgNames } from './live-parts';
import './attendance-reports-messages';
// The words of the values the reports answer are those of the screens they come from (B107).
import './attendance-days-messages';
import './attendance-messages';
import './devices-messages';
import './requests-messages';
import './live.css';

const exportApi: EngineApi = { send: sendText };
const PAGE = 100;
const ALL = 'all';

type Applies = 'dates' | 'unit' | 'location' | 'search' | 'status' | 'kind' | 'minAge';
const APPLIES: Record<string, Applies[]> = {
  muster_daily: ['dates', 'unit', 'location', 'search', 'status'],
  muster_monthly: ['dates', 'unit', 'location', 'search'],
  absenteeism: ['dates', 'unit', 'location', 'search'],
  late_early: ['dates', 'unit', 'location', 'search'],
  punch_log: ['dates', 'unit', 'location', 'search', 'kind'],
  overtime: ['dates', 'unit', 'location', 'search', 'status'],
  corrections: ['dates', 'unit', 'location', 'search', 'status'],
  field_duty: ['dates', 'unit', 'location', 'search', 'status'],
  place_days: ['dates', 'location'],
  device_sync: ['location', 'status'],
  exception_ageing: ['dates', 'unit', 'location', 'search', 'status', 'kind', 'minAge'],
  // S1.64c (R-978): phone punches with a location check counted by site and day, and the exception rate by site and week; counts only.
  location_sites: ['dates', 'location'],
  location_weeks: ['dates', 'location'],
};
const EXCEPTION_KINDS = ['missing_in', 'missing_out', 'late', 'early', 'absent', 'unscheduled', 'odd_count', 'outside_tolerance'];
/** Columns that only carry an id the person cannot use (the name beside it is shown instead). */
const HIDDEN = new Set(['companyId', 'employmentId', 'shiftId', 'deviceId', 'branchId', 'siteId', 'dayId', 'eventId', 'exceptionId', 'attendanceDayId', 'supersedesEventId', 'overtimeId', 'requestId', 'dutyId']);
/** The text of a coded value: the prefix of its key, by column (and by report where the same column means something else). */
const VALUE_TEXTS: Record<string, string> = { dayType: 'atd.daytype', result: 'atd.result', direction: 'att.direction', source: 'att.source', kind: 'exc.kind', origin: 'arep.duty.origin' };
const STATUS_TEXTS: Record<string, string> = { device_sync: 'dev.status', exception_ageing: 'exc.status', overtime: 'atd.ot.status', muster_daily: 'atd.result', corrections: 'req.status', field_duty: 'arep.duty' };
/** The choices of the status filter of a report that has one. */
const STATUSES: Record<string, string[]> = {
  muster_daily: ['present', 'absent', 'late', 'half_day', 'on_leave', 'holiday', 'weekly_off', 'on_duty', 'incomplete'],
  device_sync: ['active', 'offline', 'retired'],
  exception_ageing: ['open', 'regularized', 'accepted', 'rejected', 'closed'],
  corrections: ['submitted', 'approved', 'rejected', 'cancelled'],
  field_duty: ['waiting', 'approved', 'rejected', 'cancelled'],
  overtime: ['calculated', 'submitted', 'approved', 'rejected', 'paid', 'converted_to_comp_off'],
};
const SOURCES = ['web', 'mobile', 'biometric', 'kiosk', 'qr', 'hr_entry', 'import', 'regularization'];
const UNIT_COLUMNS = new Set(['orgUnitId', 'unitId']);
const DAY_COLUMNS = new Set(['workDate', 'eventDate', 'weekStart', 'firstDay', 'lastDay']);
/** Shares written as a decimal (a percentage or a fraction), shown as the exact decimal the server sent. */
const DECIMAL_COLUMNS = new Set(['absencePercent', 'exceptionShare', 'decisionHours']);
const KNOWN = new Set(['employeeNo', 'firstName', 'lastName', 'orgUnitId', 'unitId', 'locationId', 'workDate', 'dayType', 'result', 'firstIn', 'lastOut', 'workedMinutes', 'lateMinutes', 'earlyMinutes', 'overtimeMinutes',
  'month', 'presentDays', 'absentDays', 'lateDays', 'halfDays', 'leaveDays', 'holidayDays', 'weeklyOffDays', 'dutyDays', 'incompleteDays', 'scheduledDays', 'absencePercent', 'eventDate', 'eventAt', 'direction',
  'source', 'deviceSerialNo', 'receivedAt', 'isDuplicate', 'serialNo', 'model', 'status', 'lastSeenAt', 'lastSyncAt', 'lastError', 'syncCursorAt', 'openUnmappedPunches', 'kind', 'ageDays', 'createdAt',
  'requestedMinutes', 'approvedMinutes', 'compOffMinutes', 'updatedAt', 'rows', 'days', 'punches', 'people', 'inside', 'outside', 'atFieldDuty', 'accuracyInsufficient', 'unavailable', 'suspect', 'exceptions', 'sentLater', 'weekStart', 'exceptionShare',
  'requestedAt', 'decidedAt', 'decisionHours', 'averageDecisionHours', 'decidedByNo', 'origin', 'firstDay', 'lastDay', 'dutyLocationIds', 'hasArea', 'attendedDays', 'remote',
  'present', 'late', 'halfDay', 'absent', 'onLeave', 'onDuty', 'holiday', 'weeklyOff', 'incomplete']);
const ISO_DAY = /^\d{4}-\d{2}-\d{2}$/;
const ISO_MONTH = /^\d{4}-\d{2}$/;

export default function ReportsScreen() {
  const { t, has } = useText();
  const { can } = useShell();
  const text = useNumberText();
  const { numbers, locale } = useLocaleSettings();
  const refusal = useRefusal();
  useDocumentTitle(t('arep.title'));
  const allowed = can('hrm.attendance_reports.read');
  const { company, setCompany, options } = useCompanyChoice();
  const names = useOrgNames(company, allowed);
  const [code, setCode] = useState<string>('muster_daily');
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [unit, setUnit] = useState(ALL);
  const [location, setLocation] = useState(ALL);
  const [search, setSearch] = useState('');
  const [status, setStatus] = useState('');
  const [kind, setKind] = useState('');
  const [minAge, setMinAge] = useState('');
  const [offset, setOffset] = useState(0);
  const catalogue = useQuery({ queryKey: ['hrm', 'attendance-reports', 'catalogue'], queryFn: ({ signal }) => attendanceReportsApi.reports(signal), enabled: allowed, staleTime: 300_000 });
  const info = catalogue.data?.reports.find((r) => r.code === code);
  const applies = APPLIES[code] ?? [];
  const effectiveStatus = code === 'exception_ageing' && status === '' ? 'open' : status;
  const filter: ReportFilter = {
    companyId: company || undefined,
    ...(applies.includes('dates') ? { from: from?.toString(), to: to?.toString() } : {}),
    ...(applies.includes('unit') && unit !== ALL ? { unitId: unit } : {}),
    ...(applies.includes('location') && location !== ALL ? { locationId: location } : {}),
    ...(applies.includes('search') && search.trim() ? { search: search.trim() } : {}),
    ...(applies.includes('status') && effectiveStatus ? { status: effectiveStatus } : {}),
    ...(applies.includes('kind') && kind && kind !== ALL ? { kind } : {}),
    ...(applies.includes('minAge') && /^\d{1,3}$/.test(minAge.trim()) ? { minAgeDays: minAge.trim() } : {}),
  };
  const report = useQuery({
    queryKey: ['hrm', 'attendance-reports', code, filter, offset],
    queryFn: ({ signal }) => attendanceReportsApi.report(code, filter, { limit: PAGE, offset }, signal),
    enabled: allowed,
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('arep.title')} /><EmptyState title={t('arep.denied')} /></div>;
  const reset = () => setOffset(0);
  const change = <T,>(set: (v: T) => void) => (v: T) => { set(v); reset(); };
  const reportOptions = (catalogue.data?.reports.map((r) => r.code) ?? [...REPORT_CODES]).map((c) => ({ id: c, label: t(`arep.report.${c}` as MessageKey) }));
  const columns = (info?.columns ?? Object.keys(report.data?.items[0] ?? {})).filter((c) => !HIDDEN.has(c));
  const label = (c: string) => (KNOWN.has(c) ? t(`arep.col.${c}` as MessageKey) : c);
  /** A coded value in words; a value this build has no words for stays as it is. */
  const worded = (prefix: string | undefined, v: string) => (prefix && has(`${prefix}.${v}`) ? t(`${prefix}.${v}` as MessageKey) : v);
  const textsOf = (column: string) => (column === 'status' ? STATUS_TEXTS[code] : VALUE_TEXTS[column]);
  const summaryLabel = (key: string) => {
    const [group = '', value] = key.split('.');
    return value === undefined ? label(group) : worded(textsOf(group), value);
  };
  const statusOptions = (STATUSES[code] ?? []).map((s) => ({ id: s, label: worded(STATUS_TEXTS[code], s) }));
  const cell = (c: string, row: ReportRow): string => {
    const v = row[c];
    if (v === null || v === undefined || v === '') return '';
    if (UNIT_COLUMNS.has(c)) return names.unitName(String(v));
    if (c === 'locationId') return names.locationName(String(v));
    if (Array.isArray(v)) return v.map((id) => names.locationName(String(id))).join(locale === 'ur' ? '، ' : ', ');
    if (typeof v === 'boolean') return v ? t('arep.yes') : t('arep.no');
    if (typeof v === 'number') return DECIMAL_COLUMNS.has(c) ? formatDecimal(String(v), numbers) : text.count(v);
    if (DAY_COLUMNS.has(c) && ISO_DAY.test(v)) return text.date(v);
    if (c === 'month' && (ISO_MONTH.test(v) || ISO_DAY.test(v))) return text.date(`${v.slice(0, 7)}-01`);
    if (/^\d{4}-\d{2}-\d{2}T/.test(v)) return text.dateTime(v);
    return worded(textsOf(c), v);
  };
  const data = report.data;
  const exportColumns = columns.map((c) => ({ field: c, label: label(c) }));
  const exportQuery = Object.fromEntries(Object.entries(filter).filter(([, v]) => v !== undefined)) as Record<string, string>;
  const shown = data ? { from: offset + 1, to: offset + data.items.length } : null;
  const dateRange = applies.includes('dates');
  return (
    <div className="erp-page">
      <PageHeader title={t('arep.title')} description={t('arep.description')} />
      <div className="erp-stack">
        <form className="erp-row erp-wrap erp-pos-controls" role="search" aria-label={t('arep.filters')} onSubmit={(e) => e.preventDefault()}>
          <SelectField label={t('arep.report')} options={reportOptions} value={code} onChange={(v) => { setCode(v); setStatus(''); setKind(''); setOffset(0); }} />
          {options.length > 1 && <SelectField label={t('arep.company')} options={options} value={company} onChange={(v) => { setCompany(v); setUnit(ALL); setLocation(ALL); setOffset(0); }} />}
          {dateRange && <DateField label={t('arep.from')} value={from} onChange={(v) => change(setFrom)(v ? parseDate(v.toString()) : null)} help={code === 'muster_monthly' || code === 'absenteeism' ? t('arep.months.help') : undefined} />}
          {dateRange && <DateField label={t('arep.to')} value={to} onChange={(v) => change(setTo)(v ? parseDate(v.toString()) : null)} />}
          {applies.includes('unit') && <SelectField label={t('arep.unit')} options={[{ id: ALL, label: t('arep.all') }, ...names.units]} value={unit} onChange={change(setUnit)} />}
          {applies.includes('location') && <SelectField label={t('arep.location')} options={[{ id: ALL, label: t('arep.all') }, ...names.locations]} value={location} onChange={change(setLocation)} />}
          {applies.includes('search') && <TextField label={t('arep.search')} value={search} onChange={change(setSearch)} />}
          {applies.includes('status') && <SelectField label={t('arep.status')} options={code === 'exception_ageing' ? statusOptions : [{ id: ALL, label: t('arep.all') }, ...statusOptions]}
            value={effectiveStatus || ALL} onChange={change((v: string) => setStatus(v === ALL ? '' : v))} />}
          {applies.includes('kind') && (code === 'exception_ageing'
            ? <SelectField label={t('arep.kind')} options={[{ id: ALL, label: t('arep.exc.kind.all') }, ...EXCEPTION_KINDS.map((k) => ({ id: k, label: t(`exc.kind.${k}` as MessageKey) }))]} value={kind || ALL} onChange={change(setKind)} />
            : <SelectField label={t('arep.kind.source')} options={[{ id: ALL, label: t('arep.all') }, ...SOURCES.map((k) => ({ id: k, label: worded('att.source', k) }))]} value={kind || ALL} onChange={change(setKind)} />)}
          {applies.includes('minAge') && <TextField label={t('arep.minAge')} value={minAge} onChange={change(setMinAge)} inputMode="numeric" isCode maxLength={3} />}
          {can('itg.exports.run') && info && data && (
            <EngineProvider api={exportApi}>
              <ExportButton source={info.exportType} title={t(`arep.report.${code}` as MessageKey)} companyId={company || null} columns={exportColumns} query={exportQuery} search={filter.search ?? null} />
            </EngineProvider>
          )}
        </form>
        {code === 'place_days' && <p className="erp-small erp-muted">{t('arep.placeDays.help')}</p>}
        {code === 'field_duty' && <p className="erp-small erp-muted">{t('arep.fieldDuty.help')}</p>}
        {report.isPending && <Skeleton lines={5} />}
        {report.isError && (
          <ErrorPanel title={t('arep.loadError')} message={isDenied(report.error) ? t('arep.denied') : refusal(report.error)}
            action={isDenied(report.error) ? null : <Button variant="primary" onPress={() => { void report.refetch(); }}>{t('common.retry')}</Button>} />
        )}
        {data && Object.keys(data.summary).length > 0 && (
          <dl className="erp-row erp-wrap" aria-label={t('arep.summary')}>
            {Object.entries(data.summary).map(([key, value]) => <div key={key} className="erp-card erp-live-card" data-static="true"><dt className="erp-live-card-label"><bdi>{summaryLabel(key)}</bdi></dt><dd className="erp-live-card-count">{text.count(value)}</dd></div>)}
          </dl>
        )}
        {data && (data.items.length === 0 ? <EmptyState title={t('arep.empty')}>{t('arep.empty.body')}</EmptyState> : (
          <>
            <ScrollRegion className="erp-live-scroll" label={t(`arep.report.${code}` as MessageKey)}>
              <table className="erp-table erp-pos-table">
                <caption className="erp-visually-hidden">{t(`arep.report.${code}` as MessageKey)}</caption>
                <thead><tr>{columns.map((c) => <th key={c} scope="col">{label(c)}</th>)}</tr></thead>
                <tbody>{data.items.map((row, i) => <tr key={String(row.employmentId ?? row.deviceId ?? i) + String(row.workDate ?? row.eventAt ?? row.month ?? i) + i}>{columns.map((c) => <td key={c}><bdi>{cell(c, row)}</bdi></td>)}</tr>)}</tbody>
              </table>
            </ScrollRegion>
            <div className="erp-row erp-wrap">
              {shown && <span className="erp-muted">{t('arep.page', { from: text.count(shown.from), to: text.count(shown.to) })}{data.total !== null ? ` · ${t('arep.summary.total', { count: text.count(data.total) })}` : ''}</span>}
              {offset > 0 && <Button variant="secondary" onPress={() => setOffset(Math.max(0, offset - PAGE))}>{t('arep.previous')}</Button>}
              {data.next !== null && <Button variant="secondary" onPress={() => setOffset(data.next as number)}>{t('arep.next')}</Button>}
            </div>
          </>
        ))}
      </div>
    </div>
  );
}
