// The planned shifts of the coming days (gap part G25, R-3785; FR-HRM-ATT-07; `/me/shifts`): one's own, or those of a person the caller may see. A roster itself names colleagues, so an employee reads this page and not the
// roster. The message about a published roster opens it as `/me/shifts/<employment>/<day>`.
import { useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatDate, formatInteger, formatWeekday, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { rosterApi, type PlannedDay } from '../../api/rosters';
import { useAnswerWords } from '../../app/answer';
import { useShell } from '../../shell/context';
import { IsoDateField, nameOf } from '../hr/employee-pickers';
import { usePerson } from './attendance-own';
import './rosters-messages';

const PATH = '/me/shifts';
const STEP = 28;

export default function MyShiftsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('ros.my.title'));
  if (!can('hrm.shift_effective.read')) return <div className="erp-page"><PageHeader title={t('ros.my.title')} /><EmptyState title={t('ros.my.denied')} /></div>;
  return <Planned />;
}

function Planned() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const words = useAnswerWords(t('ros.loadError'));
  const navigate = useNavigate();
  const [asked, day] = (useParams()['*'] ?? '').split('/');
  const person = usePerson();
  const [from, setFrom] = useState<string>('');
  // Who is picked on the page goes before the person of the address.
  const employment = person.picked ?? (asked || person.employmentId) ?? null;
  const start = from || (!person.picked && day ? day : '');
  const planned = useQuery({
    queryKey: ['hrm', 'planned-shifts', employment, start], enabled: person.ready && (start === '' || start >= '2000'), gcTime: 0, // a year half typed asks nothing
    queryFn: ({ signal }) => rosterApi.planned(employment, start || null, start ? parseDate(start).add({ days: STEP - 1 }).toString() : null, signal),
  });
  const data = planned.data;
  const move = (days: number) => { if (data) setFrom(parseDate(data.from).add({ days }).toString()); };
  const date = (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, 'UTC', numbers);
  const weekday = (iso: string) => formatWeekday(new Date(`${iso}T12:00:00Z`).getUTCDay(), lang, numbers);
  const hours = (d: PlannedDay) => {
    if (!d.start || !d.end) return '';
    const [a, b] = [d.start.slice(0, 5), d.end.slice(0, 5)];
    return t(d.crossesMidnight ? 'ros.my.nextDay' : 'ros.period', d.crossesMidnight ? { start: a, end: b } : { from: a, to: b });
  };
  const caption = data ? t('ros.period', { from: date(data.from), to: date(data.to) }) : '';
  return (
    <div className="erp-page">
      <PageHeader title={t(data && !data.own ? 'ros.my.team' : 'ros.my.title')} description={t('ros.my.description')} />
      <div className="erp-stack">
        <div className="erp-row erp-wrap">
          {person.picker}
          <IsoDateField label={t('ros.my.from')} value={start || (data?.from ?? '')} onChange={setFrom} />
          <Button variant="secondary" isDisabled={!data} onPress={() => move(-STEP)}>{t('ros.my.earlier')}</Button>
          <Button variant="secondary" isDisabled={!data} onPress={() => move(STEP)}>{t('ros.my.later')}</Button>
          {asked && <Button variant="quiet" onPress={() => { setFrom(''); void navigate(PATH); }}>{t('ros.my.title')}</Button>}
        </div>
        {planned.isPending && <Skeleton lines={6} />}
        {planned.isError && <ErrorPanel title={t('ros.my.title')} message={words(planned.error)} />}
        {data && (<>
          <p role="status">{!data.own && <><bdi>{t('ros.my.of', { number: data.employeeNo })}</bdi>{' · '}</>}{caption}</p>
          <ScrollRegion label={caption}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{caption}</caption>
              <thead><tr><th scope="col">{t('ros.my.day')}</th><th scope="col">{t('ros.field.shift')}</th><th scope="col">{t('ros.my.hours')}</th><th scope="col">{t('ros.my.place')}</th></tr></thead>
              <tbody>{data.days.map((d) => (
                <tr key={d.date}>
                  <th scope="row">{weekday(d.date)} · {date(d.date)}
                    {d.date === data.today && <> <StatusChip status="info" label={t('ros.my.today')} /></>}
                    {d.date === day && asked === data.employmentId && d.date !== data.today && <> <StatusChip status="info" label={t('ros.my.asked')} /></>}</th>
                  <td>{d.dayType === 'working' ? <bdi>{nameOf(d.shiftName, lang, d.shiftCode ?? t('ros.dayType.working'))}</bdi>
                    : d.dayType === 'none' ? <span className="erp-muted">{t('ros.my.none')}</span> : t(`ros.dayType.${d.dayType}` as MessageKey)}
                  {d.holiday && <> · <bdi>{nameOf(d.holiday, lang, '')}</bdi></>}</td>
                  <td>{hours(d)}{d.breakMinutes ? <span className="erp-muted"> · {t('ros.my.break', { minutes: formatInteger(d.breakMinutes, numbers) })}</span> : null}</td>
                  <td><bdi>{d.place ? nameOf(d.place, lang, '') : ''}</bdi></td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>
        </>)}
      </div>
    </div>
  );
}
