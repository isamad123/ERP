// Shared small pieces of the payroll run screens (slice S1.38c): the stage order, status chips, the text of a refusal and the money formatter. No amount is ever worked out
// here: every figure is the server's, shown through the exact-decimal formatter (GHR-06; the server leaves out what the person's field class does not allow).
import { formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { Status } from '@erp/ui';
import { ApiProblem } from '../../api/client';

export const RUNS_PATH = '/payroll/runs';
/** The forward path of a regular run; before `calculated` a run is created or being calculated. */
export const STAGES = ['calculated', 'validated', 'in_review', 'approved', 'locked', 'paid', 'posted', 'closed'] as const;
export const RUN_CHIP: Record<string, Status> = {
  created: 'draft', inputs_imported: 'draft', calculated: 'info', validated: 'info', in_review: 'pending', approved: 'approved', locked: 'active', paid: 'active', posted: 'active', closed: 'inactive', cancelled: 'inactive',
};
const BLOCKING = new Set(['negative_net', 'missing_bank', 'duplicate', 'incomplete', 'deduction_above_limit_blocking', 'below_minimum_wage_blocking', 'exchange_rate_changed', 'monthly_amount_undivided']);
/** S1.54b: flags that wait for an approval with their own permission (the payroll officer's monthly approval of absent-day deductions). */
const APPROVALS: Record<string, string> = { absent_deduction: 'hrm.pay.absent_deduction.approve' };
/** G6 (R-3284): said about people no run holds; accepted like a warning, for the person and not for their place in the run. */
export const OUTSIDE = 'not_in_pay_group';

export const isBlockingFlag = (flag: string) => BLOCKING.has(flag);
export const isApprovalFlag = (flag: string) => flag in APPROVALS;
/** The permission that approves an approval flag (null for any other flag). */
export const approvalPermission = (flag: string): string | null => APPROVALS[flag] ?? null;
export const isWarningFlag = (flag: string) => !isBlockingFlag(flag) && !isApprovalFlag(flag);

/** Text of a stage, a flag or a cause; a code this screen does not know is shown as it is (never hidden). */
export function useCodeText() {
  const { t, has } = useText();
  const text = (key: string, other: string) => (has(key) ? t(key as MessageKey) : other);
  return {
    stage: (code: string) => text(`run.stage.${code}`, code),
    flag: (code: string) => text(`run.flags.flag.${code.replace(/_blocking$/, '')}`, code),
    cause: (code: string) => text(`run.variance.cause.${code}`, t('run.variance.cause.other')),
  };
}

export function useMoney(currency: string) {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: number | null | undefined): string => (value === null || value === undefined ? '' : formatMoney(String(value), currency, lang, numbers));
}

/** The plain-words text of a refused request (the server's text for its key, never the raw key). */
export function useRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('run.error.network');
      if (error.status === 403) return t('run.error.denied');
      if (error.status === 409 && error.key === 'errors.data.concurrency_conflict') return t('run.error.stale');
      return server(error.errors[0] ?? error.key) ?? t('run.error.generic');
    }
    return t('run.error.generic');
  };
}
