// Shared pieces of the off-cycle pay screens (slice S1.39b Build item 10): the reason dialog every money-changing request uses (the server holds it for a second person and answers 202),
// the date and money helpers and the text of a code. No amount is worked out here: every figure is the server's, shown through the exact-decimal formatter, and an amount the person's
// field class does not allow is absent from the answer (GHR-06).
import { useState, type ReactNode } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Banner, Button, Dialog, TextAreaField } from '@erp/ui';
import { formatDate, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { useRefusal } from './run-support';
import './offcycle-messages';
import './runs-messages';

export const OFF_CYCLE_PATH = '/payroll/off-cycle';
export const REASON_MAX = 500;

export function useDay() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (day: string | null | undefined): string => (day ? formatDate(`${day.slice(0, 10)}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}

export function useAmount() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: number | null | undefined, currency: string): string => (value === null || value === undefined ? '' : formatMoney(String(value), currency, lang, numbers));
}

const KINDS = new Set(['regular', 'bonus', 'correction', 'advance', 'final_settlement', 'expense_payment', 'held_release', 'early_salary']);
const CAUSES = new Set(['hrm.compensation_assignments', 'hrm.attendance_adjustments', 'hrm.employment_events', 'hrm.retro_calculate', 'hrm.pay_runs']);

/** Text of a run kind or a retro cause; a code this screen does not know is shown as it is (never hidden). */
export function useOffCycleCodes() {
  const { t } = useText();
  return {
    kind: (code: string) => (KINDS.has(code) ? t(`ofc.kind.${code}` as MessageKey) : code),
    cause: (code: string) => (CAUSES.has(code) ? t(`ofc.cause.${code.replace('hrm.', '')}` as MessageKey) : code),
  };
}

/**
 * A request with a reason. `send` makes the request; a refusal is shown in the server's words and the dialog stays open. `children` adds what the request needs besides the reason.
 */
export function ReasonDialog({ title, help, action, send, onClose, onDone, ready = true, children }: {
  title: string; help: string; action: string; send: (reason: string) => Promise<unknown>; onClose: () => void; onDone: (answer: unknown) => Promise<void> | void; ready?: boolean; children?: ReactNode;
}) {
  const { t } = useText();
  const refusal = useRefusal();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const request = useMutation({ mutationFn: () => send(reason.trim()), onSuccess: onDone, onError: (e) => setProblem(refusal(e)) });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('ofc.cancel')}</Button>
          <Button variant="primary" isPending={request.isPending} isDisabled={!ready || reason.trim().length === 0} onPress={() => request.mutate()}>{action}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{help}</p>
        {children}
        <TextAreaField label={t('ofc.reason')} help={t('ofc.reason.help')} value={reason} onChange={setReason} maxLength={REASON_MAX} isRequired />
      </div>
    </Dialog>
  );
}
