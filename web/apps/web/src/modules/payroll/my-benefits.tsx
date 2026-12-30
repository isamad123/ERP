// My benefits (slice S1.44a Build item 3; FR-HRM-CMP-05, GHR-06, FR-XM-32): the signed-in person's own enrolments with the people they cover, their claims, and a claim they can submit.
// Only their own records are ever asked for; the server decides everything else (nobody sees another person's claims; nobody decides their own).
// G8 (CR-236): who was treated, the receipts of a claim (added while sending and as long as it waits), what is left of the yearly limit, the decision with its reason and how it is paid.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText } from '@erp/i18n';
import { ApiProblem, lost } from '../../api/client';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { benefitsApi, type Claim, type Enrollment } from '../../api/benefits';
import { useShell } from '../../shell/context';
import { StaleNote, useChange } from '../../app/answer';
import { ProofPicker, proofKey, UploadProgress, useProofUploads } from '../hrm/proof-files';
import { ClaimFacts, claimState, LimitNote } from './benefits-claims';
import { planName, useRefusal, useShown } from './benefits-common';
import { decimalText } from './salary-model';
import './runs.css';

const KEY = ['hrm', 'my-benefits'];

export default function MyBenefitsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  useDocumentTitle(t('ben.my.title'));
  const [claiming, setClaiming] = useState(false);
  const [opened, setOpened] = useState<string | null>(null);
  const mine = useQuery({ queryKey: KEY, queryFn: ({ signal }) => benefitsApi.mine(signal) });
  if (mine.isPending) return <div className="erp-page"><PageHeader title={t('ben.my.title')} /><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ben.loading')}</span></div>;
  if (mine.data === undefined || lost(mine)) {
    const denied = mine.error instanceof ApiProblem && mine.error.status === 403;
    return <div className="erp-page"><PageHeader title={t('ben.my.title')} /><ErrorPanel message={denied ? t('ben.denied') : t('ben.error')} reference={mine.error instanceof ApiProblem ? mine.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void mine.refetch(); }}>{t('ben.retry')}</Button>} /></div>;
  }
  const { enrollments, claims } = mine.data;
  const inForce = enrollments.filter((e) => e.validTo === null);
  const open = claims.find((c) => c.id === opened);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('ben.my.title')} description={t('ben.my.description')} />
      <StaleNote query={mine} />
      {enrollments.length === 0 ? <EmptyState title={t('ben.my.empty')} /> : (
        <ScrollRegion label={t('ben.enrol.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ben.enrol.table')}</caption>
            <thead><tr><th scope="col">{t('ben.col.plan')}</th><th scope="col">{t('ben.col.from')}</th><th scope="col">{t('ben.col.to')}</th><th scope="col">{t('ben.col.level')}</th><th scope="col">{t('ben.col.dependants')}</th><th scope="col">{t('ben.col.premium')}</th><th scope="col">{t('ben.col.left')}</th></tr></thead>
            <tbody>
              {enrollments.map((e) => (
                <tr key={e.id}>
                  <th scope="row">{planName(e.planName, e.planCode, shown.lang)}</th>
                  <td>{shown.day(e.validFrom)}</td><td>{shown.day(e.validTo)}</td><td>{e.coverageLevel ?? ''}</td>
                  <td>{e.covered.map((d) => d.name ?? d.relation ?? '').filter(Boolean).join(', ') || e.covered.length}</td>
                  <td>{e.employeePremium === undefined ? t('ben.hidden') : shown.money(e.employeePremium, e.currencyCode)}</td>
                  <td>{e.limit ? shown.money(e.limit.left, e.currencyCode) : ''}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {writable && can('hrm.benefit_claims.create') && inForce.length > 0 && <div><Button variant="primary" onPress={() => setClaiming(true)}>{t('ben.my.claim')}</Button></div>}
      {claiming && <SubmitClaim enrollments={inForce} onClose={() => setClaiming(false)} />}
      {open && <MyClaim c={open} onClose={() => setOpened(null)} />}
      {claims.length === 0 ? null : (
        <ScrollRegion label={t('ben.claims.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('ben.claims.table')}</caption>
            <thead><tr><th scope="col">{t('ben.col.no')}</th><th scope="col">{t('ben.col.plan')}</th><th scope="col">{t('ben.col.date')}</th><th scope="col">{t('ben.col.patient')}</th><th scope="col">{t('ben.col.claimed')}</th><th scope="col">{t('ben.col.approved')}</th><th scope="col">{t('ben.col.claimStatus')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th></tr></thead>
            <tbody>
              {claims.map((c) => (
                <tr key={c.id}>
                  <th scope="row"><bdi>{c.claimNo ?? ''}</bdi></th>
                  <td>{planName(c.planName, c.planCode, shown.lang)}</td>
                  <td>{shown.day(c.claimDate)}</td>
                  <td>{c.patientRelationId ? (c.patient ?? '') : t('ben.claim.self')}</td>
                  <td>{c.amountClaimed === undefined ? t('ben.hidden') : shown.money(c.amountClaimed, c.currencyCode)}</td>
                  <td>{c.amountApproved === undefined ? t('ben.hidden') : shown.money(c.amountApproved, c.currencyCode)}</td>
                  <td>{t(claimState(c))}</td>
                  <td><Button variant="secondary" aria-label={t('ben.claim.openOf', { who: c.claimNo ?? '' })} onPress={() => setOpened(c.id)}>{t('ben.claim.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}

/** One of the person's own claims: while it waits, receipts can still be added or deleted. */
function MyClaim({ c, onClose }: { c: Claim; onClose: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const queryClient = useQueryClient();
  const uploads = useProofUploads(PROOF_OWNER.benefitClaim);
  const [busy, setBusy] = useState(false);
  const canChange = writable && c.status === 'submitted' && can('hrm.benefit_claims.create');
  const send = async (again: boolean) => {
    setBusy(true);
    try { if (await (again ? uploads.retry() : uploads.start(c.id))) uploads.clear(); } finally {
      setBusy(false);
      await queryClient.invalidateQueries({ queryKey: proofKey(PROOF_OWNER.benefitClaim, c.id) });
    }
  };
  return (
    <Dialog title={t('ben.claim.of', { who: c.claimNo ?? '' })} drawer isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => <Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.close')}</Button>}>
      <div className="erp-stack">
        <ClaimFacts c={c} own canChange={canChange} />
        {canChange && uploads.states.length === 0 && <ProofPicker uploads={uploads} isDisabled={busy} />}
        {canChange && uploads.states.length === 0 && uploads.files.length > 0 && <div><Button variant="primary" isPending={busy} onPress={() => { void send(false); }}>{t('ben.receipts.add')}</Button></div>}
        {uploads.states.length > 0 && <UploadProgress uploads={uploads} onRetry={() => { void send(true); }} onClose={uploads.clear} />}
      </div>
    </Dialog>
  );
}

function SubmitClaim({ enrollments, onClose }: { enrollments: Enrollment[]; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const shown = useShown();
  const [plan, setPlan] = useState<string | null>(enrollments.length === 1 ? enrollments[0]?.id ?? null : null);
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [amount, setAmount] = useState('');
  const [patient, setPatient] = useState('');
  const [sent, setSent] = useState(false);
  const uploads = useProofUploads(PROOF_OWNER.benefitClaim);
  const enrolment = enrollments.find((e) => e.id === plan);
  // After a lost answer the claims behind are read again before the button is free: a claim that arrived stands in the list then and is not sent twice (R-3083).
  const reread = () => queryClient.invalidateQueries({ queryKey: KEY });
  const change = useChange(useRefusal(), reread);
  // The claim is made first, then each receipt is sent to it: a file that does not arrive never loses the claim, and can be sent again or added later from the claim.
  const submit = () => {
    void change.run(() => benefitsApi.submitClaim({ enrollmentId: plan ?? '', claimDate: date?.toString() ?? '', amountClaimed: decimalText(amount) ?? '', patientRelationId: patient || null }), async (made) => {
      setSent(true);
      toast.success(t('ben.my.claimDone'));
      const all = uploads.files.length === 0 || await uploads.start(made.id);
      await reread();
      if (all) onClose();
    });
  };
  if (sent) {
    const moving = uploads.states.some((s) => s === 'queued' || s === 'uploading');
    return (
      <Dialog title={t('ben.my.claim')} isOpen onOpenChange={(open) => { if (!open && !moving) onClose(); }} actions={() => null}>
        <UploadProgress uploads={uploads} onRetry={() => { void uploads.retry().then((all) => { if (all) onClose(); }); }} onClose={onClose} />
      </Dialog>
    );
  }
  return (
    <Dialog title={t('ben.my.claim')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('ben.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={!plan || !date || !(Number(decimalText(amount)) > 0)} onPress={submit}>{t('ben.my.claimSave')}</Button>
        </>
      )}>
      <SelectField label={t('ben.my.claimPlan')} options={enrollments.map((e) => ({ id: e.id, label: planName(e.planName, e.planCode, shown.lang) }))} value={plan} onChange={(id) => { setPlan(id); setPatient(''); }} />
      {enrolment && enrolment.covered.length > 0 && <SelectField label={t('ben.my.patient')} options={[{ id: '', label: t('ben.claim.self') }, ...enrolment.covered.map((d) => ({ id: d.id, label: d.name ?? d.relation ?? t('ben.edit.unnamed') }))]} value={patient} onChange={setPatient} />}
      <DateField label={t('ben.my.claimDate')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      <TextField label={t('ben.my.claimAmount')} inputMode="numeric" value={amount} onChange={setAmount} isRequired error={amount.trim() !== '' && decimalText(amount) === null ? t('ben.need.number') : null} />
      {enrolment?.limit && <LimitNote limit={enrolment.limit} currency={enrolment.currencyCode} />}
      <ProofPicker uploads={uploads} isDisabled={change.busy} />
      <p className="erp-muted">{t('ben.my.receipts')}</p>
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
    </Dialog>
  );
}
