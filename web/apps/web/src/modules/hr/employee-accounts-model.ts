// What the forms about payment accounts send (slice G4, R-3626; FR-HRM-EMP-06, FR-HRM-MOB-62). Exactly one account takes the rest of the pay on every day, so an account that gets the rest, or gives it up, moves
// another one with it, in the same request. Nothing here decides whether a change is right: the server checks every rule and says so.
import { decimalText, wholeNumber } from '../payroll/salary-model';

export const MODES = ['bank_transfer', 'mobile_wallet', 'cheque', 'cash'] as const;
export const SHARES = ['remainder', 'percent', 'amount'] as const;
export const hasBank = (mode: string) => mode === 'bank_transfer' || mode === 'mobile_wallet';

/** An account as both lists give it: numbers masked. */
export interface Account {
  id: string; paymentMode: string; bankId?: string | null; accountTitle?: string | null; accountNumber?: string | null; iban?: string | null;
  splitKind?: string; splitValue?: number | null; priority?: number; validFrom?: string; validTo?: string | null; rowVersion: number;
}

export interface AccountForm {
  paymentMode: string; bankId: string; accountTitle: string; iban: string; accountNumber: string; from: string; share: string; value: string; order: string;
  /** What happens to the account that takes the rest so far: it stops (`end`), or gets a percentage or an amount. */
  other: string; otherValue: string;
  /** Which account takes the rest when this one gives it up. */
  rest: string; reason: string;
}

export type Change = Record<string, unknown>;

export const later = (a: string, b: string) => (a > b ? a : b);

/** The form of a new account, or of the one to change. The day is the first a change may have without a special reason. */
export const emptyForm = (firstDay: string, target: Account | null): AccountForm => ({
  paymentMode: target?.paymentMode ?? 'bank_transfer', bankId: target?.bankId ?? '', accountTitle: target?.accountTitle ?? '', iban: '', accountNumber: '', from: later(firstDay, target?.validFrom ?? ''),
  share: target?.splitKind ?? 'remainder', value: target?.splitValue == null ? '' : String(target.splitValue), order: '', other: 'end', otherValue: '', rest: '', reason: '',
});

const onDay = (accounts: readonly Account[], from: string, target: Account | null) => accounts.filter((a) => a.id !== target?.id && (!a.validTo || a.validTo > from));

const others = (f: AccountForm, target: Account | null, accounts: readonly Account[]) =>
  (f.share === 'remainder' && target?.splitKind !== 'remainder' ? onDay(accounts, f.from, target).filter((a) => a.splitKind === 'remainder') : []);

/** The account that takes the rest on that day and has to make room, when this one shall take it. */
export const restNow = (f: AccountForm, target: Account | null, accounts: readonly Account[]): Account | null => others(f, target, accounts).find((a) => (a.validFrom ?? '') <= f.from) ?? null;

/** The account that takes the rest from a later day (R-3716): a new one gets it until then, one that stands cannot. */
export const restPlanned = (f: AccountForm, target: Account | null, accounts: readonly Account[]): Account | null => (f.from === '' ? null
  : others(f, target, accounts).filter((a) => (a.validFrom ?? '') > f.from).sort((a, b) => ((a.validFrom ?? '') < (b.validFrom ?? '') ? -1 : 1))[0] ?? null);

/** The form as it is sent: what was not touched is what stands now, never what stood when the form was opened (R-3087, R-3714). */
export const standing = (typed: AccountForm, was: AccountForm, now: AccountForm): AccountForm =>
  Object.fromEntries((Object.keys(typed) as (keyof AccountForm)[]).map((k) => [k, typed[k] === was[k] ? now[k] : typed[k]])) as unknown as AccountForm;

/** The accounts one of which has to take the rest, when this one gives it up. */
export const restNext = (f: AccountForm, target: Account | null, accounts: readonly Account[]): Account[] =>
  (target?.splitKind === 'remainder' && f.share !== 'remainder' ? onDay(accounts, f.from, target).filter((a) => a.splitKind !== 'remainder') : []);

