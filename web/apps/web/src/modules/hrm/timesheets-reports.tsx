// The timesheet reports (slice S1.90; FR-HRM-ATT-22, R-2733): hours by project, client or person, whole or per week or month, with the billable share, and the single entries behind a line. Approved
// hours; weeks that wait are added only when asked for, and the page says so. A file holds exactly what the screen shows, through the export centre.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { parseDate, startOfMonth, today, type CalendarDate } from '@internationalized/date';
import { EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { Button, DateField, EmptyState, Link, ScrollRegion, SelectField, SwitchField } from '@erp/ui';
import { formatDecimal, useText, type MessageKey } from '@erp/i18n';
import { sendText } from '../../api/client';
import { timesheetsApi, type EntryLine, type HoursLine, type Report } from '../../api/timesheets';
import { useShell } from '../../shell/context';
import { percent } from './timesheets-model';
import { Answer, Pager, TIMESHEETS_PATH, TS, useShow } from './timesheets-table';

const api: EngineApi = { send: sendText };
const PAGE = 100;
const BY = ['project', 'client', 'person'] as const;
type By = (typeof BY)[number];
const ANY = 'any';
const FILE = {
  hours: ['code', 'name', 'period', 'minutes', 'hours', 'billableMinutes', 'billableHours', 'billableShare'],
  entries: ['date', 'employeeNo', 'name', 'clientCode', 'client', 'projectCode', 'project', 'taskCode', 'task', 'billable', 'minutes', 'hours', 'note', 'approved'],
};
interface Only { by: By; id: string | null; label: string }

export default function TimesheetReports() {
  const { t } = useText();
  const { me, activeCompany, can } = useShell();
  const show = useShow();
  const now = today(me.timeZone);
  const [company, setCompany] = useState(activeCompany?.id ?? (me.companies.length > 1 ? ANY : me.companies[0]?.id ?? ANY));
  const [view, setView] = useState<'hours' | 'entries'>('hours');
  const [by, setBy] = useState<By>('project');
  const [period, setPeriod] = useState('none');
  const [from, setFrom] = useState<CalendarDate | null>(startOfMonth(now));
  const [to, setTo] = useState<CalendarDate | null>(now);
  const [waiting, setWaiting] = useState(false);
  const [only, setOnly] = useState<Only[]>([]);
  const [offset, setOffset] = useState(0);
  const [half, setHalf] = useState({ from: false, to: false });
  const whole = !!from && !!to && !half.from && !half.to;
  const first = <T,>(set: (v: T) => void) => (v: T) => { set(v); setOffset(0); };
  const of = (kind: By) => only.find((o) => o.by === kind);
  const filter = {
    companyId: company === ANY ? null : company, from: from?.toString(), to: to?.toString(), waiting: waiting || null, projectId: of('project')?.id, clientId: of('client')?.id, noClient: of('client')?.id === null || null,
    employmentId: of('person')?.id, ...(view === 'hours' ? { by, period } : {}),
  };
  const ask = { ...filter, offset, limit: PAGE };
  const report = useQuery<Report<HoursLine> | Report<EntryLine>>({
    queryKey: [...TS, 'report', view, ask], queryFn: ({ signal }) => (view === 'hours' ? timesheetsApi.hours(ask, signal) : timesheetsApi.entries(ask, signal)), enabled: whole, retry: false,
  });
  const share = (value: number | null) => { const p = percent(value); return p === null ? '' : t('ts.percent', { value: formatDecimal(p, show.numbers) }); };
  const named = (line: HoursLine) => (line.id === null ? t('ts.noClient') : show.name(line.name) || line.code || '');
  // The entries behind a line: the same filter, narrowed to the line and its period.
  const open = (line: HoursLine) => {
    setOnly((all) => [...all.filter((o) => o.by !== by), { by, id: line.id, label: named(line) }]);
    if (line.period && line.periodEnd && from && to) {
      const [a, b] = [parseDate(line.period), parseDate(line.periodEnd)];
      if (a.compare(from) > 0) setFrom(a);
      if (b.compare(to) < 0) setTo(b);
    }
    setView('entries');
    setOffset(0);
  };
  const title = t(`ts.report.${view}`);
  return (
    <div className="erp-stack">
      <div className="erp-ts-fields" role="search" aria-label={t('ts.filters')}>
        <SelectField label={t('ts.report')} options={(['hours', 'entries'] as const).map((v) => ({ id: v, label: t(`ts.report.${v}`) }))} value={view} onChange={(v) => first(setView)(v as 'hours')} />
        {me.companies.length > 1 && <SelectField label={t('ts.company')} options={[{ id: ANY, label: t('ts.all') }, ...me.companies.map((c) => ({ id: c.id, label: show.name(c.name) || c.code }))]} value={company} onChange={first(setCompany)} />}
        {view === 'hours' && <SelectField label={t('ts.by')} options={BY.map((b) => ({ id: b, label: t(`ts.by.${b}`) }))} value={by} onChange={(v) => first(setBy)(v as By)} />}
        {view === 'hours' && <SelectField label={t('ts.period')} options={(['none', 'week', 'month'] as const).map((p) => ({ id: p, label: t(`ts.period.${p}`) }))} value={period} onChange={first(setPeriod)} />}
        <DateField label={t('ts.from')} isRequired value={from} onChange={(v) => first(setFrom)(v ? parseDate(v.toString()) : null)} onUnfinished={(u) => setHalf((h) => ({ ...h, from: u }))} />
        <DateField label={t('ts.to')} isRequired value={to} onChange={(v) => first(setTo)(v ? parseDate(v.toString()) : null)} onUnfinished={(u) => setHalf((h) => ({ ...h, to: u }))} />
        <SwitchField label={t('ts.waiting')} isSelected={waiting} onChange={first(setWaiting)} />
      </div>
      <p className="erp-muted">{t(waiting ? 'ts.waiting.on' : 'ts.waiting.off')}</p>
      {only.length > 0 && (
        <div className="erp-row">{only.map((o) => <Button key={o.by} variant="quiet" onPress={() => { setOnly((all) => all.filter((x) => x !== o)); setOffset(0); }}>{t('ts.only', { what: t(`ts.by.${o.by}`), name: o.label })}</Button>)}</div>)}
      {!whole ? <EmptyState title={t('ts.report.dates')} /> : (
        <Answer query={report}>{(data) => (data.items.length === 0 ? <EmptyState title={t('ts.report.none')}>{t('ts.report.none.body')}</EmptyState> : (
          <>
            <dl className="erp-row">
              <div className="erp-row"><dt className="erp-muted">{t('ts.col.hours')}</dt><dd><strong>{show.hours(data.minutes)}</strong></dd></div>
              <div className="erp-row"><dt className="erp-muted">{t('ts.col.billable')}</dt><dd><strong>{show.hours(data.billableMinutes)}</strong></dd></div>
              <div className="erp-row"><dt className="erp-muted">{t('ts.col.share')}</dt><dd><strong>{share(data.billableShare)}</strong></dd></div>
            </dl>
            <ScrollRegion label={title}>
              <table className="erp-table">
                <caption className="erp-visually-hidden">{title}</caption>
                {view === 'hours' ? <Hours lines={data.items as HoursLine[]} by={by} period={period} share={share} named={named} onOpen={open} /> : <Entries lines={data.items as EntryLine[]} waiting={waiting} />}
              </table>
            </ScrollRegion>
            <Pager total={data.total} offset={offset} size={PAGE} onOffset={setOffset} />
            {can('itg.exports.run') && (
              <EngineProvider api={api}>
                <div className="erp-row"><ExportButton source={`hrm.rpt_att_timesheet_${view}`} title={title} companyId={company === ANY ? null : company} query={filter}
                  columns={FILE[view].map((c) => ({ field: c, label: t(`ts.file.${c}` as MessageKey) }))} /></div>
              </EngineProvider>)}
          </>))}</Answer>)}
    </div>
  );
}

function Hours({ lines, by, period, share, named, onOpen }: { lines: HoursLine[]; by: By; period: string; share: (v: number | null) => string; named: (line: HoursLine) => string; onOpen: (line: HoursLine) => void }) {
  const { t } = useText();
  const show = useShow();
  return (
    <>
      <thead><tr><th scope="col">{t(`ts.by.${by}`)}</th>{period !== 'none' && <th scope="col">{t('ts.period')}</th>}<th scope="col">{t('ts.col.hours')}</th><th scope="col">{t('ts.col.billable')}</th><th scope="col">{t('ts.col.share')}</th><th scope="col"><span className="erp-visually-hidden">{t('ts.col.actions')}</span></th></tr></thead>
      <tbody>{lines.map((l) => {
        const when = l.period && l.periodEnd ? t('ts.week.name', { from: show.day(l.period), to: show.day(l.periodEnd) }) : '';
        return (
          <tr key={`${l.id}|${l.period}`}>
            <th scope="row"><bdi>{named(l)}</bdi> {l.code && <bdi className="erp-code erp-small erp-muted">{l.code}</bdi>}</th>
            {period !== 'none' && <td>{when}</td>}
            <td>{show.hours(l.minutes)}</td><td>{show.hours(l.billableMinutes)}</td><td>{share(l.billableShare)}</td>
            <td><Button variant="quiet" aria-label={t('ts.entries.of', { name: [named(l), when].filter(Boolean).join(', ') })} onPress={() => onOpen(l)}>{t('ts.entries.show')}</Button></td>
          </tr>);
      })}</tbody>
    </>
  );
}

function Entries({ lines, waiting }: { lines: EntryLine[]; waiting: boolean }) {
  const { t } = useText();
  const { can } = useShell();
  const show = useShow();
  const label = (l: { code: string; name: Parameters<typeof show.name>[0] } | null) => (l ? show.name(l.name) || l.code : '');
  return (
    <>
      <thead><tr>{(['day', 'employee', 'client', 'project', 'task', 'hours', 'billable', 'note'] as const).map((c) => <th key={c} scope="col">{t(`ts.col.${c}`)}</th>)}{waiting && <th scope="col">{t('ts.col.status')}</th>}</tr></thead>
      <tbody>{lines.map((l) => (
        <tr key={l.id}>
          <th scope="row">{can('hrm.timesheets.read') ? <Link href={`${TIMESHEETS_PATH}/${l.timesheetId}`}>{show.day(l.date)}</Link> : show.day(l.date)}</th>
          <td><bdi>{l.employeeNo}</bdi> <bdi>{l.name}</bdi></td>
          <td><bdi>{label(l.client)}</bdi></td><td><bdi>{label(l.project)}</bdi></td><td><bdi>{label(l.task)}</bdi></td>
          <td>{show.hours(l.minutes)}</td><td>{t(l.billable ? 'ts.yes' : 'ts.no')}</td><td><bdi dir="auto">{l.note}</bdi></td>
          {waiting && <td>{t(l.approved ? 'ts.status.approved' : 'ts.status.submitted')}</td>}
        </tr>))}</tbody>
    </>
  );
}
