// The claims of benefit plans (slice S1.44a; G8, CR-236; FR-HRM-CMP-05, GHR-06, FR-XM-32). HR opens one claim: the receipts, what is left of the yearly limit, the amount and the reason, and decides; a claim the
// company pays is paid by payroll or a payment run and says so itself, only one paid outside is marked by hand. Receipts and reasons are health data: read when the claim is opened (each file opened is logged) and
// never kept. Nothing is worked out here; every refusal is the server's.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ScrollRegion, SelectField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { benefitsApi, CLAIM_STATUSES, MOVE_WAYS, type Claim, type MoveWay, type YearLimit } from '../../api/benefits';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { useShell } from '../../shell/context';
import { ProofList } from '../hrm/proof-files';
import { KEY, Listed, planName, useBenefitChange, useShown } from './benefits-common';
import { decimalText } from './salary-model';

/** What a claim waits for, in words: a claim the company pays is not only "approved". */
export function claimState(c: Claim): MessageKey {
  if (c.status !== 'approved' || !c.paidVia || c.paidVia === 'outside') return `ben.status.${c.status}`;
  return c.paymentStatus === 'failed' ? 'ben.state.failed' : `ben.state.${c.paidVia}`;
}

/** What is left of the yearly limit, in one sentence. */
export function LimitNote({ limit, currency }: { limit: YearLimit; currency: string | null }) {
  const { t } = useText();
  const { money, day } = useShown();
  return <p>{t('ben.limit.left', { left: money(limit.left, currency), amount: money(limit.amount, currency), from: day(limit.from), to: day(limit.to) })}</p>;
}

/** One claim as everybody sees it who may: the facts, the decision with its reason, and the receipts. `own`: the reader is the employee; `canChange`: the person may still add or delete a receipt. */
export function ClaimFacts({ c, own = false, canChange = false }: { c: Claim; own?: boolean; canChange?: boolean }) {
  const { t } = useText();
  const { money, day, lang } = useShown();
  const amount = (x: number | string | null | undefined) => (x === undefined ? t('ben.hidden') : money(x, c.currencyCode));
  return (
    <>
      <dl className="erp-run-facts">
        <dt>{t('ben.col.no')}</dt><dd><bdi>{c.claimNo ?? ''}</bdi></dd>
        <dt>{t('ben.col.plan')}</dt><dd>{planName(c.planName, c.planCode, lang)}</dd>
        <dt>{t('ben.col.date')}</dt><dd>{day(c.claimDate)}</dd>
        <dt>{t('ben.col.patient')}</dt><dd>{c.patientRelationId ? (c.patient ?? t('ben.edit.unnamed')) : t(own ? 'ben.claim.self' : 'ben.claim.employee')}</dd>
        <dt>{t('ben.col.claimed')}</dt><dd>{amount(c.amountClaimed)}</dd>
        <dt>{t('ben.col.claimStatus')}</dt><dd>{t(claimState(c))}</dd>
        {(c.status === 'approved' || c.status === 'paid') && <><dt>{t('ben.col.approved')}</dt><dd>{amount(c.amountApproved)}</dd></>}
        {c.decisionReason && <><dt>{t('ben.col.reason')}</dt><dd dir="auto">{c.decisionReason}</dd></>}
        {!own && c.movedReason && <><dt>{t('ben.col.moved')}</dt><dd dir="auto">{c.movedReason}</dd></>}
        {c.paidAt && <><dt>{t('ben.status.paid')}</dt><dd>{day(c.paidAt)}</dd></>}
      </dl>
      {c.limit && <LimitNote limit={c.limit} currency={c.currencyCode} />}
      <h3>{t('ben.receipts')}</h3>
      <ProofList owner={PROOF_OWNER.benefitClaim} ownerId={c.id} canDelete={canChange} />
    </>
  );
}

