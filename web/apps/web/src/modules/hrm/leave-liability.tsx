// The value of unused leave (R-199, R-502; FR-HRM-LVE-10, GHR-06), shown under the balance summary of the leave reports with the same filters, so its people are the summary's people.
// Each person is valued, "not paid out" (the policy lets none of it be paid) or "cannot be valued" with the server's reason, never zero. Money shows only when the server says the
// caller may see every amount; units and counts always show. Money is an exact decimal text through the money formatter.
import { useQuery } from '@tanstack/react-query';
import { EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { formatDecimal, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { leaveReportsApi, type LeaveReportFilter, type LeaveValueItem } from '../../api/leave-reports';
import { isDenied, useNumberText } from './live-parts';
import './leave-reports-messages';

const PAGE = 100;

export function LeaveLiabilityPanel({ filter, typeName }: { filter: LeaveReportFilter; typeName: (code: unknown) => string }) {
  const { t, server } = useText();
  const { numbers, locale } = useLocaleSettings();
  const text = useNumberText();
  const value = useQuery({ queryKey: ['hrm', 'leave-liability', filter], queryFn: ({ signal }) => leaveReportsApi.liability(filter, { limit: PAGE, offset: 0 }, signal) });
  if (value.isPending) return <Skeleton lines={3} />;
  if (value.isError) return isDenied(value.error) ? null : <ErrorPanel title={t('lrep.value.error')} message={t('lrep.value.error')} />;
  const { summary, items } = value.data;
  const money = (amount: string, currency: string | null) => (currency ? formatMoney(amount, currency, locale === 'ur' ? 'ur' : 'en', numbers) : formatDecimal(amount, numbers));
  const reason = (item: LeaveValueItem) => (item.reasonKey ? server(item.reasonKey) ?? t('lrep.value.reason.other') : '');
  const units = (item: LeaveValueItem) => item.units.map((u) => `${typeName(u.code)}: ${formatDecimal(u.payable, numbers)} / ${formatDecimal(u.balance, numbers)}`).join('; ');
  return (
    <section className="erp-stack" aria-label={t('lrep.value.title')}>
      <h2 className="erp-h3">{t('lrep.value.title')}</h2>
      <p className="erp-muted">{t('lrep.value.intro')}</p>
      {summary.tooLarge || summary.notAvailable ? <EmptyState title={t(summary.notAvailable ? 'lrep.value.notAvailable' : 'lrep.value.tooLarge')} /> : (
        <>
          <p>{t('lrep.value.counts', { people: text.count(summary.people ?? 0), valued: text.count(summary.valued ?? 0), notPayable: text.count(summary.notPayable ?? 0), cannotValue: text.count(summary.cannotValue ?? 0) })}</p>
          {summary.amountsShown
            ? (summary.totals ?? []).map((tot) => <p key={tot.currencyCode}><strong>{t('lrep.value.total')}: <bdi>{money(tot.amount, tot.currencyCode)}</bdi></strong></p>)
            : <p className="erp-muted" role="note">{t('lrep.value.noAmounts')}</p>}
          {items.length > 0 && (
            <ScrollRegion className="erp-live-scroll" label={t('lrep.value.table')}>
              <table className="erp-table erp-pos-table">
                <caption className="erp-visually-hidden">{t('lrep.value.table')}</caption>
                <thead><tr>{(['person', 'status', 'units', 'value', 'reason'] as const).map((k) => <th key={k} scope="col">{t(`lrep.value.col.${k}` as MessageKey)}</th>)}</tr></thead>
                <tbody>
                  {items.map((item) => (
                    <tr key={item.employmentId}>
                      <td><bdi>{item.employeeNo} {item.name}</bdi></td>
                      <td>{t(`lrep.value.status.${item.status}` as MessageKey)}</td>
                      <td><bdi>{units(item)}</bdi></td>
                      <td>{item.amount === null ? '' : <bdi>{money(item.amount, item.currencyCode)}</bdi>}</td>
                      <td>{reason(item)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
          )}
        </>
      )}
    </section>
  );
}
