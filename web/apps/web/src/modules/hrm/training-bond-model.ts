// The pure rules of the bond screens (slice S1.50b item 7; FR-HRM-LND-06): the checks the add form makes before it asks the server (the server checks again) and the status chips. Amounts stay strings.
import type { BondStatus } from '../../api/bonds';
import type { MessageKey } from '@erp/i18n';

export const BOND_FILTERS = ['', 'active', 'fulfilled', 'recovered', 'waived'] as const;
export const BOND_CHIP: Record<BondStatus, 'pending' | 'approved' | 'rejected' | 'inactive'> = { active: 'pending', fulfilled: 'approved', recovered: 'rejected', waived: 'inactive' };
export const DECIMAL = /^\d{1,15}(\.\d{1,4})?$/;
export const DATE = /^\d{4}-\d{2}-\d{2}$/;
export const CURRENCY = /^[A-Za-z]{3}$/;

export interface BondDraft { employeeNo: string; amount: string; currency: string; rule: string; from: string; until: string; note: string }
export type BondErrors = Partial<Record<'employeeNo' | 'amount' | 'currency' | 'rule' | 'from' | 'until', MessageKey>>;

export const emptyBond = (currency = ''): BondDraft => ({ employeeNo: '', amount: '', currency, rule: '', from: '', until: '', note: '' });

/** Message keys of what is wrong with the form; empty when it can be sent. */
export function checkBond(d: BondDraft): BondErrors {
  const errors: BondErrors = {};
  if (!d.employeeNo.trim()) errors.employeeNo = 'trn.bond.err.employeeNo';
  if (!DECIMAL.test(d.amount.trim()) || !/[1-9]/.test(d.amount)) errors.amount = 'trn.bond.err.amount';
  if (!CURRENCY.test(d.currency.trim())) errors.currency = 'trn.bond.err.currency';
  if (d.rule !== 'full' && d.rule !== 'pro_rata') errors.rule = 'trn.bond.err.rule';
  if (!DATE.test(d.from)) errors.from = 'trn.bond.err.from';
  if (!DATE.test(d.until) || (DATE.test(d.from) && d.until < d.from)) errors.until = 'trn.bond.err.until';
  return errors;
}
