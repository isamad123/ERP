// The company's own bank accounts as choices (gap part G2, R-3271): bank, account title and currency, never a number.
import type { CompanyAccountChoice } from '../../api/payments';

export const accountOptions = (accounts: CompanyAccountChoice[], locale: string) =>
  accounts.map((a) => ({ id: a.id, label: `${a.bankName?.[locale] ?? a.bankName?.en ?? a.bankCode} · ${a.accountTitle} · ${a.currencyCode}` }));
