// Keep a standard HR report as the person's own view (slice S1.69d item 20; FR-HRM-RPT-03; R-1580): a name, the columns chosen from the report's own, the filters on screen and an optional sort.
// The view is a saved view of the report (the report builder of this release is the saved view, not a designer); the server keeps only what the report offers. Lazy with its screen.
import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, SelectField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';
import { useQueryClient } from '@tanstack/react-query';
import { useAnswerWords, useChange } from '../../app/answer';
import { updateView, viewsKey, type ReportView } from './hr-report-views';

const NO_SORT = 'none';

/** `view`: a saved view of one's own that is being changed; without it, a new one is made. */
export function CloneDialog({ code, columns, label, filters, view, onOpenChange, onSaved }: {
  code: string; columns: string[]; label: (column: string) => string; filters: Record<string, string>; view?: ReportView | null;
  onOpenChange: (open: boolean) => void; onSaved?: (view: ReportView) => void;
}) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [name, setName] = useState(view?.name ?? '');
  const [chosen, setChosen] = useState<string[]>(() => {
    const kept = view?.definition.columns?.map((c) => c.field).filter((c) => columns.includes(c)) ?? [];
    return kept.length > 0 ? kept : columns;
  });
  const [sort, setSort] = useState(view?.definition.sort?.field ?? NO_SORT);
  const [direction, setDirection] = useState<string>(view?.definition.sort?.direction ?? 'asc');
  const words = useAnswerWords(t('hrRep.views.failed'));
  const change = useChange(words, () => client.invalidateQueries({ queryKey: viewsKey(code) }));
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const save = useMutation({
    mutationFn: () => requestJson<{ id: string }>('POST', `/api/hrm/report-catalogue/hr.${encodeURIComponent(code)}/clone`, {
      body: { name: name.trim(), columns: chosen, filters, ...(sort !== NO_SORT ? { sort: { column: sort, direction } } : {}) },
    }),
    onSuccess: async () => { toast.success(t('hrRep.clone.saved')); await client.invalidateQueries({ queryKey: viewsKey(code) }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (n: string) => { const k = problem?.fieldErrors[n]?.[0]; return k ? server(k) ?? k : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const ready = name.trim() !== '' && chosen.length > 0;
  const store = () => {
    if (!view) { save.mutate(); return; }
    void change.run(
      () => updateView(code, view, name.trim(), { ...view.definition, filters, columns: chosen.map((field) => ({ field })), sort: sort !== NO_SORT && chosen.includes(sort) ? { field: sort, direction: direction === 'desc' ? 'desc' : 'asc' } : null }),
      async (saved) => { toast.success(t('hrRep.clone.saved')); await client.invalidateQueries({ queryKey: viewsKey(code) }); onSaved?.(saved); onOpenChange(false); });
  };
  return (
    <Dialog title={t(view ? 'hrRep.views.changeTitle' : 'hrRep.clone.title')} isOpen onOpenChange={(open) => { if (!change.busy) onOpenChange(open); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('hrRep.clone.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending || change.busy} isDisabled={!writable || !ready} onPress={store}>{t('hrRep.clone.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      <TextField label={t('hrRep.clone.name')} isRequired value={name} onChange={setName} maxLength={80} error={field('name')} />
      <fieldset className="erp-stack">
        <legend>{t('hrRep.clone.columns')}</legend>
        {columns.map((c) => (
          <CheckboxField key={c} label={label(c)} isSelected={chosen.includes(c)} onChange={(on) => setChosen(on ? columns.filter((x) => x === c || chosen.includes(x)) : chosen.filter((x) => x !== c))} />
        ))}
        {field('columns') && <span role="alert">{field('columns')}</span>}
      </fieldset>
      <SelectField label={t('hrRep.clone.sort')} options={[{ id: NO_SORT, label: t('hrRep.clone.sort.none') }, ...chosen.map((c) => ({ id: c, label: label(c) }))]} value={chosen.includes(sort) ? sort : NO_SORT} onChange={setSort} error={field('sort')} />
      {sort !== NO_SORT && chosen.includes(sort) && (
        <SelectField label={t('hrRep.clone.direction')} options={['asc', 'desc'].map((d) => ({ id: d, label: t(`hrRep.clone.direction.${d}` as MessageKey) }))} value={direction} onChange={setDirection} />
      )}
      <p className="erp-muted">{t('hrRep.clone.filters', { count: Object.keys(filters).length })}</p>
    </Dialog>
  );
}
