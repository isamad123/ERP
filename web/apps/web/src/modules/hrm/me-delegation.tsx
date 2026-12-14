// "Out of office" (slice S1.26a Build item 4; FR-HRM-SSP-07, FR-HRM-ROL-05, FR-XM-32): a person hands their approvals to a colleague for dates they choose. The kernel's delegation service decides
// everything: the delegate acts with the delegator's approval rights only, only inside the days (whole days in the company's time zone), never for the delegator's own requests, and every
// change is audited and shown on the history link. This page lists what I handed on and what was handed to me, creates a delegation and revokes one that has not ended.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, Skeleton, StatusChip, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { meApi, type Delegation } from '../../api/me';
import { users } from '../../api/users';
import { systemClock } from '../../session/clock';
import { companyName, useShell } from '../../shell/context';
import { PersonPicker } from '../admin/users-parts';
import { ME_KEY, useRefusal, FunctionGate } from './me-parts';

const KEY = [...ME_KEY, 'delegations'] as const;

function PageTitle({ text }: { text: string }) {
  useDocumentTitle(text);
  return null;
}

/** The delegation lists and dialogs; embedded in the manager's workspace (slice S1.69a) it has no page header or page title of its own. */
function MyDelegationScreenInner({ embedded = false }: { embedded?: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const [creating, setCreating] = useState(false);
  const [revoking, setRevoking] = useState<Delegation | null>(null);
  const refusal = useRefusal();
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => meApi.delegations(signal), enabled: can('iam.delegations.read'), refetchOnMount: 'always' });
  const people = useQuery({ queryKey: [...KEY, 'names'], queryFn: ({ signal }) => users.people('', signal), enabled: can('iam.delegations.create'), staleTime: 60_000 });
  const names = useMemo(() => new Map((people.data ?? []).map((p) => [p.id, p.displayName])), [people.data]);
  if (!can('iam.delegations.read')) return embedded ? <EmptyState title={t('me.denied')} /> : <div className="erp-page"><PageHeader title={t('me.delegation.title')} /><EmptyState title={t('me.denied')} /></div>;
  const who = (id: string) => names.get(id) ?? t('me.delegation.someone');
  const newButton = can('iam.delegations.create') ? <Button variant="primary" isDisabled={!writable} onPress={() => setCreating(true)}>{t('me.delegation.new')}</Button> : undefined;
  return (
    <div className={embedded ? 'erp-stack' : 'erp-page'}>
      {embedded ? <div className="erp-row erp-wrap"><p className="erp-muted">{t('me.delegation.description')}</p>{newButton}</div> : <><PageTitle text={t('me.delegation.title')} /><PageHeader title={t('me.delegation.title')} description={t('me.delegation.description')} actions={newButton} /></>}
      <div className="erp-stack">
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('me.loadError')} message={refusal(list.error)} />}
        {list.data && <>
          <Group title={t('me.delegation.given')} empty={t('me.delegation.given.empty')} rows={list.data.given} person={(r) => who(r.toUserId)} onRevoke={can('iam.delegations.update') && writable ? setRevoking : undefined} />
          <Group title={t('me.delegation.received')} empty={t('me.delegation.received.empty')} rows={list.data.received} person={(r) => who(r.fromUserId)} />
        </>}
      </div>
      {creating && <CreateDialog onOpenChange={(o) => { if (!o) setCreating(false); }} />}
      {revoking && <RevokeDialog row={revoking} person={who(revoking.toUserId)} onOpenChange={(o) => { if (!o) setRevoking(null); }} />}
    </div>
  );
}

function Group({ title, empty, rows, person, onRevoke }: { title: string; empty: string; rows: Delegation[]; person: (r: Delegation) => string; onRevoke?: ((r: Delegation) => void) | undefined }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const day = (d: string) => formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers);
  return (
    <section className="erp-card erp-stack" aria-label={title}>
      <h2>{title}</h2>
      {rows.length === 0 && <span className="erp-muted">{empty}</span>}
      <ul className="erp-list">{rows.map((r) => {
        const state = r.status === 'revoked' ? 'revoked' : r.inForce ? 'active' : new Date(r.validTo).getTime() < systemClock.now() ? 'ended' : 'planned';
        return (
          <li key={r.id} className="erp-stack">
            <div className="erp-row erp-wrap">
              <strong><bdi>{person(r)}</bdi></strong>
              <span>{t('me.delegation.dates', { from: day(r.from), to: day(r.to) })}</span>
              <StatusChip status={state === 'active' ? 'active' : state === 'planned' ? 'pending' : state === 'revoked' ? 'blocked' : 'inactive'} label={t(`me.delegation.state.${state}` as 'me.delegation.state.active')} />
            </div>
            <span className="erp-muted">{r.companyIds.length > 0 ? t('me.delegation.scope.some') : t('me.delegation.scope.all')}{r.reason ? <> · <bdi>{r.reason}</bdi></> : null}</span>
            <div className="erp-row erp-wrap">
              {onRevoke && r.status !== 'revoked' && state !== 'ended' && <Button variant="quiet" onPress={() => onRevoke(r)}>{t('me.delegation.revoke')}</Button>}
              {can('aud.changes.view') && <Link href={`/admin/audit?entityType=iam.delegations&entityId=${r.id}`}>{t('me.delegation.history')}</Link>}
            </div>
          </li>);
      })}</ul>
    </section>
  );
}

