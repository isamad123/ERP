// "My profile" (slice S1.26a Build items 1 and 2; FR-HRM-SSP-01, FR-HRM-EMP-08): the person's own record as the server gives it (it finds the person from the sign-in, never from the address),
// with a button beside each section that asks for a change. Identifiers show their last digits only; the full number is HR's reveal, which is logged. Salary is not part of this page; the accounts it goes to are (S1.100).
// Loading, empty, error and permission-denied states are shown for the whole page and the change list.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { meApi, type ChangeKind, type ChangeRequest, type Profile } from '../../api/me';
import { useShell } from '../../shell/context';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { ChangeDialog, PROOF_KINDS, type ChangeTarget } from './me-change';
import { HijriChoice } from './me-dates';
import { RecordFiles } from './proof-files-record';
import { MyBankAccounts } from './me-bank';
import { ME_KEY, useEmployment, useRefusal, FunctionGate } from './me-parts';

const TONE: Record<string, Status> = { submitted: 'pending', applied: 'approved', approved: 'approved', rejected: 'rejected', cancelled: 'inactive' };

function MyProfileScreenInner() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const { employmentId, picker, ready } = useEmployment();
  useDocumentTitle(t('me.profile.title'));
  const [target, setTarget] = useState<ChangeTarget | null>(null);
  const profile = useQuery({ queryKey: [...ME_KEY, 'profile', employmentId ?? ''], queryFn: ({ signal }) => meApi.profile(employmentId, signal), enabled: ready && can('hrm.persons.read') });
  const rules = useQuery({ queryKey: [...ME_KEY, 'rules', employmentId ?? ''], queryFn: ({ signal }) => meApi.changeRules(employmentId, signal), enabled: ready && can('hrm.change_requests.read') });
  if (!can('hrm.persons.read')) return <div className="erp-page"><PageHeader title={t('me.profile.title')} /><EmptyState title={t('me.denied')} /></div>;
  const p = profile.data;
  const open = (next: ChangeTarget) => (rules.data?.kinds.find((k) => k.kind === next.kind)?.mode ?? 'not_allowed') !== 'not_allowed' && can('hrm.change_requests.create');
  return (
    <div className="erp-page">
      <PageHeader title={t('me.profile.title')} description={t('me.profile.description')} />
      <HijriChoice />
      <div className="erp-stack">
        {picker}
        {(profile.isPending || !ready) && <Skeleton />}
        {profile.isError && <ErrorPanel title={t('me.loadError')} message={refusal(profile.error)} />}
        {p && rules.data && <Sections profile={p} contactKinds={rules.data.contactKinds} can={open} onChange={setTarget} />}
        {ready && <MyBankAccounts key={employmentId ?? ''} employmentId={employmentId} />}
        {p && <MyChanges employmentId={employmentId} />}
      </div>
      {target && p && rules.data && <ChangeDialog target={target} profile={p} rules={rules.data} employmentId={employmentId} onOpenChange={(o) => { if (!o) setTarget(null); }} />}
    </div>
  );
}

function Sections({ profile: p, contactKinds, can, onChange }: { profile: Profile; contactKinds: string[]; can: (t: ChangeTarget) => boolean; onChange: (t: ChangeTarget) => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const date = (d: string | null) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '—');
  const ask = (kind: ChangeKind, label: string, extra: Partial<ChangeTarget> = {}) =>
    can({ kind }) ? <Button variant="quiet" isDisabled={!writable} onPress={() => onChange({ kind, ...extra })}>{label}</Button> : null;
  const name = [p.person.firstName, p.person.middleName, p.person.lastName].filter(Boolean).join(' ');
  const emergency = p.relations.filter((r) => r.isEmergencyContact);
  const dependents = p.relations.filter((r) => r.isDependent);
  return (
    <>
      <section className="erp-card erp-stack" aria-label={t('me.section.personal')}>
        <h2>{t('me.section.personal')}</h2>
        <dl className="erp-facts">
          <dt>{t('me.field.name')}</dt><dd><bdi>{name}</bdi>{p.person.nameLocal ? <> · <bdi>{p.person.nameLocal}</bdi></> : null}</dd>
          <dt>{t('me.field.employeeNo')}</dt><dd><bdi>{p.employeeNo}</bdi></dd>
          <dt>{t('me.field.joining')}</dt><dd>{date(p.joiningDate)}</dd>
          <dt>{t('me.field.birth')}</dt><dd>{date(p.person.dateOfBirth)}</dd>
          <dt>{t('me.field.maritalStatus')}</dt><dd>{p.person.maritalStatus ? t(`me.marital.${p.person.maritalStatus}` as MessageKey) : '—'}</dd>
        </dl>
        {ask('marital_status', t('me.change.marital'))}
      </section>
      <section className="erp-card erp-stack" aria-label={t('me.section.contacts')}>
        <h2>{t('me.section.contacts')}</h2>
        {p.contacts.length === 0 && <span className="erp-muted">{t('me.none')}</span>}
        <ul className="erp-list">{p.contacts.map((c) => (
          <li key={c.id} className="erp-row erp-wrap">
            <span>{t(`me.contact.${c.kind}` as MessageKey)}: <bdi>{c.value}</bdi>{c.isPrimary ? <> · {t('me.primary')}</> : null}</span>
            {contactKinds.includes(c.kind) && ask('contact', t('me.change.edit'), { contact: c })}
          </li>))}</ul>
        {ask('contact', t('me.change.addContact'))}
      </section>
      <section className="erp-card erp-stack" aria-label={t('me.section.addresses')}>
        <h2>{t('me.section.addresses')}</h2>
        {p.addresses.length === 0 && <span className="erp-muted">{t('me.none')}</span>}
        <ul className="erp-list">{p.addresses.map((a) => (
          <li key={a.id}>{t(`me.address.${a.kind}` as MessageKey)}: <bdi>{Object.values(a.address).join(', ')}</bdi> · {t('me.since', { date: date(a.validFrom) })}</li>))}</ul>
        {ask('address', t('me.change.newAddress'))}
      </section>
      <section className="erp-card erp-stack" aria-label={t('me.section.emergency')}>
        <h2>{t('me.section.emergency')}</h2>
        {emergency.length === 0 && <span className="erp-muted">{t('me.none')}</span>}
        <ul className="erp-list">{emergency.map((r) => (
          <li key={r.id} className="erp-row erp-wrap"><span><bdi>{r.fullName}</bdi> ({r.relation}){r.phone ? <> · <bdi>{r.phone}</bdi></> : null}</span>{ask('emergency_contact', t('me.change.edit'), { relation: r })}</li>))}</ul>
        {ask('emergency_contact', t('me.change.addEmergency'))}
      </section>
      <section className="erp-card erp-stack" aria-label={t('me.section.dependents')}>
        <h2>{t('me.section.dependents')}</h2>
        {dependents.length === 0 && <span className="erp-muted">{t('me.none')}</span>}
        <ul className="erp-list">{dependents.map((r) => (<li key={r.id}><bdi>{r.fullName}</bdi> ({r.relation})</li>))}</ul>
        {ask('dependent', t('me.change.addDependent'))}
      </section>
      <section className="erp-card erp-stack" aria-label={t('me.section.identifiers')}>
        <h2>{t('me.section.identifiers')}</h2>
        {p.identifiers.length === 0 && <span className="erp-muted">{t('me.none')}</span>}
        <ul className="erp-list">{p.identifiers.map((i) => (<li key={i.id}><bdi>{i.kind.toUpperCase()}</bdi>: <bdi dir="ltr">{'•••• ' + (i.last4 ?? '')}</bdi>{i.expiryDate ? <> · {t('me.expires', { date: date(i.expiryDate) })}</> : null}</li>))}</ul>
        <span className="erp-help">{t('me.identifiers.help')}</span>
      </section>
    </>
  );
}