export type Problem = 'required' | 'number' | 'percent' | 'planned';
const shareProblem = (kind: string, value: string): Problem | null => {
  if (kind !== 'percent' && kind !== 'amount') return null;
  if (value.trim() === '') return 'required';
  const exact = decimalText(value);
  if (exact === null || Number(exact) <= 0) return 'number';
  return kind === 'percent' && Number(exact) > 100 ? 'percent' : null;
};

/** What the form itself can see: something missing, or no number. */
export function problemsOf(f: AccountForm, target: Account | null, accounts: readonly Account[]): Partial<Record<keyof AccountForm, Problem>> {
  const found: Partial<Record<keyof AccountForm, Problem | null>> = { value: shareProblem(f.share, f.value) };
  if (hasBank(f.paymentMode)) {
    if (f.bankId === '') found.bankId = 'required';
    if (f.accountTitle.trim() === '') found.accountTitle = 'required';
    // A new bank or way of paying means another account: its number has to be typed.
    const stays = !!target && target.bankId === f.bankId && target.paymentMode === f.paymentMode && !!(target.iban || target.accountNumber);
    if (!stays && f.iban.trim() === '' && f.accountNumber.trim() === '') found.iban = 'required';
  }
  if (f.order.trim() !== '' && wholeNumber(f.order) === null) found.order = 'number';
  if (f.from === '') found.from = 'required';
  if (target && restPlanned(f, target, accounts)) found.share = 'planned';
  if (restNow(f, target, accounts)) found.otherValue = shareProblem(f.other, f.otherValue);
  if (restNext(f, target, accounts).length > 0 && f.rest === '') found.rest = 'required';
  return Object.fromEntries(Object.entries(found).filter(([, p]) => p));
}

const share = (kind: string, value: string): Change => ({ splitKind: kind, ...(kind === 'remainder' ? {} : { splitValue: decimalText(value) }) });
const order = (f: AccountForm): Change => (f.order.trim() === '' ? {} : { priority: wholeNumber(f.order) });

/** The details of the way of paying. An IBAN and an account number name one account: typing one of them takes a stored other one away, unless it is typed too. */
const details = (f: AccountForm, stored: Account | null): Change => {
  if (!hasBank(f.paymentMode)) return { paymentMode: f.paymentMode };
  const [iban, accountNumber] = [f.iban.trim(), f.accountNumber.trim()];
  return {
    paymentMode: f.paymentMode, bankId: f.bankId, accountTitle: f.accountTitle.trim(), ...(iban ? { iban } : {}), ...(accountNumber ? { accountNumber } : {}),
    ...(accountNumber && !iban && stored?.iban ? { clearIban: true } : {}), ...(iban && !accountNumber && stored?.accountNumber ? { clearAccountNumber: true } : {}),
  };
};

/** The changes of one request, this account first. */
export function changesOf(f: AccountForm, target: Account | null, accounts: readonly Account[]): Change[] {
  const move = (a: Account, what: Change): Change => ({ action: 'change', id: a.id, rowVersion: a.rowVersion, effectiveFrom: f.from, ...what });
  const now = restNow(f, target, accounts);
  // The account to replace has not started before that day: nothing was paid by it, so it takes the new details itself.
  if (!target && now && f.other === 'end' && now.validFrom === f.from) return [move(now, { ...details(f, now), ...order(f) })];
  const planned = target ? null : restPlanned(f, target, accounts);
  const changes: Change[] = [target
    ? move(target, { ...details(f, target), ...share(f.share, f.value), ...order(f) })
    : { action: 'add', validFrom: f.from, ...(planned ? { validTo: planned.validFrom } : {}), ...details(f, null), ...share(f.share, f.value), ...order(f) }];
  if (now) changes.push(f.other === 'end' ? { action: 'end', id: now.id, rowVersion: now.rowVersion, validTo: f.from } : move(now, share(f.other, f.otherValue)));
  const next = restNext(f, target, accounts).find((a) => a.id === f.rest);
  if (next) changes.push(move(next, share('remainder', '')));
  return changes;
}
