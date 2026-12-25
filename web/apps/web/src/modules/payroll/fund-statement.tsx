// The statement of one provident fund account (slice S1.44b Build item 5; FR-HRM-CMP-04, GHR-06): opening, the entries of the range, the totals by kind and the closing balance, as the server's numbers.
// A reader without the salary class gets the account and no figure; the document is the company's statement template in the person's language. Shared by HR's screen and the person's own.
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { fundApi, type FundAccount } from '../../api/fund';
import { openBlob, useRefusal, useShown } from './fund-common';
import { useState } from 'react';
import './runs.css';

export function StatementDialog({ account }: { account: FundAccount }) {
  const { t } = useText();
  return (
    <Dialog title={t('fnd.statement.title')} trigger={<Button variant="secondary">{t('fnd.statement.open')}</Button>} actions={(close) => <Button variant="primary" onPress={close}>{t('fnd.close')}</Button>}>
      <Statement account={account} />
    </Dialog>
  );
}

function Statement({ account }: { account: FundAccount }) {
  const { t } = useText();
  const shown = useShown();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const query = useQuery({ queryKey: ['hrm', 'fund-statement', account.id], queryFn: ({ signal }) => fundApi.statement(account.id, signal) });
  const download = async (language: string) => {
    setProblem(null);
    try { openBlob(await fundApi.statementFile(account.id, language)); } catch (e) { setProblem(refusal(e)); }
  };
  if (query.isPending) return <><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></>;
  if (query.isError) return <ErrorPanel message={query.error instanceof ApiProblem && query.error.status === 403 ? t('fnd.denied') : t('fnd.error')} reference={query.error instanceof ApiProblem ? query.error.reference : null} />;
  const s = query.data;
  return (
    <div className="erp-stack">
      <p>{s.employeeNo} · {s.name} · {s.schemeCode}</p>
      <p className="erp-muted">{shown.day(s.from)} – {shown.day(s.to)}</p>
      {!s.moneyVisible ? <Banner tone="info">{t('fnd.hidden')}</Banner> : (
        <>
          <dl className="erp-run-facts">
            <dt>{t('fnd.statement.opening')}</dt><dd>{shown.money(s.opening, s.currencyCode)}</dd>
            <dt>{t('fnd.statement.closing')}</dt><dd>{shown.money(s.closing, s.currencyCode)}</dd>
          </dl>
          <ScrollRegion label={t('fnd.statement.entries')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('fnd.statement.entries')}</caption>
              <thead><tr><th scope="col">{t('fnd.col.date')}</th><th scope="col">{t('fnd.col.entry')}</th><th scope="col">{t('fnd.col.amount')}</th><th scope="col">{t('fnd.col.reference')}</th></tr></thead>
              <tbody>
                {s.entries.map((e) => (
                  <tr key={e.id}><th scope="row">{shown.day(e.date)}</th><td>{t(`fnd.kind.${e.kind}` as MessageKey)}</td><td>{shown.money(e.amount, s.currencyCode)}</td><td>{e.reference ?? ''}</td></tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          <ScrollRegion label={t('fnd.statement.totals')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('fnd.statement.totals')}</caption>
              <thead><tr><th scope="col">{t('fnd.col.entry')}</th><th scope="col">{t('fnd.col.amount')}</th></tr></thead>
              <tbody>{s.totals.map((x) => <tr key={x.kind}><th scope="row">{t(`fnd.kind.${x.kind}` as MessageKey)}</th><td>{shown.money(x.amount, s.currencyCode)}</td></tr>)}</tbody>
            </table>
          </ScrollRegion>
          <div className="erp-row">
            <Button variant="secondary" onPress={() => { void download('en'); }}>{t('fnd.statement.pdfEn')}</Button>
            <Button variant="secondary" onPress={() => { void download('ur'); }}>{t('fnd.statement.pdfUr')}</Button>
          </div>
        </>
      )}
      {problem && <Banner tone="danger">{problem}</Banner>}
    </div>
  );
}