function ClaimDialog({ c, companyId, onClose }: { c: Claim; companyId: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const change = useBenefitChange();
  const [amount, setAmount] = useState(c.amountClaimed === undefined ? '' : String(c.amountClaimed));
  const [reason, setReason] = useState('');
  const done = (text: MessageKey) => async () => { toast.success(t(text)); onClose(); await queryClient.invalidateQueries({ queryKey: KEY }); };
  const decide = (d: 'approve' | 'reject') => { void change.run(() => benefitsApi.decide(c.id, d, d === 'approve' ? decimalText(amount) : null, reason.trim() || null), done('ben.claim.decided')); };
  const mayDecide = writable && c.status === 'submitted' && can('hrm.benefit_claims.decide', companyId);
  const mayUpdate = writable && c.status === 'approved' && can('hrm.benefit_claims.update', companyId);
  const mayPay = mayUpdate && (!c.paidVia || c.paidVia === 'outside');
  const mayMove = mayUpdate && c.paidVia === 'payroll' && c.paymentStatus === 'pending';
  const [way, setWay] = useState<MoveWay | null>(null);
  const files = c.employeeNo ?? c.claimNo ?? '';
  return (
    <Dialog title={t('ben.claim.of', { who: files })} drawer isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('common.close')}</Button>
          {mayDecide && <Button variant="danger" isPending={change.busy} isDisabled={!reason.trim()} onPress={() => decide('reject')}>{t('ben.claim.reject')}</Button>}
          {mayDecide && <Button variant="primary" isPending={change.busy} isDisabled={decimalText(amount) === null} onPress={() => decide('approve')}>{t('ben.claim.approve')}</Button>}
          {way && <Button variant="primary" isPending={change.busy} isDisabled={!reason.trim()} onPress={() => { void change.run(() => benefitsApi.move(c.id, way, reason.trim()), done('ben.claim.moved')); }}>{t('ben.claim.move')}</Button>}
          {mayPay && <Button variant="primary" isPending={change.busy} onPress={() => { void change.run(() => benefitsApi.paid(c.id), done('ben.claim.markedPaid')); }}>{t('ben.claim.paid')}</Button>}
        </>
      )}>
      <div className="erp-stack">
        <ClaimFacts c={c} />
        {mayDecide && <TextField label={t('ben.claim.amount')} autoComplete="off" maxLength={24} value={amount} onChange={setAmount} error={amount.trim() !== '' && decimalText(amount) === null ? t('sal.need.number') : null} />}
        {mayDecide && <TextAreaField label={t('ben.claim.reason')} help={t('ben.claim.reason.help')} maxLength={1000} value={reason} onChange={setReason} />}
        {mayMove && <SelectField label={t('ben.claim.moveTo')} help={t('ben.claim.moveTo.help')} options={MOVE_WAYS.map((w) => ({ id: w, label: t(`ben.move.${w}` as MessageKey) }))} value={way} onChange={(w) => setWay(w as MoveWay | null)} />}
        {way && <TextAreaField label={t('ben.claim.moveReason')} isRequired maxLength={1000} value={reason} onChange={setReason} />}
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      </div>
    </Dialog>
  );
}

export function Claims({ companyId }: { companyId: string }) {
  const { t } = useText();
  const shown = useShown();
  const [status, setStatus] = useState<string | null>(null);
  const [open, setOpen] = useState<Claim | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'claims', companyId, status], queryFn: ({ signal }) => benefitsApi.claims(companyId, status, signal), gcTime: 0 });
  return (
    <div className="erp-stack">
      <SelectField label={t('ben.claims.filter')} options={[{ id: '', label: t('ben.claims.all') }, ...CLAIM_STATUSES.map((s) => ({ id: s, label: t(`ben.status.${s}` as MessageKey) }))]} value={status ?? ''} onChange={(id) => setStatus(id || null)} />
      {open && <ClaimDialog c={open} companyId={companyId} onClose={() => setOpen(null)} />}
      <Listed query={list} rows={list.data?.claims} empty={t('ben.claims.empty')}>
        {(rows) => (
          <ScrollRegion label={t('ben.claims.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ben.claims.table')}</caption>
              <thead>
                <tr>
                  <th scope="col">{t('ben.col.employee')}</th><th scope="col">{t('ben.col.no')}</th><th scope="col">{t('ben.col.plan')}</th><th scope="col">{t('ben.col.date')}</th><th scope="col">{t('ben.col.claimed')}</th>
                  <th scope="col">{t('ben.col.approved')}</th><th scope="col">{t('ben.col.claimStatus')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th>
                </tr>
              </thead>
              <tbody>
                {rows.map((c) => (
                  <tr key={c.id}>
                    <th scope="row">{c.employeeNo ?? c.id}{c.name ? <span className="erp-muted"> · {c.name}</span> : null}</th>
                    <td><bdi>{c.claimNo ?? ''}</bdi></td>
                    <td>{planName(c.planName, c.planCode, shown.lang)}</td>
                    <td>{shown.day(c.claimDate)}</td>
                    <td>{c.amountClaimed === undefined ? t('ben.hidden') : shown.money(c.amountClaimed, c.currencyCode)}</td>
                    <td>{c.amountApproved === undefined ? t('ben.hidden') : shown.money(c.amountApproved, c.currencyCode)}</td>
                    <td>{t(claimState(c))}</td>
                    <td><Button variant="secondary" aria-label={t('ben.claim.openOf', { who: `${c.employeeNo ?? ''} ${c.claimNo ?? ''}`.trim() })} onPress={() => setOpen(c)}>{t('ben.claim.open')}</Button></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </Listed>
    </div>
  );
}
