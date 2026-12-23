// Keep a standard HR report as the person's own view (slice S1.69d item 20; FR-HRM-RPT-03; R-1580): a name, the columns chosen from the report's own, the filters on screen and an optional sort.
// The view is a saved view of the report (the report builder of this release is the saved view, not a designer); the server keeps only what the report offers. Lazy with its screen.
import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, SelectField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { useShell } from '../../shell/context';
import { useRefusal } from './requests-forms';

const NO_SORT = 'none';

export function CloneDialog({ code, columns, label, filters, onOpenChange }: {
  code: string; columns: string[]; label: (column: string) => string; filters: Record<string, string>; onOpenChange: (open: boolean) => void;
}) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const [name, setName] = useState('');
  const [chosen, setChosen] = useState<string[]>(columns);
  const [sort, setSort] = useState(NO_SORT);
  const [direction, setDirection] = useState('asc');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const save = useMutation({
    mutationFn: () => requestJson<{ id: string }>('POST', `/api/hrm/report-catalogue/hr.${encodeURIComponent(code)}/clone`, {
      body: { name: name.trim(), columns: chosen, filters, ...(sort !== NO_SORT ? { sort: { column: sort, direction } } : {}) },
    }),
    onSuccess: () => { toast.success(t('hrRep.clone.saved')); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (n: string) => { const k = problem?.fieldErrors[n]?.[0]; return k ? server(k) ?? k : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const ready = name.trim() !== '' && chosen.length > 0;
  return (
    <Dialog title={t('hrRep.clone.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('hrRep.clone.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || !ready} onPress={() => save.mutate()}>{t('hrRep.clone.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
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
