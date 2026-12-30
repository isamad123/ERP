// Shared small pieces of the payment screens (slice S1.40a; FR-HRM-PAY-23 to PAY-25, GHR-06): addresses, status chips, the text of a refusal, the money cell and the date helpers.
// No amount is ever worked out here: every figure is the server's, shown through the exact-decimal formatter; an amount the person's field class hides is shown as a dash.
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { Status } from '@erp/ui';
import { ApiProblem } from '../../api/client';
import { useMoney } from './run-support';

export const RUNS_PATH = '/payroll/runs';
export const BATCH_PATH = '/payroll/payment-batches';
export const FAILED_PATH = '/payroll/payments/failed';
export const runPaymentsPath = (runId: string) => `${RUNS_PATH}/${runId}/payments`;

export const BATCH_CHIP: Record<string, Status> = { generated: 'draft', validated: 'info', downloaded: 'pending', partially_paid: 'pending', paid: 'active', cancelled: 'inactive' };
export const LINE_CHIP: Record<string, Status> = { pending: 'pending', issued: 'info', paid: 'active', failed: 'blocked', reissued: 'inactive' };
export const FILE_MODES = new Set(['bank_transfer', 'mobile_wallet']);
const BATCH_STATUSES = new Set(Object.keys(BATCH_CHIP));
const LINE_STATUSES = new Set(Object.keys(LINE_CHIP));
const MODES = new Set(['bank_transfer', 'cheque', 'cash', 'mobile_wallet']);
const KINDS = new Set(['regular', 'repayment']);
const CODES = new Set(['no_lines', 'amount_not_positive', 'bank_missing', 'account_missing', 'iban_missing', 'iban_invalid', 'duplicate_line', 'duplicate_reference', 'shared_account', 'account_ended', 'total_mismatch',
  'run_total_mismatch', 'run_not_finalized', 'template_missing', 'company_account_missing']);
const PROBLEMS = new Set(['no_instruction', 'no_payable_net', 'no_remainder_account']);
const REPLY_PROBLEMS = new Set(['unknown_status', 'missing_reference', 'bad_date']);

/** The text of a status, a way of paying, a finding or a problem; a code this screen does not know is shown as it is (never hidden). */
export function useCodeText() {
  const { t } = useText();
  const pick = (set: Set<string>, prefix: string) => (code: string) => (set.has(code) ? t(`${prefix}${code}` as MessageKey) : code);
  return {
    batch: pick(BATCH_STATUSES, 'payx.status.'), line: pick(LINE_STATUSES, 'payx.line.'), mode: pick(MODES, 'payx.mode.'), kind: pick(KINDS, 'payx.kind.'),
    code: pick(CODES, 'payx.code.'), problem: pick(PROBLEMS, 'payx.problem.'), replyProblem: pick(REPLY_PROBLEMS, 'payx.reply.problem.'),
  };
}

/** The plain-words text of a refused request: the server's text for its key, filled with the facts it sent, never the raw key. */
export function useRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('payx.error.network');
      if (error.status === 403 && !error.key.startsWith('errors.hrm.payment.')) return t('payx.error.denied');
      if (error.status === 409 && error.key === 'errors.data.concurrency_conflict') return t('payx.error.stale');
      const facts = Object.fromEntries(Object.entries(error.extensions).filter(([, v]) => typeof v === 'string' || typeof v === 'number')) as Record<string, string | number>;
      return server(error.errors[0] ?? error.key, facts) ?? server(error.key, facts) ?? t('payx.error.generic');
    }
    return t('payx.error.generic');
  };
}

export const isDenied = (e: unknown) => e instanceof ApiProblem && (e.status === 403 || e.status === 404);

/** Money of a batch or line: a dash with a spoken reason when the person may not read amounts. */
export function useAmount(currency: string) {
  const money = useMoney(currency);
  const { t } = useText();
  return (value: number | null | undefined) => (value === null || value === undefined ? <span aria-label={t('payx.amount.hidden')}>—</span> : <bdi>{money(value)}</bdi>);
}

export function useWhen() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (at: string | null | undefined) => (at ? formatDateTime(at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}
