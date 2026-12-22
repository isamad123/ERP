// Loan changes (slice S1.75c; FR-HRM-LON-04, FR-XM-32): the borrower's request to skip installments, spread the rest over a new count or settle the rest through payroll (the line manager and
// finance decide it in the approvals inbox), and HR's hold, release or move of one installment with a reason. What a loan type offers is its loan policy: the server refuses a request the policy
// does not offer and the screen shows its words. Nothing is worked out here.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, NumberField, SelectField, TextAreaField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { loansApi, type LoanDetail, type LoanInstallmentView } from '../../api/loans';
import { payApi } from '../../api/pay';
import './loans-messages';

function useRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('loan.error.network') : server(error.key) ?? t('loan.error.generic');
    return t('loan.error.generic');
  };
}

function useFieldError(error: unknown) {
  const { server } = useText();
  return (name: string): string | null => (error instanceof ApiProblem ? error.fieldErrors[name]?.map((k) => server(k) ?? k).join(' ') ?? null : null);
}

const KINDS = ['skip', 'restructure', 'early_settlement'] as const;

/** The borrower asks for a change of an active loan. */
export function ChangeRequestDialog({ d, onClose }: { d: LoanDetail; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [kind, setKind] = useState<(typeof KINDS)[number] | null>(null);
  const [count, setCount] = useState<number>(1);
  const [reason, setReason] = useState('');
  const send = useMutation({
    mutationFn: () => loansApi.changeRequest({
      loanId: d.id, kind: kind ?? 'skip', reason: reason.trim(),
      ...(kind === 'skip' ? { skipCount: count } : {}), ...(kind === 'restructure' ? { newInstallments: count } : {}),
    }),
    onSuccess: () => { void queryClient.invalidateQueries({ queryKey: ['hrm', 'loans'] }); toast.success(t('loan.change.sent')); onClose(); },
  });
  const field = useFieldError(send.error);
  const options = KINDS.map((k) => ({ id: k, label: t(`loan.change.kind.${k}` as MessageKey) }));
  return (
    <Dialog title={t('loan.change.title', { no: d.loanNo })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('loan.dialog.close')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={kind === null || reason.trim() === ''} onPress={() => send.mutate()}>{t('loan.change.confirm')}</Button>
      </>}>
      <p className="erp-muted">{t('loan.change.help')}</p>
      <SelectField label={t('loan.change.kind')} isRequired options={options} value={kind} onChange={(v) => setKind(v as (typeof KINDS)[number] | null)} error={field('kind')} />
      {kind === 'skip' && <NumberField label={t('loan.change.skipCount')} isRequired minValue={1} maxValue={24} value={count} onChange={setCount} error={field('skipCount')} />}
      {kind === 'restructure' && <NumberField label={t('loan.change.newInstallments')} isRequired minValue={1} maxValue={360} value={count} onChange={setCount} error={field('newInstallments')} />}
      {kind === 'early_settlement' && <p className="erp-muted">{t('loan.change.early.help')}</p>}
      <TextAreaField label={t('loan.change.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={field('reason')} />
      {send.isError && <Banner tone="danger">{refusal(send.error)}</Banner>}
    </Dialog>
  );
}

export type AdjustAction = 'hold' | 'release' | 'move';

/** HR holds, releases or moves one installment, always with a reason. */
export function AdjustDialog({ d, installment, action, onClose }: { d: LoanDetail; installment: LoanInstallmentView; action: AdjustAction; onClose: () => void }) {
  const { t } = useText();
  const { numbers, locale, timeZone } = useLocaleSettings();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [periodId, setPeriodId] = useState<string | null>(null);
  const lang = locale === 'ur' ? 'ur' : 'en';
  const periods = useQuery({ queryKey: ['hrm', 'pay', 'calendar', 'loan-move'], queryFn: () => payApi.calendar(null, null), enabled: action === 'move' });
  const own = periods.data?.items.find((p) => p.id === installment.payPeriodId);
  const options = (periods.data?.items ?? [])
    .filter((p) => own !== undefined && p.payGroupId === own.payGroupId && p.id !== own.id && (p.status === 'future' || p.status === 'open'))
    .map((p) => ({ id: p.id, label: `${formatDate(`${p.startDate}T12:00:00Z`, lang, timeZone, numbers)} – ${formatDate(`${p.endDate}T12:00:00Z`, lang, timeZone, numbers)}` }));
  const send = useMutation({
    mutationFn: () => loansApi.adjust(d.id, installment.id, { action, reason: reason.trim(), ...(action === 'move' && periodId ? { payPeriodId: periodId } : {}) }),
    onSuccess: () => { void queryClient.invalidateQueries({ queryKey: ['hrm', 'loans'] }); toast.success(t(`loan.adjust.done.${action}` as MessageKey)); onClose(); },
  });
  const field = useFieldError(send.error);
  return (
    <Dialog title={t(`loan.adjust.title.${action}` as MessageKey, { seq: String(installment.seq) })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('loan.dialog.close')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={reason.trim() === '' || (action === 'move' && periodId === null)} onPress={() => send.mutate()}>{t(`loan.adjust.confirm.${action}` as MessageKey)}</Button>
      </>}>
      <p className="erp-muted">{t(`loan.adjust.help.${action}` as MessageKey)}</p>
      {action === 'move' && <SelectField label={t('loan.adjust.period')} isRequired options={options} value={periodId} onChange={setPeriodId} error={field('payPeriodId')}
        {...(periods.isSuccess && options.length === 0 ? { help: t('loan.adjust.period.none') } : {})} />}
      <TextAreaField label={t('loan.adjust.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={field('reason')} />
      {send.isError && <Banner tone="danger">{refusal(send.error)}</Banner>}
    </Dialog>
  );
}
