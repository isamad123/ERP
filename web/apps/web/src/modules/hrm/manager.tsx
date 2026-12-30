// The manager portal (slice S1.26b Build item 6; FR-HRM-SSP-02, GHR-09): the people the caller manages (the server limits every answer to the data scope of their role), the team calendar of what
// exists (holidays, approved leave, ends of contracts and probations), and the requests made for team members. The approvals inbox is its own screen (/approvals). Dates come from the server's
// answers (the company's date), never from the browser's clock.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { parseDate } from '@internationalized/date';
import { Button, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, StatusChip, Tabs, TextField, type Status } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { teamApi, type CalendarEvent, type TeamMember } from '../../api/team';
import { useShell } from '../../shell/context';
import { FunctionGate, useRefusal } from './me-parts';
import { AskChange, AskService, TEAM_KEY } from './manager-parts';
import { TeamToday } from './manager-today';
import { Birthdays } from './employee-birthdays';
import { DelegationPanel } from './me-delegation';
import './manager-messages';
import './live.css';

const PAGE_SIZE = 25;
const TONE: Record<string, Status> = { submitted: 'pending', applied: 'approved', approved: 'approved', rejected: 'rejected', cancelled: 'inactive', in_progress: 'on_hold', fulfilled: 'approved' };

function Members() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [ask, setAsk] = useState<{ kind: 'change' | 'service'; member: TeamMember } | null>(null);
  const list = useQuery({ queryKey: [...TEAM_KEY, 'members', search, page], queryFn: ({ signal }) => teamApi.members({ search, page, pageSize: PAGE_SIZE }, signal), placeholderData: (previous) => previous });
  const pages = Math.max(1, Math.ceil((list.data?.total ?? 0) / PAGE_SIZE));
  const when = (d: string | null) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  return (
    <div className="erp-stack">
      <TextField label={t('mgr.search')} value={search} onChange={(v) => { setSearch(v); setPage(1); }} maxLength={100} />
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('mgr.loadError')} message={refusal(list.error)} />}
      {list.data && list.data.items.length === 0 && <EmptyState title={t('mgr.empty')} level={2}>{t('mgr.empty.body')}</EmptyState>}
      {list.data && list.data.items.length > 0 && (
        <ScrollRegion className="erp-live-scroll" label={t('mgr.tab.team')}>
          <table className="erp-table erp-pos-table">
            <caption className="erp-visually-hidden">{t('mgr.tab.team')}</caption>
            <thead><tr><th scope="col">{t('mgr.col.number')}</th><th scope="col">{t('mgr.col.name')}</th><th scope="col">{t('mgr.col.status')}</th><th scope="col">{t('mgr.col.ends')}</th><th scope="col">{t('mgr.col.actions')}</th></tr></thead>
            <tbody>{list.data.items.map((m) => (
              <tr key={m.employmentId}>
                <td><bdi>{m.employeeNo}</bdi></td>
                <td><bdi>{(lang === 'ur' && m.nameLocal) || m.name || ''}</bdi></td>
                <td>{t(`mgr.status.${m.status}` as MessageKey)}</td>
                <td>{[m.probationEnd, m.expectedEndDate].filter(Boolean).map((d) => when(d)).join(' · ')}</td>
                <td>{can('hrm.team.request') && (<div className="erp-row erp-wrap">
                  <Button variant="quiet" isDisabled={!writable} onPress={() => setAsk({ kind: 'change', member: m })}>{t('mgr.ask.change')}</Button>
                  <Button variant="quiet" isDisabled={!writable} onPress={() => setAsk({ kind: 'service', member: m })}>{t('mgr.ask.service')}</Button>
                </div>)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {list.data && pages > 1 && (
        <nav className="erp-row" aria-label={t('mgr.tab.team')}>
          <Button variant="quiet" isDisabled={page <= 1} onPress={() => setPage(page - 1)}>{t('mgr.prev')}</Button>
          <span>{t('mgr.page', { page: formatInteger(page, numbers), pages: formatInteger(pages, numbers) })}</span>
          <Button variant="quiet" isDisabled={page >= pages} onPress={() => setPage(page + 1)}>{t('mgr.next')}</Button>
        </nav>)}
      {ask?.kind === 'change' && <AskChange member={ask.member} onClose={() => setAsk(null)} />}
      {ask?.kind === 'service' && <AskService member={ask.member} onClose={() => setAsk(null)} />}
    </div>
  );
}

function Calendar() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const [range, setRange] = useState<{ from?: string; to?: string }>({});
  const [draft, setDraft] = useState<{ from: string; to: string }>({ from: '', to: '' });
  const cal = useQuery({ queryKey: [...TEAM_KEY, 'calendar', range.from ?? '', range.to ?? ''], queryFn: ({ signal }) => teamApi.calendar(range, signal) });
  const byDate = new Map<string, CalendarEvent[]>();
  for (const e of cal.data?.events ?? []) byDate.set(e.date, [...(byDate.get(e.date) ?? []), e]);
  const dates = [...byDate.keys()].sort();
  const name = (e: CalendarEvent) => (e.kind === 'holiday' ? (e.holidayName?.[lang] ?? e.holidayName?.en ?? '') : e.name || e.employeeNo || '');
  return (
    <div className="erp-stack">
      <form className="erp-row erp-wrap" onSubmit={(ev) => { ev.preventDefault(); setRange({ ...(draft.from ? { from: draft.from } : {}), ...(draft.to ? { to: draft.to } : {}) }); }}>
        <DateField label={t('mgr.cal.from')} value={draft.from ? parseDate(draft.from) : null} onChange={(d) => setDraft({ ...draft, from: d ? d.toString() : '' })} />
        <DateField label={t('mgr.cal.to')} value={draft.to ? parseDate(draft.to) : null} onChange={(d) => setDraft({ ...draft, to: d ? d.toString() : '' })} />
        <Button type="submit" variant="secondary">{t('mgr.cal.show')}</Button>
      </form>
      {cal.isPending && <Skeleton />}
      {cal.isError && <ErrorPanel title={t('mgr.loadError')} message={refusal(cal.error)} />}
      {cal.data && <p className="erp-muted">{t('mgr.cal.people', { count: formatInteger(cal.data.people, numbers) })}</p>}
      {cal.data && dates.length === 0 && <EmptyState title={t('mgr.cal.empty')} level={2}>{t('mgr.cal.empty.body')}</EmptyState>}
      {dates.map((d) => (
        <section key={d} className="erp-card erp-stack" aria-label={formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}>
          <h3>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</h3>
          <ul className="erp-list">{(byDate.get(d) ?? []).map((e, i) => (
            <li key={`${e.kind}-${e.employmentId ?? ''}-${i}`} className="erp-row erp-wrap">
              <strong>{t(`mgr.cal.${e.kind}` as MessageKey)}</strong>
              <bdi>{name(e)}</bdi>
              {e.tentative && <span className="erp-muted">{t('mgr.cal.tentative')}</span>}
            </li>))}</ul>
        </section>))}
    </div>
  );
}

function Requests() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const list = useQuery({ queryKey: [...TEAM_KEY, 'requests'], queryFn: ({ signal }) => teamApi.requests(signal) });
  return (
    <div className="erp-stack">
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('mgr.loadError')} message={refusal(list.error)} />}
      {list.data && list.data.length === 0 && <EmptyState title={t('mgr.req.empty')} level={2}>{t('mgr.req.empty.body')}</EmptyState>}
      <ul className="erp-list">{(list.data ?? []).map((r) => (
        <li key={r.id} className="erp-row erp-wrap">
          <strong><bdi>{r.requestNo ?? r.employeeNo}</bdi></strong>
          <span>{t(r.type === 'change' ? 'mgr.req.change' : 'mgr.req.service')}</span>
          <bdi>{r.employeeNo}</bdi>
          <StatusChip status={TONE[r.status] ?? 'inactive'} label={t(`mgr.req.status.${r.status}` as MessageKey)} />
          <span className="erp-muted">{formatDate(r.createdAt, lang, timeZone, numbers)}</span>
          {r.actedBy && <span className="erp-muted">{t('mgr.req.onBehalf')}</span>}
        </li>))}</ul>
    </div>
  );
}

function ManagerInner() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('mgr.title'));
  if (!can('hrm.team.read')) return <div className="erp-page"><PageHeader title={t('mgr.title')} /><EmptyState title={t('mgr.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('mgr.title')} description={t('mgr.description')} />
      <Birthdays />
      <Tabs label={t('mgr.title')} tabs={[
        { id: 'today', title: t('mgr.tab.today'), content: <TeamToday /> },
        { id: 'team', title: t('mgr.tab.team'), content: <Members /> },
        { id: 'calendar', title: t('mgr.tab.calendar'), content: <Calendar /> },
        { id: 'requests', title: t('mgr.tab.requests'), content: <Requests /> },
        ...(can('iam.delegations.read') ? [{ id: 'delegation', title: t('mgr.tab.delegation'), content: <DelegationPanel /> }] : []),
      ]} />
    </div>
  );
}

export default function ManagerScreen() {
  const { t } = useText();
  return <FunctionGate code="team" title={t('mgr.title')} off={t('mgr.off')}><ManagerInner /></FunctionGate>;
}
