// What the loan page, the application and the card of the approvals inbox share (slice S1.41; GHR-06, R-318): money from the exact decimal, the day, a table in its scroll region and the installments.
import { ScrollRegion, StatusChip, type Status } from '@erp/ui';
import { formatDate, formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import './loans-messages';
import './loans.css';

const INSTALLMENT_CHIP: Record<string, Status> = { scheduled: 'pending', deducted: 'approved', skipped: 'on_hold', settled_early: 'info', held: 'on_hold', superseded: 'inactive' };

/** Money of a loan: the server's number as text, in the currency, with the person's digits. */
export function useMoney(currency: string | null | undefined) {
  const { numbers, locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: number | string | undefined | null) => (value === undefined || value === null ? '' : formatMoney(String(value), currency ?? '', lang, numbers));
}

export function useDay() {
  const { numbers, locale, timeZone } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (iso: string | null | undefined) => (iso ? formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers) : '');
}

/** The sum of two exact, non-negative amounts of at most four decimals, worked in whole ten-thousandths so nothing passes through a float. */
export function addDecimal(a: number | string, b: number | string): string {
  const scaled = (v: number | string) => {
    const [whole = '0', frac = ''] = String(v).split('.');
    return BigInt(whole + frac.padEnd(4, '0').slice(0, 4));
  };
  const text = (scaled(a) + scaled(b)).toString().padStart(5, '0');
  return `${text.slice(0, -4)}.${text.slice(-4)}`;
}

/** A table in the design system's scroll region: a keyboard can reach it and a screen reader can name it (R-318). */
export function Region({ label, head, children }: { label: string; head: React.ReactNode; children: React.ReactNode }) {
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-loan-table">
        <caption className="erp-visually-hidden">{label}</caption>
        <thead><tr>{head}</tr></thead>
        <tbody>{children}</tbody>
      </table>
    </ScrollRegion>
  );
}

/** The installments of a loan; those of an application are the ones an approval would build. */
export function Schedule({ lines, currency, hidden, actions }: { actions?: ((id: string, status: string) => React.ReactNode) | undefined; lines: { id?: string | undefined; seq: number; periodStart: string | null; periodEnd: string | null; principalAmount?: number | undefined; interestAmount?: number | undefined; total?: number | undefined; status?: string | undefined }[]; currency: string | null; hidden: boolean }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const money = useMoney(currency);
  const day = useDay();
  if (hidden) return <p className="erp-muted" role="status">{t('loan.amounts.hidden')}</p>;
  const withStatus = lines.some((l) => l.status !== undefined);
  return (
    <Region label={t('loan.schedule')} head={<>
      <th scope="col">{t('loan.col.seq')}</th><th scope="col">{t('loan.col.period')}</th>
      <th scope="col" className="erp-loan-num">{t('loan.col.principal')}</th><th scope="col" className="erp-loan-num">{t('loan.col.interest')}</th><th scope="col" className="erp-loan-num">{t('loan.col.total')}</th>
      {withStatus && <th scope="col">{t('loan.col.status')}</th>}
      {actions && <th scope="col">{t('loan.col.actions')}</th>}
    </>}>
      {lines.map((l) => (
        <tr key={l.seq}>
          <td>{formatInteger(l.seq, numbers)}</td>
          <td>{l.periodStart ? <bdi>{day(l.periodStart)}{l.periodEnd ? ` – ${day(l.periodEnd)}` : ''}</bdi> : ''}</td>
          <td className="erp-loan-num">{money(l.principalAmount)}</td>
          <td className="erp-loan-num">{money(l.interestAmount)}</td>
          <td className="erp-loan-num">{l.total !== undefined ? money(l.total) : l.principalAmount !== undefined ? money(addDecimal(l.principalAmount, l.interestAmount ?? 0)) : ''}</td>
          {withStatus && <td>{l.status ? <StatusChip status={INSTALLMENT_CHIP[l.status] ?? 'inactive'} label={t(`loan.inst.${l.status}` as MessageKey)} /> : ''}</td>}
          {actions && <td>{l.id && l.status ? actions(l.id, l.status) : null}</td>}
        </tr>
      ))}
    </Region>
  );
}