/** The person's change requests with their state; a waiting or returned one can be withdrawn (the kernel does it and cancels the request). */
export function MyChanges({ employmentId }: { employmentId: string | undefined }) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const list = useQuery({ queryKey: [...ME_KEY, 'changes', employmentId ?? ''], queryFn: ({ signal }) => meApi.changes(employmentId, signal) });
  const [resending, setResending] = useState<ChangeRequest | null>(null);
  const rules = useQuery({ queryKey: [...ME_KEY, 'rules', employmentId ?? ''], queryFn: ({ signal }) => meApi.changeRules(employmentId, signal), enabled: resending !== null });
  const withdraw = useMutation({
    mutationFn: (r: ChangeRequest) => meApi.withdraw(r.instanceId as string, t('me.withdraw.reason')),
    onSuccess: async () => { toast.success(t('me.withdrawn')); await queryClient.invalidateQueries({ queryKey: ME_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <section className="erp-card erp-stack" aria-label={t('me.changes.title')}>
      <h2>{t('me.changes.title')}</h2>
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('me.loadError')} message={refusal(list.error)} />}
      {list.data && list.data.length === 0 && <EmptyState title={t('me.changes.empty')} level={2}>{t('me.changes.empty.body')}</EmptyState>}
      <ul className="erp-list">{(list.data ?? []).map((r) => (
        <li key={r.id} className="erp-stack">
          <div className="erp-row erp-wrap">
            <strong>{t(`me.kind.${r.kind}` as MessageKey)}</strong>
            <StatusChip status={TONE[r.status] ?? 'inactive'} label={t(`me.cstatus.${r.status}` as MessageKey)} />
            <span className="erp-muted">{formatDate(r.createdAt, lang, timeZone, numbers)}</span>
          </div>
          <span><bdi>{r.summary}</bdi></span>
          {r.returned && r.returnReason && <span role="note">{t('me.returned', { reason: r.returnReason })}</span>}
          {PROOF_KINDS.includes(r.kind) && <RecordFiles owner={PROOF_OWNER.change} ownerId={r.id} canAdd={r.status === 'submitted'} name={t(`me.kind.${r.kind}` as MessageKey)} />}
          <div className="erp-row erp-wrap">
            {r.canResend && r.kind !== 'photo' && <Button variant="secondary" isDisabled={!writable} onPress={() => setResending(r)}>{t('me.resend')}</Button>}
            {r.status === 'submitted' && r.instanceId && <Button variant="quiet" isDisabled={!writable || withdraw.isPending} onPress={() => withdraw.mutate(r)}>{t('me.withdraw')}</Button>}
          </div>
        </li>))}</ul>
      {resending && resending.kind !== 'photo' && rules.data && (
        <ChangeDialog target={{ kind: resending.kind, resend: { id: resending.id, rowVersion: resending.rowVersion, proposed: resending.proposed } }} rules={rules.data} employmentId={employmentId}
          onOpenChange={(o) => { if (!o) setResending(null); }} />
      )}
    </section>
  );
}

/** The screen, behind client availability (slice S1.26b, SSP-10): a customer can switch the function off for the web. */
export default function MyProfileScreen() {
  const { t } = useText();
  return <FunctionGate code="profile" title={t('me.profile.title')} off={t('me.off')}><MyProfileScreenInner /></FunctionGate>;
}
