// The export history tab of the payroll journals (slice S1.45): every export of the company with its checksum, and the download of each file.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, useToast } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { journalApi, type JournalExport } from '../../api/journals';
import { useShell } from '../../shell/context';
import { isDenied, useCount, useJournalDate, useJournalMoney, useJournalRefusal } from './journals-support';
import './journals-messages';

const LIMIT = 100;

export function HistoryTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const { can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const money = useJournalMoney();
  const day = useJournalDate();
  const count = useCount();
  const refusal = useJournalRefusal();
  const [busy, setBusy] = useState<string | null>(null);
  const history = useQuery({ queryKey: ['hrm', 'journals', 'exports', companyId], queryFn: ({ signal }) => journalApi.exports(companyId, LIMIT, signal) });
  if (history.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('jrn.loading')}</span></>;
  if (history.isError) {
    return (
      <ErrorPanel message={isDenied(history.error) ? t('jrn.denied') : t('jrn.error')} reference={history.error instanceof ApiProblem ? history.error.reference : null}
        action={isDenied(history.error) ? undefined : <Button variant="secondary" onPress={() => { void history.refetch(); }}>{t('jrn.retry')}</Button>} />
    );
  }
  const items = history.data.items;
  if (items.length === 0) return <EmptyState title={t('jrn.history.empty')} />;
  const download = async (item: JournalExport) => {
    setBusy(item.id);
    try { await journalApi.download(item); } catch (e) { toast.error(refusal(e)); } finally { setBusy(null); }
  };
  const when = (at: string) => formatDateTime(at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('jrn.history.help')}</p>
      <ScrollRegion label={t('jrn.history.table')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('jrn.history.table')}</caption>
          <thead>
            <tr>
              <th scope="col">{t('jrn.col.format')}</th><th scope="col">{t('jrn.col.period')}</th><th scope="col">{t('jrn.col.events')}</th><th scope="col">{t('jrn.col.lines')}</th>
              <th scope="col">{t('jrn.col.total')}</th><th scope="col">{t('jrn.col.checksum')}</th><th scope="col">{t('jrn.col.by')}</th><th scope="col">{t('jrn.col.when')}</th>
              <th scope="col"><span className="erp-visually-hidden">{t('jrn.col.file')}</span></th>
            </tr>
          </thead>
          <tbody>
            {items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{x.format}</bdi></td>
                <td>{day(x.periodFrom)} – {day(x.periodTo)}</td>
                <td>{count(x.eventCount)}</td>
                <td>{count(x.lineCount)}</td>
                <td>{money(x.totalDebit, x.currency)}</td>
                <td><bdi>{x.checksum.slice(0, 16)}</bdi></td>
                <td><bdi>{x.createdBy}</bdi></td>
                <td>{when(x.createdAt)}</td>
                <td>{can('hrm.pay.journal.export') && <Button variant="secondary" isPending={busy === x.id} aria-label={t('jrn.download.aria', { checksum: x.checksum.slice(0, 8) })} onPress={() => { void download(x); }}>{t('jrn.download')}</Button>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </div>
  );
}
