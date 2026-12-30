// The person's saved views of a standard HR report (gap part G16, B64; FR-HRM-RPT-03): listed, opened, changed and removed on the report pages. A view is a saved view of the
// list `hrm.report.<code>`; the server lets only its owner change or remove it, and lists the ones shared with a role the person holds.
import { useState } from 'react';
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, Dialog, Link, SelectField, Banner, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { requestJson } from '../../api/client';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import './hr-reports-messages';

export interface ReportViewDefinition { filters?: Record<string, string>; sort?: { field: string; direction: 'asc' | 'desc' } | null; columns?: { field: string }[]; clonedFrom?: string }
export interface ReportView { id: string; name: string; definition: ReportViewDefinition; role: { id: string } | null; mine: boolean; ownerName: string; rowVersion: number }

const listKey = (code: string) => `hrm.report.${code}`;
export const viewsKey = (code: string) => ['hrm', 'hr-reports', 'views', code] as const;
const read = async (code: string, signal?: AbortSignal): Promise<ReportView[]> => {
  const answer = await requestJson<ReportView[]>('GET', `/api/cfg/saved-views?list=${encodeURIComponent(listKey(code))}`, { signal });
  return Array.isArray(answer) ? answer : [];
};

export const updateView = (code: string, view: ReportView, name: string, definition: ReportViewDefinition) =>
  requestJson<ReportView>('PUT', `/api/cfg/saved-views/${encodeURIComponent(view.id)}`, { body: { listKey: listKey(code), name, definition, roleId: view.role?.id ?? null, rowVersion: view.rowVersion } });

export function useReportViews(code: string, enabled: boolean) {
  return useQuery({ queryKey: viewsKey(code), queryFn: ({ signal }) => read(code, signal), enabled, retry: false });
}

/** The chooser above a report: open a view, and change or remove one's own. */
export function ReportViewBar({ code, views, current, onOpen, onChange }: {
  code: string; views: ReportView[]; current: ReportView | null; onOpen: (view: ReportView | null) => void; onChange: (view: ReportView) => void;
}) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const words = useAnswerWords(t('hrRep.views.failed'));
  const change = useChange(words, () => client.invalidateQueries({ queryKey: viewsKey(code) }));
  const [removing, setRemoving] = useState<ReportView | null>(null);
  if (views.length === 0) return null;
  const remove = (view: ReportView) => change.run(
    () => requestJson('DELETE', `/api/cfg/saved-views/${encodeURIComponent(view.id)}?rowVersion=${view.rowVersion}`),
    async () => { toast.success(t('hrRep.views.removed')); setRemoving(null); onOpen(null); await client.invalidateQueries({ queryKey: viewsKey(code) }); });
  return (
    <div className="erp-row erp-wrap">
      <SelectField label={t('hrRep.views.label')} value={current?.id ?? 'standard'}
        options={[{ id: 'standard', label: t('hrRep.views.standard') }, ...views.map((v) => ({ id: v.id, label: v.mine ? v.name : t('hrRep.views.shared', { name: v.name, owner: v.ownerName }) }))]}
        onChange={(id) => onOpen(views.find((v) => v.id === id) ?? null)} />
      {current?.mine && <Button variant="secondary" isDisabled={!writable} onPress={() => onChange(current)}>{t('hrRep.views.change')}</Button>}
      {current?.mine && <Button variant="quiet" isDisabled={!writable} onPress={() => { change.clear(); setRemoving(current); }}>{t('hrRep.views.remove')}</Button>}
      {removing && (
        <Dialog role="alertdialog" title={t('hrRep.views.removeTitle', { name: removing.name })} isOpen onOpenChange={(open) => { if (!open && !change.busy) setRemoving(null); }}
          actions={(close) => (<>
            <Button variant="secondary" isDisabled={change.busy} onPress={close}>{t('hrRep.clone.cancel')}</Button>
            <Button variant="danger" isPending={change.busy} onPress={() => { void remove(removing); }}>{t('hrRep.views.remove')}</Button>
          </>)}>
          {change.problem && <Banner tone="danger">{change.problem}</Banner>}
          <p>{t('hrRep.views.removeBody')}</p>
        </Dialog>
      )}
    </div>
  );
}

/** On the list of reports: the person's saved views, each leading to its report with the view open. */
export function MyReportViews({ codes, names, base }: { codes: readonly string[]; names: (code: string) => string; base: string }) {
  const { t } = useText();
  const answers = useQueries({ queries: codes.map((code) => ({ queryKey: viewsKey(code), queryFn: ({ signal }: { signal?: AbortSignal }) => read(code, signal), retry: false })) });
  const rows = codes.flatMap((code, i) => (answers[i]?.data ?? []).map((view) => ({ code, view })));
  if (rows.length === 0) return null;
  return (
    <section className="erp-stack" aria-label={t('hrRep.views.mine')}>
      <h2 className="erp-h3">{t('hrRep.views.mine')}</h2>
      <ul className="erp-hrd-report-list">
        {rows.map(({ code, view }) => (
          <li key={view.id} className="erp-card erp-hrd-report-card">
            <Link href={`${base}/${code}?view=${view.id}`}><strong><bdi>{view.name}</bdi></strong></Link>
            <span className="erp-muted">{names(code)}</span>
          </li>
        ))}
      </ul>
    </section>
  );
}
