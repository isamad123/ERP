// My provident fund (slice S1.44b Build item 5; FR-HRM-CMP-04, GHR-06): the signed-in person's own accounts with the balance and the statement. Only their own accounts are ever asked for;
// the server decides what else they may see (nobody sees another person's account) and shows no figure to a person without the salary class.
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { fundApi } from '../../api/fund';
import { useShown } from './fund-common';
import { StatementDialog } from './fund-statement';
import './runs.css';

export default function MyFundScreen() {
  const { t } = useText();
  const shown = useShown();
  useDocumentTitle(t('fnd.my.title'));
  const mine = useQuery({ queryKey: ['hrm', 'my-fund'], queryFn: ({ signal }) => fundApi.mine(signal) });
  if (mine.isPending) return <div className="erp-page"><PageHeader title={t('fnd.my.title')} /><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></div>;
  if (mine.isError) {
    const denied = mine.error instanceof ApiProblem && mine.error.status === 403;
    return <div className="erp-page"><PageHeader title={t('fnd.my.title')} /><ErrorPanel message={denied ? t('fnd.denied') : t('fnd.error')} reference={mine.error instanceof ApiProblem ? mine.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void mine.refetch(); }}>{t('fnd.retry')}</Button>} /></div>;
  }
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('fnd.my.title')} description={t('fnd.my.description')} />
      {mine.data.accounts.length === 0 ? <EmptyState title={t('fnd.my.empty')} /> : (
        <ScrollRegion label={t('fnd.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('fnd.table')}</caption>
            <thead><tr><th scope="col">{t('fnd.col.scheme')}</th><th scope="col">{t('fnd.col.opened')}</th><th scope="col">{t('fnd.col.status')}</th><th scope="col">{t('fnd.col.balance')}</th><th scope="col">{t('fnd.col.actions')}</th></tr></thead>
            <tbody>
              {mine.data.accounts.map((a) => (
                <tr key={a.id}>
                  <th scope="row">{a.schemeCode}</th><td>{shown.day(a.openedOn)}</td><td>{t(`fnd.status.${a.status}` as MessageKey)}</td>
                  <td>{a.balance === undefined ? t('fnd.hiddenShort') : shown.money(a.balance, a.currencyCode)}</td>
                  <td><StatementDialog account={a} /></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}
