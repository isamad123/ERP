// The generic registers (slice S1.46a Build items 2 and 4, Q3; FR-HRM-CPL-02): templates choose the columns of a neutral muster roll (attendance) or wage register (a finalized pay run); the runner shows
// the rows exactly as the server allows this person to see them (amounts blank without the salary field class) and the export button makes the file through the export centre. No official layout
// is held here: an official variant replaces the neutral template through a pack.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { complianceApi, type RegisterKind, type Template } from '../../api/compliance';
import { useShell } from '../../shell/context';
import { chosenColumns, REGISTER_KINDS, textIn } from './compliance-model';
import { useDateText, useRefusal } from './compliance-common';

const exportApi: EngineApi = { send: sendText };
const TEMPLATES_KEY = ['hrm', 'compliance', 'templates'] as const;
const PAGE = 100;

export default function RegistersTab() {
  const { t } = useText();
  const { can, writable, activeCompany } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const text = useDateText();
  const [editing, setEditing] = useState<Template | 'new' | null>(null);
  const [running, setRunning] = useState<string>('');
  const list = useQuery({ queryKey: TEMPLATES_KEY, queryFn: ({ signal }) => complianceApi.templates(signal) });
  const retire = useMutation({ mutationFn: (x: Template) => complianceApi.retireTemplate(x.id), onSuccess: async () => { toast.success(t('cpl.reg.retired')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'compliance'] }); }, onError: (e) => toast.error(refusal(e)) });
  const registers = (list.data ?? []).filter((x) => x.kind === 'register' && x.isActive && (!activeCompany || x.companyId === activeCompany.id));
  const items = list.data ?? [];
  return (
    <div className="erp-stack">
      {can('hrm.statutory_return_templates.create') && <div><Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('cpl.reg.add')}</Button></div>}
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && items.length === 0 && <EmptyState title={t('cpl.reg.empty')}>{t('cpl.reg.empty.body')}</EmptyState>}
      {items.length > 0 && (
        <ScrollRegion label={t('cpl.reg.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.reg.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.obl.col.code')}</th><th scope="col">{t('cpl.obl.col.name')}</th><th scope="col">{t('cpl.reg.col.kind')}</th><th scope="col">{t('cpl.reg.col.file')}</th>
              <th scope="col">{t('cpl.reg.col.version')}</th><th scope="col">{t('cpl.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((x) => (
              <tr key={x.id}>
                <td><bdi>{x.code}</bdi></td>
                <td><bdi>{textIn(x.name, text.lang)}</bdi>{x.source === 'pack' ? <> <StatusChip status="pending" label={t('cpl.obl.pack')} /></> : null}{!x.isActive ? <> <StatusChip status="inactive" label={t('cpl.obl.inactive')} /></> : null}</td>
                <td>{x.registerKind ? t(`cpl.kind.${x.registerKind}` as MessageKey) : t(`cpl.templateKind.${x.kind}` as MessageKey)}</td>
                <td><bdi>{x.fileType}</bdi></td>
                <td>{x.versionNo}</td>
                <td className="erp-row erp-wrap">
                  {x.kind === 'register' && x.isActive && can('hrm.compliance_registers.run') && <Button variant="quiet" onPress={() => setRunning(x.id)}>{t('cpl.reg.run')}</Button>}
                  {x.kind === 'register' && x.isActive && can('hrm.statutory_return_templates.update') && <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(x)}>{t('cpl.obl.edit')}</Button>}
                  {x.isActive && can('hrm.statutory_return_templates.delete') && <Button variant="quiet" isDisabled={!writable || retire.isPending} onPress={() => retire.mutate(x)}>{t('cpl.obl.retire')}</Button>}
                </td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {registers.length > 0 && <Runner templates={registers} chosen={running} onChoose={setRunning} />}
      {editing && <TemplateDialog row={editing === 'new' ? null : editing} onOpenChange={(open) => { if (!open) setEditing(null); }} />}
    </div>
  );
}

/** Chooses a register, the month (muster roll) or the pay run (wage register), runs it and offers the export of exactly that. */
function Runner({ templates, chosen, onChoose }: { templates: Template[]; chosen: string; onChoose: (id: string) => void }) {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const text = useDateText();
  const template = templates.find((x) => x.id === chosen) ?? null;
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [payRun, setPayRun] = useState('');
  const [offset, setOffset] = useState(0);
  const kind = template?.registerKind ?? null;
  const runs = useQuery({ queryKey: ['hrm', 'compliance', 'final-runs'], queryFn: ({ signal }) => complianceApi.finalRuns(signal), enabled: kind === 'wage_register' });
  const ready = !!template && (kind === 'muster_roll' ? from !== null : payRun !== '');
  const filter = kind === 'muster_roll' ? { from: from?.toString() } : { payRunId: payRun || undefined };
  const run = useQuery({
    queryKey: ['hrm', 'compliance', 'run', chosen, filter, offset],
    queryFn: ({ signal }) => complianceApi.run(chosen, filter, { limit: PAGE, offset }, signal),
    enabled: ready,
  });
  const columns = run.data?.columns ?? [];
  const exportColumns = columns.map((c) => ({ field: c.field, label: textIn(c.label, text.lang) }));
  return (
    <section className="erp-stack" aria-label={t('cpl.run.title')}>
      <h2>{t('cpl.run.title')}</h2>
      <form className="erp-row erp-wrap" role="search" aria-label={t('cpl.run.filters')} onSubmit={(e) => e.preventDefault()}>
        <SelectField label={t('cpl.run.register')} options={[{ id: '', label: t('cpl.run.choose') }, ...templates.map((x) => ({ id: x.id, label: `${x.code} · ${textIn(x.name, text.lang)}` }))]} value={chosen} onChange={(v) => { onChoose(v); setOffset(0); }} />
        {kind === 'muster_roll' && <DateField label={t('cpl.run.month')} help={t('cpl.run.month.help')} value={from} onChange={(v) => { setFrom(v ? parseDate(v.toString()) : null); setOffset(0); }} />}
        {kind === 'wage_register' && <SelectField label={t('cpl.run.payRun')} options={[{ id: '', label: t('cpl.run.choose') }, ...(runs.data ?? []).filter((r) => r.companyId === template?.companyId).map((r) => ({ id: r.id, label: `${r.runNo} · ${r.status}` }))]} value={payRun} onChange={(v) => { setPayRun(v); setOffset(0); }} />}
        {ready && run.data && can('itg.exports.run') && template && (
          <EngineProvider api={exportApi}>
            <ExportButton source={`hrm.cpl_register.${template.registerKind}`} title={textIn(template.name, text.lang)} companyId={template.companyId} columns={exportColumns}
              query={{ companyId: template.companyId, ...(kind === 'muster_roll' ? { from: from?.toString() } : { payRunId: payRun }) }} />
          </EngineProvider>)}
      </form>
      {!ready && <EmptyState title={t('cpl.run.pick')}>{t(kind === 'wage_register' ? 'cpl.run.pick.wage' : 'cpl.run.pick.muster')}</EmptyState>}
      {ready && run.isPending && <Skeleton lines={5} />}
      {ready && run.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(run.error)} />}
      {run.data && run.data.items.length === 0 && <EmptyState title={t('cpl.run.empty')} />}
      {run.data && run.data.items.length > 0 && (<>
        <ScrollRegion label={t('cpl.run.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.run.region')}</caption>
            <thead><tr>{columns.map((c) => <th key={c.field} scope="col">{textIn(c.label, text.lang)}</th>)}</tr></thead>
            <tbody>{run.data.items.map((row, i) => (
              <tr key={i}>{columns.map((c) => <td key={c.field}><bdi>{row[c.field] ?? ''}</bdi></td>)}</tr>))}
            </tbody>
          </table>
        </ScrollRegion>
        <div className="erp-row">
          <Button variant="quiet" isDisabled={offset === 0} onPress={() => setOffset(Math.max(0, offset - PAGE))}>{t('cpl.run.prev')}</Button>
          <Button variant="quiet" isDisabled={!run.data.more} onPress={() => setOffset(run.data.next ?? offset + PAGE)}>{t('cpl.run.next')}</Button>
        </div>
      </>)}
    </section>
  );
}

