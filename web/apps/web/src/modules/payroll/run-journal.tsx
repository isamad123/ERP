// The journal section of a finalized pay run (slice S1.45; FR-XM-27): the accounting events the run raised, the preview of their journal lines with the unmapped worklist, and
// "Export journal and mark posted". The server decides whether the run may be posted; the page shows its answer and refreshes the run afterwards.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, Skeleton, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { journalApi, type JournalExport } from '../../api/journals';
import { useShell } from '../../shell/context';
import { ExportResult, PreviewPanel, isDenied, useJournalCodes, useJournalDate, useJournalMoney, useJournalRefusal } from './journals-support';
import './journals-messages';

/** Statuses of a run whose accounting events exist (the run is finalized). */
export const JOURNAL_STATUSES = ['locked', 'paid', 'posted', 'closed'];

export function RunJournal({ runId, currency, refresh }: { runId: string; currency: string; refresh: () => Promise<unknown> }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const codes = useJournalCodes();
  const money = useJournalMoney();
  const day = useJournalDate();
  const refusal = useJournalRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const [made, setMade] = useState<{ item: JournalExport; posted: boolean } | null>(null);
  const key = ['hrm', 'journals', 'run', runId];
  const journal = useQuery({ queryKey: key, queryFn: ({ signal }) => journalApi.run(runId, signal) });
  const exporting = useMutation({
    mutationFn: (format: string) => journalApi.exportRun(runId, format),
    onSuccess: async (answer) => {
      setProblem(null);
      setMade({ item: answer.export, posted: answer.posted });
      toast.success(t(answer.posted ? 'jrn.run.done.posted' : 'jrn.export.done'));
      await queryClient.invalidateQueries({ queryKey: key });
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'journals'] });
      await refresh();
    },
    onError: async (e) => { setProblem(refusal(e)); await queryClient.invalidateQueries({ queryKey: key }); },
  });
  let body;
  if (journal.isPending) body = <><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('jrn.loading')}</span></>;
  else if (journal.isError) {
    body = (
      <ErrorPanel message={isDenied(journal.error) ? t('jrn.denied') : t('jrn.error')} reference={journal.error instanceof ApiProblem ? journal.error.reference : null}
        action={isDenied(journal.error) ? undefined : <Button variant="secondary" onPress={() => { void journal.refetch(); }}>{t('jrn.retry')}</Button>} />
    );
  } else {
    const { events, preview, formats } = journal.data;
    body = (
      <>
        {made && <ExportResult item={made.item} canDownload={can('hrm.pay.journal.export')} />}
        {problem && <Banner tone="danger">{problem}</Banner>}
        {events.length === 0 ? <EmptyState title={t('jrn.run.empty')} /> : (
          <ul className="erp-stack">
            {events.map((e) => (
              <li key={e.id}>{t('jrn.run.event', { reference: e.reference, source: codes.source(e.sourceType), date: day(e.date), total: money(e.total, e.currency), state: t(e.exportId ? 'jrn.run.state.exported' : 'jrn.run.state.waiting') })}</li>
            ))}
          </ul>
        )}
        {preview && (
          <PreviewPanel preview={preview} currency={events[0]?.currency ?? currency} formats={formats} canExport={writable && can('hrm.pay.journal.export')}
            busy={exporting.isPending} exportLabel={t('jrn.run.export')} onExport={(format) => exporting.mutate(format)} />
        )}
      </>
    );
  }
  return (
    <section aria-label={t('jrn.run.title')} className="erp-stack">
      <h2 className="erp-h3">{t('jrn.run.title')}</h2>
      {body}
    </section>
  );
}
