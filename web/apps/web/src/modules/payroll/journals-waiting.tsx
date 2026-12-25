// The waiting tab of the payroll journals (slice S1.45): accounting events not yet exported, a choice of events, the preview of the journal lines they would write and the export.
// The server decides what is exportable (unmapped items, balance); this screen shows its answer and never assumes.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, ScrollRegion, Skeleton, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { journalApi, type JournalExport } from '../../api/journals';
import { useShell } from '../../shell/context';
import { ExportResult, PreviewPanel, isDenied, useCount, useJournalCodes, useJournalDate, useJournalMoney, useJournalRefusal } from './journals-support';
import './journals-messages';

export function WaitingTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const codes = useJournalCodes();
  const money = useJournalMoney();
  const day = useJournalDate();
  const count = useCount();
  const refusal = useJournalRefusal();
  const [selected, setSelected] = useState<string[]>([]);
  const [problem, setProblem] = useState<string | null>(null);
  const [made, setMade] = useState<JournalExport | null>(null);
  const waiting = useQuery({ queryKey: ['hrm', 'journals', 'waiting', companyId], queryFn: ({ signal }) => journalApi.waiting(companyId, signal) });
  const ids = [...selected].sort();
  const preview = useQuery({
    queryKey: ['hrm', 'journals', 'preview', companyId, ids],
    queryFn: ({ signal }) => journalApi.preview(companyId, ids, signal),
    enabled: ids.length > 0,
  });
  const refreshed = () => Promise.all([
    queryClient.invalidateQueries({ queryKey: ['hrm', 'journals', 'waiting', companyId] }),
    queryClient.invalidateQueries({ queryKey: ['hrm', 'journals', 'exports', companyId] }),
  ]);
  const exporting = useMutation({
    mutationFn: (format: string) => journalApi.export(companyId, ids, format),
    onSuccess: async (item) => { setProblem(null); setMade(item); setSelected([]); toast.success(t('jrn.export.done')); await refreshed(); },
    onError: async (e) => {
      setProblem(refusal(e));
      // An incomplete journal: the preview shows what is unmapped (the refusal's own list is not carried by the client).
      if (e instanceof ApiProblem && e.status === 409) await preview.refetch();
    },
  });

  if (waiting.isPending) return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('jrn.loading')}</span></>;
  if (waiting.isError) {
    return (
      <ErrorPanel message={isDenied(waiting.error) ? t('jrn.denied') : t('jrn.error')} reference={waiting.error instanceof ApiProblem ? waiting.error.reference : null}
        action={isDenied(waiting.error) ? undefined : <Button variant="secondary" onPress={() => { void waiting.refetch(); }}>{t('jrn.retry')}</Button>} />
    );
  }
  const events = waiting.data.events;
  const formats = waiting.data.formats;
  const chosen = events.filter((e) => selected.includes(e.id));
  const currency = chosen[0]?.currency ?? '';
  const toggle = (id: string, on: boolean) => { setMade(null); setSelected((cur) => (on ? [...cur, id] : cur.filter((x) => x !== id))); };
  const all = events.length > 0 && events.every((e) => selected.includes(e.id));
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('jrn.waiting.help')}</p>
      {made && <ExportResult item={made} canDownload={can('hrm.pay.journal.export')} />}
      {events.length === 0 ? <EmptyState title={t('jrn.waiting.empty')} /> : (
        <>
          <CheckboxField label={t('jrn.waiting.selectAll')} isSelected={all} onChange={(on) => { setMade(null); setSelected(on ? events.map((e) => e.id) : []); }} />
          <ScrollRegion label={t('jrn.waiting.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('jrn.waiting.table')}</caption>
              <thead>
                <tr>
                  <th scope="col">{t('jrn.col.reference')}</th><th scope="col">{t('jrn.col.source')}</th><th scope="col">{t('jrn.col.date')}</th>
                  <th scope="col">{t('jrn.col.currency')}</th><th scope="col">{t('jrn.col.total')}</th><th scope="col">{t('jrn.col.version')}</th>
                </tr>
              </thead>
              <tbody>
                {events.map((e) => (
                  <tr key={e.id}>
                    <td><CheckboxField label={e.reference} isSelected={selected.includes(e.id)} onChange={(on) => toggle(e.id, on)} /></td>
                    <td>{codes.source(e.sourceType)}</td>
                    <td>{day(e.date)}</td>
                    <td><bdi>{e.currency}</bdi></td>
                    <td>{money(e.total, e.currency)}</td>
                    <td>{count(e.version)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        </>
      )}
      {problem && <Banner tone="danger">{problem}</Banner>}
      {ids.length === 0 && events.length > 0 && <p className="erp-muted" role="status">{t('jrn.preview.pick')}</p>}
      {ids.length > 0 && preview.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('jrn.preview.loading')}</span></>}
      {ids.length > 0 && preview.isError && (
        <ErrorPanel message={isDenied(preview.error) ? t('jrn.denied') : t('jrn.preview.error')} reference={preview.error instanceof ApiProblem ? preview.error.reference : null}
          action={isDenied(preview.error) ? undefined : <Button variant="secondary" onPress={() => { void preview.refetch(); }}>{t('jrn.retry')}</Button>} />
      )}
      {ids.length > 0 && preview.isSuccess && (
        <PreviewPanel preview={preview.data} currency={currency} formats={formats} canExport={writable && can('hrm.pay.journal.export')}
          busy={exporting.isPending} exportLabel={t('jrn.export.button')} onExport={(format) => exporting.mutate(format)} />
      )}
    </div>
  );
}
