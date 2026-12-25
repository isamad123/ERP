// The manager's day view of the team (slice S1.69a; FR-HRM-WSP-01, -02, -09, -10, -11): who is in, late, absent, on leave or on duty today, from the attendance dashboard's one classification
// (a count equals its list), with a call or message through the device's own facilities (`tel:` and `mailto:` links, never a messaging layer of our own). A contact appears only where the
// server's field security shows it. Times and dates come from the server's answers in the company's time zone.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, Link, ScrollRegion, Skeleton, StatusChip, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { teamApi, type DayStatus, type TeamDayTotals } from '../../api/team';
import { useRefusal } from './me-parts';
import { TEAM_KEY } from './manager-parts';

const PAGE_SIZE = 25;
const TONE: Record<DayStatus, Status> = { present: 'approved', late: 'pending', absent: 'rejected', on_leave: 'on_hold', on_duty: 'on_hold', not_yet_punched: 'pending', not_due: 'inactive', not_scheduled: 'inactive', no_policy: 'inactive' };
const FILTERS: { status: string; count: (t: TeamDayTotals) => number }[] = [
  { status: 'present', count: (t) => t.present }, { status: 'late', count: (t) => t.late }, { status: 'absent', count: (t) => t.absent },
  { status: 'on_leave', count: (t) => t.onLeave }, { status: 'on_duty', count: (t) => t.onDuty }, { status: 'not_yet_punched', count: (t) => t.notYetPunched },
];

/** A number a phone can dial: only digits, a leading plus, and the separators the server already checked. */
const dial = (phone: string) => phone.replace(/[^0-9+]/g, '');

export function TeamToday() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const [status, setStatus] = useState('');
  const [page, setPage] = useState(1);
  const day = useQuery({ queryKey: [...TEAM_KEY, 'today', status, page], queryFn: ({ signal }) => teamApi.today({ ...(status ? { status } : {}), page, pageSize: PAGE_SIZE }, signal), placeholderData: (previous) => previous, refetchInterval: 60_000 });
  const pages = Math.max(1, Math.ceil((day.data?.total ?? 0) / PAGE_SIZE));
  const when = (d: string | null) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  const totals = day.data?.totals;
  return (
    <div className="erp-stack">
      {day.isPending && <Skeleton />}
      {day.isError && <ErrorPanel title={t('mgr.loadError')} message={refusal(day.error)} />}
      {day.data && totals && (
        <>
          <p className="erp-muted" aria-live="polite">{t('mgr.today.asOf', { time: formatDateTime(day.data.asOf, lang, timeZone, numbers), count: totals.headcount, shown: formatInteger(totals.headcount, numbers) })}</p>
          <ul className="erp-row erp-wrap" aria-label={t('mgr.today.filters')}>
            <li><Button variant={status === '' ? 'primary' : 'secondary'} aria-pressed={status === ''} onPress={() => { setStatus(''); setPage(1); }}>{t('mgr.today.all', { shown: formatInteger(totals.headcount, numbers) })}</Button></li>
            {FILTERS.map((f) => (
              <li key={f.status}>
                <Button variant={status === f.status ? 'primary' : 'secondary'} aria-pressed={status === f.status} onPress={() => { setStatus(f.status); setPage(1); }}>
                  {`${t(`mgr.today.status.${f.status}` as MessageKey)} (${formatInteger(f.count(totals), numbers)})`}
                </Button>
              </li>))}
          </ul>
          {(day.data.contractEndsSoon > 0 || day.data.probationEndsSoon > 0) && (
            <p className="erp-muted">{t('mgr.today.ends', { contracts: formatInteger(day.data.contractEndsSoon, numbers), probations: formatInteger(day.data.probationEndsSoon, numbers) })}</p>)}
          {day.data.items.length === 0 && <EmptyState title={t('mgr.today.empty')} level={2}>{t('mgr.today.empty.body')}</EmptyState>}
          {day.data.items.length > 0 && (
            <ScrollRegion className="erp-live-scroll" label={t('mgr.today.title')}>
              <table className="erp-table erp-pos-table">
                <caption className="erp-visually-hidden">{t('mgr.today.title')}</caption>
                <thead><tr><th scope="col">{t('mgr.col.number')}</th><th scope="col">{t('mgr.col.name')}</th><th scope="col">{t('mgr.col.status')}</th><th scope="col">{t('mgr.today.col.in')}</th><th scope="col">{t('mgr.col.ends')}</th><th scope="col">{t('mgr.today.col.contact')}</th></tr></thead>
                <tbody>{day.data.items.map((m) => (
                  <tr key={m.employmentId}>
                    <td><bdi>{m.employeeNo}</bdi></td>
                    <td><bdi>{m.name ?? ''}</bdi></td>
                    <td><StatusChip status={TONE[m.status] ?? 'inactive'} label={t(`mgr.today.status.${m.status}` as MessageKey)} /></td>
                    <td>{m.firstPunch ? formatDateTime(m.firstPunch, lang, timeZone, numbers) : ''}</td>
                    <td>{[m.probationEnd, m.contractEnd].filter(Boolean).map((d) => when(d)).join(' · ')}</td>
                    <td>{m.contact && (
                      <div className="erp-row erp-wrap">
                        {m.contact.phone && <Link href={`tel:${dial(m.contact.phone)}`} aria-label={`${t('mgr.today.call')} ${m.employeeNo}`}>{t('mgr.today.call')}</Link>}
                        {m.contact.email && <Link href={`mailto:${encodeURIComponent(m.contact.email).replace('%40', '@')}`} aria-label={`${t('mgr.today.message')} ${m.employeeNo}`}>{t('mgr.today.message')}</Link>}
                      </div>)}</td>
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>)}
          {pages > 1 && (
            <nav className="erp-row" aria-label={t('mgr.today.title')}>
              <Button variant="quiet" isDisabled={page <= 1} onPress={() => setPage(page - 1)}>{t('mgr.prev')}</Button>
              <span>{t('mgr.page', { page: formatInteger(page, numbers), pages: formatInteger(pages, numbers) })}</span>
              <Button variant="quiet" isDisabled={page >= pages} onPress={() => setPage(page + 1)}>{t('mgr.next')}</Button>
            </nav>)}
        </>)}
    </div>
  );
}
