// What HR did to single installments of a loan, and why (slice S1.100 item 3; FR-HRM-LON-04; R-3144): held, released or moved, when, by whom and the reason. The server says with the loan whether this person
// may read it (`adjustmentNames`); without that nothing is shown and nothing hints that there would be something.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, ScrollRegion, Skeleton } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { loansApi, type LoanDetail } from '../../api/loans';
import { useShell } from '../../shell/context';
import './loans-messages';

export function LoanAdjustments({ d }: { d: LoanDetail }) {
  const { t, server } = useText();
  const { me } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const names = d.adjustmentNames;
  const list = useQuery({ queryKey: ['hrm', 'loans', d.id, 'adjustments'], queryFn: ({ signal }) => loansApi.adjustments(d.id, signal), enabled: !!names, retry: false });
  if (!names) return null;
  const day = (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers);
  const period = (id: string | null | undefined) => { const p = names.periods.find((x) => x.id === id); return p ? `${day(p.start)} – ${day(p.end)}` : ''; };
  const who = (id: string | undefined) => (id === undefined ? '' : id === me.userId ? t('loan.adjusted.me') : names.people.find((p) => p.userId === id)?.employeeNo ?? t('loan.adjusted.noNumber'));
  const seq = (id: string) => { const s = d.schedule.find((x) => x.id === id); return s ? formatInteger(s.seq, numbers) : ''; };
  const rows = list.data;
  return (
    <>
      <h2>{t('loan.adjusted.title')}</h2>
      {list.isPending && <Skeleton lines={2} />}
      {list.isError && (
        <Banner tone="warning" action={<div><Button isPending={list.isFetching} onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button></div>}>
          {list.error instanceof ApiProblem && list.error.status !== 0 ? server(list.error.key) ?? (list.error.status < 500 ? t('loan.error.refused', { code: list.error.key }) : t('loan.error.generic')) : t('loan.error.network')}
        </Banner>
      )}
      {rows && (rows.length === 0 ? <p className="erp-muted" role="status">{t('loan.adjusted.none')}</p> : (
        <ScrollRegion label={t('loan.adjusted.title')}>
          <table className="erp-table erp-loan-table">
            <caption className="erp-visually-hidden">{t('loan.adjusted.title')}</caption>
            <thead><tr>
              <th scope="col">{t('loan.adjusted.when')}</th><th scope="col">{t('loan.adjusted.installment')}</th><th scope="col">{t('loan.adjusted.what')}</th><th scope="col">{t('loan.adjust.reason')}</th><th scope="col">{t('loan.adjusted.by')}</th>
            </tr></thead>
            <tbody>{rows.map((r) => (
              <tr key={r.id}>
                <td>{formatDateTime(r.createdAt, lang, timeZone, numbers)}</td><td>{seq(r.installmentId)}</td>
                <td>{t(`loan.adjusted.${r.action}` as MessageKey, { from: period(r.fromPeriodId), to: period(r.toPeriodId) })}</td>
                <td>{r.reason == null ? <span className="erp-muted">{t('loan.adjusted.hidden')}</span> : <bdi>{r.reason}</bdi>}</td><td><bdi>{who(r.createdBy)}</bdi></td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </>
  );
}
