// Shared by the timesheet screens and the approvals card (slice S1.90): how hours, days and names are shown, the states of a query, and a week as it was sent, with what a correction changes.
import type { ReactNode } from 'react';
import { Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, StatusChip, type Status } from '@erp/ui';
import { digitsOf, formatDate, formatInteger, intlLocale, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { Sheet, SheetDay, SheetEntry, SheetProject, SheetStatus } from '../../api/timesheets';
import { nameOf, type Names } from '../../api/workflow';
import { rowKey } from './timesheets-model';
import './timesheets-messages';
import './timesheets.css';

export const TS = ['hrm', 'timesheets'] as const;
export const TIMESHEETS_PATH = '/timesheets';
const TONE: Record<SheetStatus, Status> = { draft: 'draft', submitted: 'pending', approved: 'approved', superseded: 'inactive', cancelled: 'inactive' };

export function useShow() {
  const { locale, numbers, timeZone } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const intl = (iso: string, options: Intl.DateTimeFormatOptions) => new Intl.DateTimeFormat(intlLocale(lang, numbers), { ...options, timeZone: 'UTC' }).format(new Date(`${iso}T12:00:00Z`));
  return {
    name: (names: Names | string | null | undefined) => (typeof names === 'string' ? names : nameOf(names, locale)),
    hours: (minutes: number) => isolate(`${formatInteger(Math.floor(minutes / 60), numbers)}:${digitsOf(String(minutes % 60).padStart(2, '0'), numbers.digits)}`),
    day: (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, 'UTC', numbers),
    weekday: (iso: string) => intl(iso, { weekday: 'short' }),
    dayMonth: (iso: string) => intl(iso, { day: 'numeric', month: 'short' }),
    /** "Monday 14 December", spoken with a cell. */
    long: (iso: string) => intl(iso, { weekday: 'long', day: 'numeric', month: 'long' }),
    at: (iso: string | null) => (iso ? formatDate(iso, lang, timeZone, numbers) : ''),
    count: (n: number) => formatInteger(n, numbers),
    numbers,
  };
}

/** The server's words for a refusal; a rule of the lists is told by its own text. */
export function useWords(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (!(error instanceof ApiProblem)) return t('ts.error');
    if (error.status === 0) return t('ts.error.network');
    if (error.detail === 'ck_timesheet_lists_rules') return server('errors.hrm.timesheet.lists_fixed') ?? t('ts.error');
    const field = Object.values(error.fieldErrors)[0]?.[0] ?? error.errors[0];
    return (field ? server(field) : null) ?? server(error.key) ?? t('ts.error');
  };
}

export function Answer<T>({ query, lines = 6, children }: { query: { isError: boolean; error: unknown; data: T | undefined; refetch: () => unknown }; lines?: number; children: (data: T) => ReactNode }) {
  const { t } = useText();
  const words = useWords();
  if (query.data !== undefined && !query.isError) return <>{children(query.data)}</>;
  if (!query.isError) return <Skeleton lines={lines} />;
  const status = query.error instanceof ApiProblem ? query.error.status : 0;
  if (status === 403) return <EmptyState title={t('ts.denied')}>{t('ts.denied.body')}</EmptyState>;
  if (status === 404) return <EmptyState title={t('ts.gone')}>{t('ts.gone.body')}</EmptyState>;
  return <ErrorPanel title={t('ts.loadError')} message={words(query.error)} action={<Button onPress={() => { void query.refetch(); }}>{t('ts.retry')}</Button>} />;
}

export function Pager({ total, offset, size, onOffset }: { total: number; offset: number; size: number; onOffset: (offset: number) => void }) {
  const { t } = useText();
  const show = useShow();
  if (total <= size && offset === 0) return null;
  return (
    <div className="erp-row">
      <span className="erp-muted">{t('ts.page', { from: show.count(offset + 1), to: show.count(Math.min(offset + size, total)), total: show.count(total) })}</span>
      <Button variant="quiet" isDisabled={offset === 0} onPress={() => onOffset(Math.max(0, offset - size))}>{t('ts.page.previous')}</Button>
      <Button variant="quiet" isDisabled={offset + size >= total} onPress={() => onOffset(offset + size)}>{t('ts.page.next')}</Button>
    </div>
  );
}

export function SheetChip({ status }: { status: SheetStatus }) {
  const { t } = useText();
  return <StatusChip status={TONE[status]} label={t(`ts.status.${status}` as MessageKey)} />;
}

/** Project, its client and the task: the head of a row. */
export function LineName({ project, taskId }: { project: SheetProject | undefined; taskId: string | null }) {
  const { t } = useText();
  const show = useShow();
  const task = taskId === null ? undefined : project?.tasks.find((k) => k.id === taskId);
  return (
    <span className="erp-ts-line">
      <bdi>{project ? show.name(project.name) || project.code : t('ts.unknown')}</bdi>
      {task && <span><bdi>{show.name(task.name) || task.code}</bdi></span>}
      {project?.clientName && <span className="erp-small erp-muted"><bdi>{show.name(project.clientName)}</bdi></span>}
    </span>
  );
}

