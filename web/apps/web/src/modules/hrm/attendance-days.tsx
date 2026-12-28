// A person's attendance day by day, with the result and why (slice S1.89a; FR-HRM-ATT-10). A day the engine has not worked out yet says so, and can be
// asked why. Every answer is the server's; the page adds no rule.
import { Fragment, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { attendanceDaysApi, type DayRow } from '../../api/attendance-days';
import { useShell } from '../../shell/context';
import { WorkOutAgain } from './attendance-days-again';
import { Frame, KEY, Loaded, Why, useDay, useMonth, usePerson, useRefusal, useToday } from './attendance-own';

const TONE: Record<string, 'approved' | 'rejected' | 'pending' | 'inactive'> = {
  present: 'approved', on_duty: 'approved', absent: 'rejected', incomplete: 'pending', late: 'pending', half_day: 'pending', on_leave: 'inactive', holiday: 'inactive', weekly_off: 'inactive',
};

export default function AttendanceDaysScreen() {
  const { t } = useText();
  const { can } = useShell();
  const allowed = can('hrm.attendance_days.read');
  const person = usePerson();
  const month = useMonth();
  const today = useToday();
  const to = month.to > today ? today : month.to;
  const query = useQuery({
    queryKey: [...KEY, 'days', person.employmentId, month.from, to],
    queryFn: ({ signal }) => attendanceDaysApi.days(person.employmentId as string, month.from, to, signal),
    enabled: allowed && !!person.employmentId,
  });
  return (
    <Frame title={t('atd.days.title')} intro={t('atd.days.intro')} allowed={allowed}>
      <div>{person.picker}{month.picker}</div>
      {person.employmentId && <WorkOutAgain key={`${person.employmentId}-${month.month}`} employmentId={person.employmentId} companyId={person.companyId} from={month.from} to={to} />}
      {!person.employmentId ? (person.ready ? <EmptyState title={t('atd.person.none')} /> : <Skeleton lines={6} />) : (
        <Loaded query={query}>{(data) => <Table employmentId={data.employmentId} from={month.from} to={to} rows={data.days} />}</Loaded>
      )}
    </Frame>
  );
}

function Table({ employmentId, from, to, rows }: { employmentId: string; from: string; to: string; rows: DayRow[] }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const day = useDay();
  const [open, setOpen] = useState<string | null>(null);
  const byDate = new Map(rows.map((r) => [r.workDate, r]));
  const dates: string[] = [];
  for (let d = new Date(`${to}T12:00:00Z`); d.toISOString().slice(0, 10) >= from; d.setUTCDate(d.getUTCDate() - 1)) dates.push(d.toISOString().slice(0, 10));
  const time = (v: string | null | undefined) => (v ? formatDateTime(v, lang, timeZone, numbers) : '');
  const minutes = (v: number | undefined) => (v ? t('atd.minutes', { count: v }) : '');
  return (
    <ScrollRegion className="erp-live-scroll" label={t('atd.days.title')}><table className="erp-table erp-pos-table">
      <caption className="erp-visually-hidden">{t('atd.days.title')}</caption>
      <thead><tr>
        <th scope="col">{t('atd.col.day')}</th><th scope="col">{t('atd.col.result')}</th><th scope="col">{t('atd.col.in')}</th><th scope="col">{t('atd.col.out')}</th>
        <th scope="col">{t('atd.col.worked')}</th><th scope="col">{t('atd.col.late')}</th><th scope="col">{t('atd.col.early')}</th><th scope="col">{t('atd.col.why')}</th>
      </tr></thead>
      <tbody>{dates.map((date) => {
        const r = byDate.get(date);
        return (
          <Fragment key={date}>
            <tr>
              <th scope="row"><bdi>{day(date)}</bdi></th>
              <td>{r ? <StatusChip status={TONE[r.result] ?? 'inactive'} label={t(`atd.result.${r.result}` as MessageKey)} /> : t('atd.days.not_worked_out')}</td>
              <td><bdi>{time(r?.firstIn)}</bdi></td><td><bdi>{time(r?.lastOut)}</bdi></td>
              <td>{minutes(r?.workedMinutes)}</td><td>{minutes(r?.lateMinutes)}</td><td>{minutes(r?.earlyMinutes)}</td>
              <td><Button variant="quiet" aria-expanded={open === date} aria-label={t('atd.why.of', { day: day(date) })} onPress={() => setOpen(open === date ? null : date)}>{open === date ? t('atd.why.hide') : t('atd.why.show')}</Button></td>
            </tr>
            {open === date && <tr><td colSpan={8}>{r?.explanation ? <Why lines={[r.explanation, ...(r.explanation.steps ?? [])]} /> : <NotWorkedOut employmentId={employmentId} date={date} />}</td></tr>}
          </Fragment>
        );
      })}</tbody>
    </table></ScrollRegion>
  );
}

/** Why a day has no result yet, or what working it out now would say. */
function NotWorkedOut({ employmentId, date }: { employmentId: string; date: string }) {
  const { t, server } = useText();
  const refusal = useRefusal();
  const query = useQuery({ queryKey: [...KEY, 'why', employmentId, date], queryFn: ({ signal }) => attendanceDaysApi.explain(employmentId, date, signal) });
  if (query.isPending) return <Skeleton lines={2} />;
  if (query.isError) return <p role="alert">{refusal(query.error)}</p>;
  const p = query.data.preview;
  if (p?.explanation) return <><p>{t('atd.why.preview')}</p><Why lines={[p.explanation, ...(p.explanation.steps ?? [])]} /></>;
  return <p>{(p?.reason ? server(p.reason) : null) ?? t('atd.why.unknown')}</p>;
}
