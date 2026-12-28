// Loan changes (slice S1.75c; FR-HRM-LON-04, FR-XM-32): the borrower's request to skip installments, spread the rest over a new count or settle the rest through payroll (the line manager and
// finance decide it in the approvals inbox), and HR's hold, release or move of one installment with a reason. What a loan type offers is its loan policy: the server refuses a request the policy
// does not offer and the screen shows its words. Nothing is worked out here.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, NumberField, SelectField, TextAreaField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { useAnswerWords } from '../../app/answer';
import { ApiProblem, unclear } from '../../api/client';
import { loansApi, type LoanAdjustmentRow, type LoanDetail, type LoanInstallmentView } from '../../api/loans';
import { payApi } from '../../api/pay';
import { useShell } from '../../shell/context';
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

/** HR holds, releases or moves one installment, always with a reason. After an answer that never came the loan is read again before anything can be sent a second time (R-2810, R-3169). */
export function AdjustDialog({ d, installment, action, onClose }: { d: LoanDetail; installment: LoanInstallmentView; action: AdjustAction; onClose: () => void }) {
  const { t } = useText();
  const answer = useAnswerWords('');
  const { numbers, locale, timeZone } = useLocaleSettings();
  const { me } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [before] = useState(installment); // the page behind may read the loan anew meanwhile
  const [busy, setBusy] = useState(false);
  const [doubt, setDoubt] = useState(false);
  const [said, setSaid] = useState<string | null>(null);
  const [failed, setFailed] = useState<unknown>(null);
  const [reason, setReason] = useState('');
  const [periodId, setPeriodId] = useState<string | null>(null);
  const lang = locale === 'ur' ? 'ur' : 'en';
  const periods = useQuery({ queryKey: ['hrm', 'pay', 'calendar', 'loan-move'], queryFn: () => payApi.calendar(null, null), enabled: action === 'move' });
  const own = periods.data?.items.find((p) => p.id === before.payPeriodId);
  const options = (periods.data?.items ?? [])
    .filter((p) => own !== undefined && p.payGroupId === own.payGroupId && p.id !== own.id && (p.status === 'future' || p.status === 'open'))
    .map((p) => ({ id: p.id, label: `${formatDate(`${p.startDate}T12:00:00Z`, lang, timeZone, numbers)} – ${formatDate(`${p.endDate}T12:00:00Z`, lang, timeZone, numbers)}` }));
  const done = () => { toast.success(t(`loan.adjust.done.${action}` as MessageKey)); onClose(); };

  const records = ['hrm', 'loans', d.id, 'adjustments'];
  const known = useRef<string[]>([]); // the records on show when it was sent

  /** The records of this installment, newest first; none for who may not read them. */
  const recorded = async (now: LoanDetail) => {
    if (!now.adjustmentNames) return [];
    const rows = await loansApi.adjustments(d.id);
    queryClient.setQueryData(records, rows);
    return rows.filter((r) => r.installmentId === before.id);
  };
  const isMine = (r: LoanAdjustmentRow | undefined) => r?.action === action && r.createdBy === me.userId && r.reason === reason.trim();

  /**
   * Was it done? Only a reading of the loan and of its records says so; the page behind shows what was read. It stands when the newest record is this person's, with what was asked and the reason typed: a colleague may have
   * done the same meanwhile (R-3171). An installment that is as before may have been changed and changed back: then a new record of this person's says so (R-3172).
   */
  const settle = async () => {
    try {
      const now = await loansApi.detail(d.id);
      queryClient.setQueryData(['hrm', 'loans', d.id], now);
      void queryClient.invalidateQueries({ queryKey: records });
      const it = now.schedule.find((s) => s.id === before.id);
      const asWanted = action === 'move' ? it?.payPeriodId === periodId : it?.status === (action === 'hold' ? 'held' : 'scheduled');
      const rows = await recorded(now);
      setDoubt(false);
      if (asWanted && isMine(rows[0])) { done(); return; }
      const asBefore = it?.status === before.status && it.payPeriodId === before.payPeriodId;
      setSaid(t(asBefore && !rows.some((r) => isMine(r) && !known.current.includes(r.id)) ? 'loan.adjust.notDone' : 'loan.adjust.other'));
    } catch {
      setDoubt(true);
      setSaid(t('loan.adjust.unknown'));
    }
  };

  const send = async () => {
    setBusy(true);
    setSaid(null);
    setFailed(null);
    if (doubt) await settle();
    else {
      known.current = (queryClient.getQueryData<LoanAdjustmentRow[]>(records) ?? []).map((r) => r.id);
      try {
        await loansApi.adjust(d.id, before.id, { action, reason: reason.trim(), ...(action === 'move' && periodId ? { payPeriodId: periodId } : {}) });
        void queryClient.invalidateQueries({ queryKey: ['hrm', 'loans'] });
        done();
        return;
      } catch (e) {
        if (unclear(e)) await settle();
        else { setFailed(e); setSaid(answer(e) || t('loan.error.refused', { code: (e as ApiProblem).key })); }
      }
    }
    setBusy(false);
  };
  const field = useFieldError(failed);
  return (
    <Dialog title={t(`loan.adjust.title.${action}` as MessageKey, { seq: String(before.seq) })} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" isDisabled={busy} onPress={close}>{t('loan.dialog.close')}</Button>
        <Button variant="primary" isPending={busy} isDisabled={reason.trim() === '' || (action === 'move' && periodId === null)} onPress={() => { void send(); }}>{t(doubt ? 'loan.adjust.read' : `loan.adjust.confirm.${action}` as MessageKey)}</Button>
      </>}>
      <p className="erp-muted">{t(`loan.adjust.help.${action}` as MessageKey)}</p>
      {action === 'move' && <SelectField label={t('loan.adjust.period')} isRequired isDisabled={busy || doubt} options={options} value={periodId} onChange={setPeriodId} error={field('payPeriodId')}
        {...(periods.isSuccess && options.length === 0 ? { help: t('loan.adjust.period.none') } : {})} />}
      <TextAreaField label={t('loan.adjust.reason')} isRequired isDisabled={busy || doubt} maxLength={500} value={reason} onChange={setReason} error={field('reason')} />
      {said && <Banner tone="danger">{said}</Banner>}
    </Dialog>
  );
}
