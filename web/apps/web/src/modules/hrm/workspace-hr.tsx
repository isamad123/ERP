// What the HR workspace adds to its queue (slice S1.69b; FR-HRM-WSP-18, -21, -22): the workforce tiles (each count is the length of the list behind it, for the people in the person's data scope), the
// approvals that are past their time limit or were escalated (the same counts as the approvals inbox), and the device support view, which shows whether an employee has a registered phone, its
// app version and the last sync, and never a location. Revoking a phone needs the device-management permission and is the same decision as on the user's record.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Link, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { decisionsFor, phones, type DeviceLine } from '../../api/phones';
import { teamApi } from '../../api/team';
import { workflow } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { useRefusal } from './me-parts';
import './workspace-messages';

/** The tiles: a tile the person has no right to is not drawn. */
export function WorkforceTiles() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const tiles = useQuery({ queryKey: ['hrm', 'workspace', 'workforce'], queryFn: ({ signal }) => teamApi.workforce(signal), refetchInterval: 60_000 });
  const n = (v: number) => formatInteger(v, numbers);
  if (tiles.isPending) return <Skeleton />;
  if (tiles.isError) return <ErrorPanel title={t('ws.tiles.error')} message={refusal(tiles.error)} />;
  const d = tiles.data;
  const cards: { key: string; title: string; value: string; link: string; note?: string }[] = [];
  if (d.headcount) cards.push({ key: 'headcount', title: t('ws.tile.headcount'), value: n(d.headcount.total), link: d.headcount.link });
  if (d.attendance) cards.push({ key: 'attendance', title: t('ws.tile.attendance'), value: n(d.attendance.present), link: d.attendance.link, note: t('ws.tile.attendance.note', { late: n(d.attendance.late), absent: n(d.attendance.absent), leave: n(d.attendance.onLeave) }) });
  if (d.leave) cards.push({ key: 'leave', title: t('ws.tile.leave'), value: n(d.leave.waiting), link: d.leave.link });
  if (d.exceptions) cards.push({ key: 'exceptions', title: t('ws.tile.exceptions'), value: n(d.exceptions.open), link: d.exceptions.link });
  if (d.requests) cards.push({ key: 'requests', title: t('ws.tile.requests'), value: n(d.requests.service + d.requests.change), link: '#queue', note: t('ws.tile.requests.note', { service: n(d.requests.service), change: n(d.requests.change) }) });
  if (cards.length === 0) return null;
  return (
    <section aria-label={t('ws.tiles')} className="erp-stack">
      <ul className="erp-row erp-wrap">
        {cards.map((c) => (
          <li key={c.key} className="erp-card erp-stack">
            <span className="erp-muted">{c.title}</span>
            <strong><Link href={c.link} aria-label={`${c.value} ${c.title}`}>{c.value}</Link></strong>
            {c.note && <span className="erp-muted">{c.note}</span>}
          </li>))}
      </ul>
    </section>
  );
}

/** Approvals past their time limit or escalated to the person: the badge of the approvals inbox, with a link to it (WSP-21). */
export function ApprovalAlerts() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const { can } = useShell();
  const summary = useQuery({ queryKey: ['wf', 'summary'], queryFn: workflow.summary, enabled: can('wf.workflow_tasks.read'), refetchInterval: 60_000 });
  const late = summary.data?.overdue ?? 0;
  const escalated = summary.data?.escalated ?? 0;
  if (late + escalated === 0) return null;
  return (
    <Banner tone="warning" title={t('ws.alert.title', { count: late + escalated, shown: formatInteger(late + escalated, numbers) })}>
      {t('ws.alert.body', { late: formatInteger(late, numbers), escalated: formatInteger(escalated, numbers) })} <Link href="/approvals">{t('ws.alert.open')}</Link>
    </Banner>
  );
}

/** Whether an employee has a registered phone, the app version and the last sync. No location is part of it. */
export function DeviceSupport() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [number, setNumber] = useState('');
  const [asked, setAsked] = useState('');
  const found = useQuery({
    queryKey: ['hrm', 'workspace', 'devices', asked],
    enabled: asked !== '',
    retry: false,
    queryFn: async ({ signal }) => {
      const page = await employeesApi.list({ employeeNo: asked, limit: 1 }, signal);
      const row = page.items[0];
      if (!row) return { employeeNo: asked, hasUser: false as const, devices: [] as DeviceLine[], found: false as const };
      const employment = await employeesApi.employment(row.id);
      if (!employment.userRef) return { employeeNo: row.employeeNo, hasUser: false as const, devices: [] as DeviceLine[], found: true as const };
      return { employeeNo: row.employeeNo, hasUser: true as const, devices: (await phones.ofUser(employment.userRef)).items, found: true as const };
    },
  });
  const revoke = useMutation({
    mutationFn: (d: DeviceLine) => phones.decide(d.id, 'revoke', t('ws.device.revoke.reason')),
    onSuccess: async () => { toast.success(t('ws.device.revoked')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'workspace', 'devices'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('iam.devices.read')) return null;
  return (
    <section aria-label={t('ws.device.title')} className="erp-stack">
      <h3>{t('ws.device.title')}</h3>
      <p className="erp-muted">{t('ws.device.help')}</p>
      <form className="erp-row erp-wrap" onSubmit={(e) => { e.preventDefault(); setAsked(number.trim()); }}>
        <TextField label={t('ws.device.number')} value={number} onChange={setNumber} maxLength={50} />
        <Button type="submit" variant="secondary" isDisabled={number.trim() === ''}>{t('ws.device.look')}</Button>
      </form>
      {found.isFetching && <Skeleton />}
      {found.isError && <ErrorPanel title={t('ws.device.error')} message={refusal(found.error)} />}
      {found.data && !found.data.found && <EmptyState title={t('ws.device.unknown')} level={2}>{null}</EmptyState>}
      {found.data?.found && !found.data.hasUser && <EmptyState title={t('ws.device.nouser')} level={2}>{null}</EmptyState>}
      {found.data?.found && found.data.hasUser && found.data.devices.length === 0 && <EmptyState title={t('ws.device.none', { number: found.data.employeeNo })} level={2}>{null}</EmptyState>}
      {found.data && found.data.devices.length > 0 && (
        <ul className="erp-list">{found.data.devices.map((d) => (
          <li key={d.id} className="erp-row erp-wrap">
            <strong>{[d.platform, d.model].filter(Boolean).join(' ')}</strong>
            <StatusChip status={d.trustState === 'trusted' ? 'approved' : d.trustState === 'pending' ? 'pending' : 'rejected'} label={t(`ws.device.state.${d.trustState}` as MessageKey)} />
            <span>{t('ws.device.version', { version: d.appVersion })}</span>
            <span className="erp-muted">{d.lastSyncAt ? t('ws.device.sync', { time: formatDateTime(d.lastSyncAt, lang, timeZone, numbers) }) : t('ws.device.nosync')}</span>
            {can('iam.devices.manage') && decisionsFor(d.trustState).includes('revoke') && (
              <Button variant="quiet" isDisabled={!writable} isPending={revoke.isPending && revoke.variables?.id === d.id} onPress={() => revoke.mutate(d)}>{t('ws.device.revoke')}</Button>)}
          </li>))}</ul>)}
    </section>
  );
}