function CreateDialog({ onOpenChange }: { onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [to, setTo] = useState<Option | null>(null);
  const [first, setFirst] = useState<CalendarDate | null>(null);
  const [last, setLast] = useState<CalendarDate | null>(null);
  const [reason, setReason] = useState('');
  const [companies, setCompanies] = useState<Set<string>>(new Set());
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const create = useMutation({
    mutationFn: () => {
      if (!to || !first || !last) throw new Error('incomplete');
      return meApi.delegate({ toUserId: to.id, from: first.toString(), to: last.toString(), ...(reason.trim() ? { reason: reason.trim() } : {}), ...(companies.size > 0 ? { companyIds: [...companies] } : {}) });
    },
    onSuccess: async () => { toast.success(t('me.delegation.created')); await queryClient.invalidateQueries({ queryKey: KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const toggle = (id: string, on: boolean) => setCompanies((s) => { const next = new Set(s); if (on) next.add(id); else next.delete(id); return next; });
  const general = problem ? (problem.fieldErrors && Object.keys(problem.fieldErrors).length ? null : refusal(problem)) : null;
  return (
    <Dialog title={t('me.delegation.new')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('me.dialog.cancel')}</Button>
        <Button variant="primary" isPending={create.isPending} isDisabled={!to || !first || !last} onPress={() => create.mutate()}>{t('me.delegation.create')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {problem && Object.values(problem.fieldErrors).flat().length > 0 && <Banner tone="danger" title={server(Object.values(problem.fieldErrors).flat()[0] as string) ?? t('me.error.generic')}>{null}</Banner>}
      <Banner tone="info" title={t('me.delegation.help')}>{null}</Banner>
      <PersonPicker label={t('me.delegation.person')} value={to} onChange={setTo} isRequired />
      <DateField label={t('me.delegation.first')} isRequired value={first} onChange={(v) => setFirst(v ? parseDate(v.toString()) : null)} />
      <DateField label={t('me.delegation.last')} isRequired value={last} onChange={(v) => setLast(v ? parseDate(v.toString()) : null)} />
      {me.companies.length > 1 && (
        <fieldset className="erp-fieldset">
          <legend>{t('me.delegation.scope')}</legend>
          {me.companies.map((c) => <CheckboxField key={c.id} label={companyName(c, locale)} isSelected={companies.has(c.id)} onChange={(on) => toggle(c.id, on)} />)}
          <span className="erp-help">{t('me.delegation.scope.help')}</span>
        </fieldset>
      )}
      <TextField label={t('me.delegation.reason')} value={reason} onChange={setReason} maxLength={300} />
    </Dialog>
  );
}

function RevokeDialog({ row, person, onOpenChange }: { row: Delegation; person: string; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const revoke = useMutation({
    mutationFn: () => meApi.revoke(row.id, reason.trim()),
    onSuccess: async () => { toast.success(t('me.delegation.revoked')); await queryClient.invalidateQueries({ queryKey: KEY }); onOpenChange(false); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <Dialog title={t('me.delegation.revoke')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('me.dialog.cancel')}</Button>
        <Button variant="primary" isPending={revoke.isPending} isDisabled={reason.trim() === ''} onPress={() => revoke.mutate()}>{t('me.delegation.revoke')}</Button>
      </>)}>
      <span>{t('me.delegation.revoke.effect', { person })}</span>
      <TextField label={t('me.delegation.reason')} isRequired value={reason} onChange={setReason} maxLength={300} />
    </Dialog>
  );
}

/** The same lists and dialogs inside another page (the manager's workspace tab), behind the same client availability. */
export function DelegationPanel() {
  const { t } = useText();
  return <FunctionGate code="delegation" title={t('me.delegation.title')} off={t('me.off')}><MyDelegationScreenInner embedded /></FunctionGate>;
}

/** The screen, behind client availability (slice S1.26b, SSP-10): a customer can switch the function off for the web. */
export default function MyDelegationScreen() {
  const { t } = useText();
  return <FunctionGate code="delegation" title={t('me.delegation.title')} off={t('me.off')}><MyDelegationScreenInner /></FunctionGate>;
}