function TemplateDialog({ row, onOpenChange }: { row: Template | null; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [company, setCompany] = useState(row?.companyId ?? activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [code, setCode] = useState(row?.code ?? '');
  const [nameEn, setNameEn] = useState(row?.name.en ?? '');
  const [nameUr, setNameUr] = useState(row?.name.ur ?? '');
  const [kind, setKind] = useState<RegisterKind>(row?.registerKind ?? 'muster_roll');
  const [fileType, setFileType] = useState<'csv' | 'xlsx'>(row?.fileType === 'xlsx' ? 'xlsx' : 'csv');
  const [order, setOrder] = useState<string[]>((row?.layout.columns ?? []).map((c) => c.field));
  const [labels, setLabels] = useState<Record<string, { en: string; ur: string }>>(Object.fromEntries((row?.layout.columns ?? []).map((c) => [c.field, { en: c.label.en ?? '', ur: c.label.ur ?? '' }])));
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const catalogue = useQuery({ queryKey: ['hrm', 'compliance', 'catalogue', company], queryFn: ({ signal }) => complianceApi.catalogue(company, signal) });
  const available = catalogue.data?.registers.find((r) => r.kind === kind)?.columns ?? [];
  const toggle = (field: string, on: boolean) => {
    setOrder((o) => (on ? [...o, field] : o.filter((f) => f !== field)));
    if (on) setLabels((l) => ({ ...l, [field]: l[field] ?? { en: field.startsWith('component:') ? field.slice(10) : field, ur: '' } }));
  };
  const move = (field: string, by: number) => setOrder((o) => { const i = o.indexOf(field); const j = i + by; if (i < 0 || j < 0 || j >= o.length) return o; const next = [...o]; next[i] = o[j] as string; next[j] = field; return next; });
  const save = useMutation({
    mutationFn: () => {
      const body = { name: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, registerKind: kind, fileType, layout: { columns: chosenColumns(available, labels, order) } };
      return row ? complianceApi.changeTemplate(row.id, { ...body, rowVersion: row.rowVersion }) : complianceApi.createTemplate({ ...body, companyId: company, code: code.trim() });
    },
    onSuccess: async () => { toast.success(t('cpl.reg.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'compliance'] }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t(row ? 'cpl.reg.form.edit' : 'cpl.reg.form.add')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('cpl.dialog.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || nameEn.trim() === '' || (!row && code.trim() === '') || order.length === 0} onPress={() => save.mutate()}>{t('cpl.obl.form.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {!row && me.companies.length > 1 && <SelectField label={t('cpl.obl.form.company')} options={me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }))} value={company} onChange={setCompany} error={field('companyId')} />}
      {!row && <TextField label={t('cpl.obl.form.code')} isCode isRequired value={code} onChange={setCode} maxLength={40} error={field('code')} />}
      <TextField label={t('cpl.obl.form.nameEn')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} error={field('name')} />
      <TextField label={t('cpl.obl.form.nameUr')} value={nameUr} onChange={setNameUr} maxLength={200} />
      <SelectField label={t('cpl.reg.form.kind')} options={REGISTER_KINDS.map((k) => ({ id: k, label: t(`cpl.kind.${k}` as MessageKey) }))} value={kind} onChange={(v) => { setKind(v as RegisterKind); setOrder([]); }} error={field('registerKind')} />
      <SelectField label={t('cpl.reg.form.file')} options={[{ id: 'csv', label: 'CSV' }, { id: 'xlsx', label: 'Excel' }]} value={fileType} onChange={(v) => setFileType(v === 'xlsx' ? 'xlsx' : 'csv')} error={field('fileType')} />
      <fieldset className="erp-cpl-columns">
        <legend>{t('cpl.reg.form.columns')}</legend>
        {field('layout') && <span className="erp-error" role="alert">{field('layout')}</span>}
        {catalogue.isPending && <Skeleton lines={2} />}
        {available.map((f) => <CheckboxField key={f} label={f} isSelected={order.includes(f)} onChange={(on) => toggle(f, on)} />)}
      </fieldset>
      {order.length > 0 && (
        <fieldset className="erp-cpl-columns">
          <legend>{t('cpl.reg.form.labels')}</legend>
          {order.map((f, i) => (
            <div key={f} className="erp-card erp-stack" role="group" aria-label={f}>
              <TextField label={t('cpl.reg.form.labelEn', { field: f })} value={labels[f]?.en ?? ''} onChange={(v) => setLabels((l) => ({ ...l, [f]: { en: v, ur: l[f]?.ur ?? '' } }))} maxLength={100} />
              <TextField label={t('cpl.reg.form.labelUr', { field: f })} value={labels[f]?.ur ?? ''} onChange={(v) => setLabels((l) => ({ ...l, [f]: { en: l[f]?.en ?? '', ur: v } }))} maxLength={100} />
              <div className="erp-row">
                <Button variant="quiet" isDisabled={i === 0} onPress={() => move(f, -1)}>{t('cpl.reg.form.up', { field: f })}</Button>
                <Button variant="quiet" isDisabled={i === order.length - 1} onPress={() => move(f, 1)}>{t('cpl.reg.form.down', { field: f })}</Button>
              </div>
            </div>))}
        </fieldset>)}
    </Dialog>
  );
}