export function DayHeads({ days }: { days: readonly SheetDay[] }) {
  const show = useShow();
  return <>{days.map((d) => <th key={d.date} scope="col"><span className="erp-ts-day">{show.weekday(d.date)}</span> <bdi className="erp-ts-day">{show.dayMonth(d.date)}</bdi></th>)}</>;
}

/** What the attendance record says of each day: information only (R-2731). */
export function AttendanceRow({ days, before, after }: { days: readonly SheetDay[]; before: number; after: number }) {
  const { t } = useText();
  const show = useShow();
  return (
    <tr className="erp-muted">
      <th scope="row" colSpan={before}>{t('ts.attendance')}</th>
      {days.map((d) => <td key={d.date}>{d.attendanceMinutes === null ? '–' : show.hours(d.attendanceMinutes)}</td>)}
      <td>{days.some((d) => d.attendanceMinutes !== null) ? show.hours(days.reduce((n, d) => n + (d.attendanceMinutes ?? 0), 0)) : '–'}</td>
      {after > 0 && <td colSpan={after} />}
    </tr>
  );
}

interface Line { projectId: string; taskId: string | null; billable: boolean; now: Map<string, SheetEntry>; was: Map<string, SheetEntry> }

/** A week that is not being written: the hours, the notes and, for a correction, what each changed cell held before. */
export function WeekTable({ week }: { week: { days: SheetDay[]; attendanceShown: boolean; before: SheetEntry[] | null; projects: SheetProject[]; sheet: Pick<Sheet, 'entries'> } }) {
  const { t } = useText();
  const show = useShow();
  const { days, before, projects, sheet: { entries } } = week;
  const lines = new Map<string, Line>();
  const put = (list: readonly SheetEntry[], side: 'now' | 'was') => {
    for (const e of list) {
      const key = rowKey(e);
      const line = lines.get(key) ?? { projectId: e.projectId, taskId: e.taskId, billable: e.billable, now: new Map(), was: new Map() };
      line[side].set(e.date, e);
      lines.set(key, line);
    }
  };
  put(entries, 'now');
  put(before ?? [], 'was');
  if (lines.size === 0) return <EmptyState title={t('ts.week.none')} />;
  const place = new Map(projects.map((p, i) => [p.id, i]));
  const rows = [...lines.entries()].sort(([, a], [, b]) => (place.get(a.projectId) ?? 0) - (place.get(b.projectId) ?? 0));
  const total = (list: Iterable<SheetEntry>) => [...list].reduce((n, e) => n + e.minutes, 0);
  const notes = entries.filter((e) => e.note);
  const cell = (line: Line, date: string) => {
    const [now, was] = [line.now.get(date)?.minutes ?? 0, line.was.get(date)?.minutes ?? 0];
    return <>{now > 0 ? show.hours(now) : ''}{before && now !== was && <span className="erp-ts-was">{t('ts.was', { hours: was > 0 ? show.hours(was) : t('ts.nothing') })}</span>}</>;
  };
  return (
    <div className="erp-stack">
      <ScrollRegion label={t('ts.week.table')}>
        <table className="erp-table erp-ts-table">
          <caption className="erp-visually-hidden">{t('ts.week.table')}</caption>
          <thead><tr><th scope="col">{t('ts.col.project')}</th><th scope="col">{t('ts.col.billable')}</th><DayHeads days={days} /><th scope="col">{t('ts.col.total')}</th></tr></thead>
          <tbody>{rows.map(([key, line]) => (
            <tr key={key}>
              <th scope="row"><LineName project={projects.find((p) => p.id === line.projectId)} taskId={line.taskId} /></th>
              <td>{t(line.billable ? 'ts.yes' : 'ts.no')}</td>
              {days.map((d) => <td key={d.date}>{cell(line, d.date)}</td>)}
              <td>{show.hours(total(line.now.values()))}</td>
            </tr>))}</tbody>
          <tfoot>
            <tr>
              <th scope="row" colSpan={2}>{t('ts.col.total')}</th>
              {days.map((d) => <td key={d.date}>{show.hours(total(entries.filter((e) => e.date === d.date)))}</td>)}
              <td><strong>{show.hours(total(entries))}</strong></td>
            </tr>
            {week.attendanceShown && <AttendanceRow days={days} before={2} after={0} />}
          </tfoot>
        </table>
      </ScrollRegion>
      <p>{t('ts.billable.sum', { hours: show.hours(total(entries.filter((e) => e.billable))) })}</p>
      {notes.length > 0 && (
        <section aria-label={t('ts.notes')}>
          <h3>{t('ts.notes')}</h3>
          <ul>{notes.map((e) => { const p = projects.find((x) => x.id === e.projectId); return <li key={`${rowKey(e)}@${e.date}`}>{show.long(e.date)}, <bdi>{p ? show.name(p.name) || p.code : ''}</bdi>: <bdi dir="auto">{e.note}</bdi></li>; })}</ul>
        </section>)}
    </div>
  );
}
