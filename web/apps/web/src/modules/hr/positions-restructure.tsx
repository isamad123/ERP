// Reorganisations (slice S1.73a instalment 2; FR-HRM-POS-05, R-959; gap part G16, B13): a plan of several steps, each filled in with ordinary fields (positions, units and people are chosen,
// never typed), and its effect shown as lists with names. Every write goes through the service, which checks rights, scope and the approval again; an approval fixes who is moved (R-1350).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, SelectField, Skeleton, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { restructureSteps } from '@erp/generated/api/hrm';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { everyPage } from '../../api/every-page';
import { positionsApi, type PositionRow } from '../../api/positions';
import { posTools, type Row } from '../../api/postools';
import { useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import { RecordPicker } from '../organization/org-record-picker';
import { CatalogueSelect, EmployeePicker, IsoDateField, personName, useCompanyOptions } from './employee-pickers';
import './positions-tools-messages';

type Kind = 'move' | 'merge' | 'split' | 'reassign';
export interface Part { code: string; title: string; orgUnitId: string; budgetedFte: string; holders: string[] }
export interface Draft {
  kind: Kind; position: string; orgUnitId: string; reportsTo: string; clearReportsTo: boolean; moveHolders: boolean;
  from: string; into: string; addBudget: boolean; remainingFte: string; parts: Part[]; to: string; people: Option[];
}
export interface Step { kind: string; plan: Record<string, unknown> }

const KINDS: Kind[] = ['move', 'merge', 'split', 'reassign'];
const FTE = /^\d{1,6}(\.\d{1,4})?$/;
const noPart = (): Part => ({ code: '', title: '', orgUnitId: '', budgetedFte: '1', holders: [] });
export const emptyStep = (): Draft => ({ kind: 'move', position: '', orgUnitId: '', reportsTo: '', clearReportsTo: false, moveHolders: true, from: '', into: '', addBudget: true, remainingFte: '0', parts: [noPart()], to: '', people: [] });

const text = (v: unknown) => (typeof v === 'string' ? v : '');
const list = (v: unknown) => (Array.isArray(v) ? v : []);

/** A stored plan back in the fields; `name` gives a chosen person's label. */
export function draftOf(step: Step, name: (id: string) => string): Draft {
  const p = step.plan;
  return {
    ...emptyStep(), kind: step.kind as Kind, position: text(p.position), orgUnitId: text(p.orgUnitId), reportsTo: text(p.reportsToPosition), clearReportsTo: p.clearReportsTo === true,
    moveHolders: p.moveHolders === true, from: text(p.from), into: text(p.into), addBudget: p.addBudget === true, remainingFte: p.remainingFte === undefined ? '0' : String(p.remainingFte), to: text(p.to),
    people: list(p.employmentIds).map((id) => ({ id: String(id), label: name(String(id)) })),
    parts: list(p.parts).length === 0 ? [noPart()] : (list(p.parts) as Record<string, unknown>[]).map((x) => ({ code: text(x.code), title: text(x.title), orgUnitId: text(x.orgUnitId), budgetedFte: String(x.budgetedFte ?? ''), holders: list(x.holders).map(String) })),
  };
}

/** The plan as the server reads it, or null while something needed is missing. */
export function stepOf(d: Draft): Step | null {
  if (d.kind === 'move') {
    if (!d.position || (!d.orgUnitId && !d.reportsTo && !d.clearReportsTo)) return null;
    return { kind: d.kind, plan: { position: d.position, ...(d.orgUnitId ? { orgUnitId: d.orgUnitId } : {}), ...(d.clearReportsTo ? { clearReportsTo: true } : d.reportsTo ? { reportsToPosition: d.reportsTo } : {}), moveHolders: d.moveHolders } };
  }
  if (d.kind === 'merge') return d.from && d.into && d.from !== d.into ? { kind: d.kind, plan: { from: d.from, into: d.into, addBudget: d.addBudget } } : null;
  if (d.kind === 'reassign') return d.to && d.people.length > 0 ? { kind: d.kind, plan: { to: d.to, employmentIds: d.people.map((x) => x.id), ...(d.orgUnitId ? { orgUnitId: d.orgUnitId } : {}) } } : null;
  if (!d.from || !FTE.test(d.remainingFte) || d.parts.length === 0 || d.parts.some((x) => !x.code.trim() || !FTE.test(x.budgetedFte))) return null;
  return {
    kind: d.kind,
    plan: {
      from: d.from, remainingFte: Number(d.remainingFte),
      parts: d.parts.map((x) => ({ code: x.code.trim(), ...(x.title.trim() ? { title: x.title.trim() } : {}), ...(x.orgUnitId ? { orgUnitId: x.orgUnitId } : {}), budgetedFte: Number(x.budgetedFte), holders: x.holders })),
    },
  };
}

interface Impact {
  positions: { code: string; title: string; budgetBefore: number | null; filledBefore: number | null; budgetAfter: number | null; filledAfter: number | null; closed: boolean; isNew: boolean }[];
  brokenLines: { position: string; reportsTo: string }[]; endedWithPeople: { position: string; people: string[] }[]; overBudget: string[];
  problems: { step: number; error: string; subject: string | null }[]; canPublish: boolean;
}

const names = (ids: string[], signal?: AbortSignal) => (ids.length === 0 ? Promise.resolve(new Map<string, string>())
  : employeesApi.byIds(ids, signal).then((page) => new Map(page.items.map((r) => [r.id, personName(r) || r.employeeNo] as const))));

export default function Restructures() {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const { activeCompany, writable, can } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const [name, setName] = useState('');
  const [date, setDate] = useState(() => new Date().toISOString().slice(0, 10));
  const [reasonCode, setReasonCode] = useState('');
  const [open, setOpen] = useState<string | null>(() => linked('restructure'));
  const [problem, setProblem] = useState<string | null>(null);
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, enabled: can('hrm.restructures.create', activeCompany?.id) });
  const rows = useQuery({ queryKey: ['ptl', '/api/hrm/restructures'], queryFn: ({ signal }) => posTools.list('/api/hrm/restructures', signal) });
  const refused = (e: unknown) => (e instanceof ApiProblem ? t('ptl.refused', { reason: server(Object.values(e.fieldErrors)[0]?.[0] ?? e.errors[0] ?? e.key) ?? '' }) : t('ptl.loadError'));
  const act = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => fn(),
    onSuccess: () => { setProblem(null); toast.success(t('ptl.done')); },
    onError: (e) => setProblem(refused(e)),
    onSettled: () => client.invalidateQueries({ queryKey: ['ptl'] }),
  });
  const day = (d: unknown) => (typeof d === 'string' ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  const status = (s: unknown) => t(`ptl.rs.status.${String(s)}` as MessageKey);
  const chosen = rows.data?.items.find((r) => r.id === open);
  return (
    <section className="erp-stack">
      <p>{t('ptl.rs.description')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <form className="erp-row erp-wrap" aria-label={t('ptl.rs.new')} onSubmit={(e) => {
        e.preventDefault();
        if (activeCompany) act.mutate(() => posTools.createRestructure({ companyId: activeCompany.id, name, effectiveDate: date, reasonCode }).then((r) => { setOpen(r.id); setName(''); }));
      }}>
        <TextField label={t('ptl.name')} value={name} onChange={setName} isRequired />
        <IsoDateField label={t('ptl.date')} value={date} onChange={setDate} isRequired />
        <CatalogueSelect label={t('ptl.reason')} isRequired items={catalogue.data?.kinds.find((k) => k.code === 'transfer')?.reasons ?? []} value={reasonCode} onChange={setReasonCode} />
        <Button type="submit" variant="primary" isPending={act.isPending} isDisabled={!activeCompany || !writable || !name || !date || !reasonCode}>{t('ptl.create')}</Button>
      </form>
      {rows.isPending && <Skeleton lines={4} />}
      {rows.isError && <Banner tone="danger">{t('ptl.loadError')}</Banner>}
      {rows.data?.items.length === 0 && <EmptyState title={t('ptl.empty')} />}
      {(rows.data?.items.length ?? 0) > 0 && (
        <table className="erp-table erp-table-stack">
          <thead><tr><th scope="col">{t('ptl.name')}</th><th scope="col">{t('ptl.date')}</th><th scope="col">{t('ptl.rs.status')}</th><th scope="col" /></tr></thead>
          <tbody>{rows.data?.items.map((row) => (
            <tr key={row.id}>
              <th scope="row"><bdi>{String(row.name ?? '')}</bdi></th><td>{day(row.effectiveDate)}</td><td>{status(row.status)}</td>
              <td><Button variant="quiet" aria-label={t('ptl.rs.openNamed', { name: String(row.name ?? '') })} onPress={() => { setProblem(null); setOpen(row.id); }}>{t('ptl.rs.open')}</Button></td>
            </tr>))}</tbody>
        </table>
      )}
      {chosen && <Plan key={chosen.id} row={chosen} act={(fn) => act.mutate(fn)} busy={act.isPending} />}
    </section>
  );
}

function Plan({ row, act, busy }: { row: Row; act: (fn: () => Promise<unknown>) => void; busy: boolean }) {
  const { t, server } = useText();
  const { locale, numbers } = useLocaleSettings();
  const { writable } = useShell();
  const companyId = String(row.companyId ?? '');
  const draft = row.status === 'draft';
  const [editing, setEditing] = useState<{ at: number; draft: Draft } | null>(null);
  const steps = useQuery({
    queryKey: ['ptl', 'steps', row.id],
    queryFn: async () => (await everyPage((page) => restructureSteps.list({ restructureId: row.id, ...page })))
      .sort((a, b) => a.stepNo - b.stepNo).map((s): Step => ({ kind: s.kind, plan: (s.plan ?? {}) as Record<string, unknown> })),
  });
  const impact = useQuery({ queryKey: ['ptl', 'impact', row.id], retry: false, queryFn: async ({ signal }) => (await posTools.impact(row.id, signal)) as unknown as { impact: Impact; peopleMoved: number } });
  const positions = useQuery({ queryKey: ['ptl', 'positions', companyId, row.effectiveDate], retry: false, queryFn: async () => (await positionsApi.list(companyId, String(row.effectiveDate))).items });
  const units = useCompanyOptions('units', companyId);
  const ids = [...new Set([...(steps.data ?? []).flatMap((s) => [...list(s.plan.employmentIds), ...list(s.plan.parts).flatMap((x) => list((x as Record<string, unknown>).holders))].map(String)),
    ...(impact.data?.impact.endedWithPeople.flatMap((e) => e.people) ?? [])])].sort();
  const people = useQuery({ queryKey: ['ptl', 'names', ids], queryFn: ({ signal }) => names(ids, signal), retry: false });
  const person = (id: string) => people.data?.get(id) ?? t('ptl.rs.somebody');
  const position = (code: string) => { const found = positions.data?.find((p) => p.positionCode === code); return found ? `${code} ${found.title ?? ''}`.trim() : code; };
  const unit = (id: string) => units.options.find((u) => u.id === id)?.label ?? '';
  const fte = (v: number | null) => (v === null || v === undefined ? '' : formatDecimal(String(v), numbers));
  const and = (parts: string[]) => parts.filter(Boolean).join(locale === 'ur' ? '، ' : ', ');

  const describe = (s: Step): string => {
    const p = s.plan;
    if (s.kind === 'merge') return t(p.addBudget === true ? 'ptl.rs.say.mergeBudget' : 'ptl.rs.say.merge', { from: position(text(p.from)), into: position(text(p.into)) });
    if (s.kind === 'move') {
      return and([t('ptl.rs.say.move', { position: position(text(p.position)) }),
        text(p.orgUnitId) ? t('ptl.rs.say.toUnit', { unit: unit(text(p.orgUnitId)) }) : '',
        text(p.reportsToPosition) ? t('ptl.rs.say.reportsTo', { position: position(text(p.reportsToPosition)) }) : '',
        p.clearReportsTo === true ? t('ptl.rs.say.reportsToNobody') : '',
        p.moveHolders === true && text(p.orgUnitId) ? t('ptl.rs.say.withPeople') : '']);
    }
    if (s.kind === 'reassign') return and([t('ptl.rs.say.reassign', { people: and(list(p.employmentIds).map((id) => person(String(id)))), position: position(text(p.to)) }), text(p.orgUnitId) ? t('ptl.rs.say.toUnit', { unit: unit(text(p.orgUnitId)) }) : '']);
    const parts = list(p.parts) as Record<string, unknown>[];
    return t('ptl.rs.say.split', {
      from: position(text(p.from)), keeps: fte(Number(p.remainingFte ?? 0)),
      parts: and(parts.map((x) => `${text(x.code)} (${fte(Number(x.budgetedFte))})${list(x.holders).length ? `: ${and(list(x.holders).map((id) => person(String(id))))}` : ''}`)),
    });
  };
  const save = (next: Step[]) => act(() => posTools.setSteps(row.id, next));
  const current = steps.data ?? [];
  const result = impact.data?.impact;
  return (
    <div role="group" aria-label={t('ptl.rs.plan', { name: String(row.name ?? '') })} className="erp-card erp-stack">
      <h2 className="erp-h3"><bdi>{String(row.name ?? '')}</bdi></h2>
      {steps.isPending && <Skeleton lines={3} />}
      {steps.isError && <Banner tone="danger">{t('ptl.loadError')}</Banner>}
      {steps.data?.length === 0 && <p className="erp-muted">{t('ptl.rs.noSteps')}</p>}
      {current.length > 0 && (
        <ol aria-label={t('ptl.rs.steps')} className="erp-stack">
          {current.map((s, i) => (
            <li key={i}>
              <span>{describe(s)}</span>
              {draft && writable && (
                <span className="erp-row erp-wrap">
                  <Button variant="quiet" isDisabled={busy} aria-label={t('ptl.rs.editStep', { n: i + 1 })} onPress={() => setEditing({ at: i, draft: draftOf(s, person) })}>{t('ptl.rs.edit')}</Button>
                  <Button variant="quiet" isDisabled={busy} aria-label={t('ptl.rs.removeStep', { n: i + 1 })} onPress={() => save(current.filter((_, at) => at !== i))}>{t('ptl.rs.remove')}</Button>
                  {i > 0 && <Button variant="quiet" isDisabled={busy} aria-label={t('ptl.rs.upStep', { n: i + 1 })} onPress={() => save(current.map((x, at) => (at === i - 1 ? s : at === i ? current[i - 1] ?? x : x)))}>{t('ptl.rs.up')}</Button>}
                </span>
              )}
            </li>))}
        </ol>
      )}
      <div className="erp-row erp-wrap">
        {draft && <Button variant="secondary" isDisabled={!writable || busy || !steps.data} onPress={() => setEditing({ at: current.length, draft: emptyStep() })}>{t('ptl.rs.addStep')}</Button>}
        {draft && <Button variant="primary" isDisabled={!writable || busy || current.length === 0} onPress={() => act(() => posTools.restructureAction(row.id, 'submit'))}>{t('ptl.rs.submit')}</Button>}
        {row.status === 'approved' && <Button variant="primary" isDisabled={!writable || busy} onPress={() => act(() => posTools.restructureAction(row.id, 'publish'))}>{t('ptl.rs.publish')}</Button>}
        {(draft || row.status === 'approved') && <Button variant="quiet" isDisabled={!writable || busy} onPress={() => act(() => posTools.restructureAction(row.id, 'cancel'))}>{t('ptl.rs.cancel')}</Button>}
      </div>

      <h3 className="erp-h3">{t('ptl.rs.impact')}</h3>
      {impact.isPending && <Skeleton lines={3} />}
      {impact.isError && <Banner tone="danger">{t('ptl.refused', { reason: impact.error instanceof ApiProblem ? server(impact.error.key) ?? '' : '' })}</Banner>}
      {result && current.length > 0 && (
        <>
          <Banner tone={result.canPublish ? 'success' : 'warning'} title={t(result.canPublish ? 'ptl.rs.ready' : 'ptl.rs.blocked')}>{t('ptl.rs.moved', { count: impact.data?.peopleMoved ?? 0 })}</Banner>
          {(result.problems.length > 0 || result.brokenLines.length > 0 || result.endedWithPeople.length > 0 || result.overBudget.length > 0) && (
            <ul aria-label={t('ptl.rs.stops')}>
              {result.problems.map((p, i) => <li key={`p${i}`}>{t('ptl.rs.problem', { n: p.step, reason: server(p.error) ?? p.error })}{p.subject ? <> <bdi>{p.subject}</bdi></> : null}</li>)}
              {result.endedWithPeople.map((e) => <li key={e.position}>{t('ptl.rs.stillHeld', { position: position(e.position), people: and(e.people.map(person)) })}</li>)}
              {result.overBudget.map((code) => <li key={code}>{t('ptl.rs.overBudget', { position: position(code) })}</li>)}
              {result.brokenLines.map((b) => <li key={b.position}>{t('ptl.rs.broken', { position: position(b.position), boss: position(b.reportsTo) })}</li>)}
            </ul>
          )}
          {result.positions.length > 0 && (
            <table className="erp-table erp-table-stack" aria-label={t('ptl.rs.strength')}>
              <thead><tr><th scope="col">{t('ptl.rs.col.position')}</th><th scope="col">{t('ptl.rs.col.budgetBefore')}</th><th scope="col">{t('ptl.rs.col.budgetAfter')}</th><th scope="col">{t('ptl.rs.col.filledBefore')}</th><th scope="col">{t('ptl.rs.col.filledAfter')}</th><th scope="col">{t('ptl.rs.col.change')}</th></tr></thead>
              <tbody>{result.positions.map((p) => (
                <tr key={p.code}><th scope="row"><bdi>{`${p.code} ${p.title ?? ''}`.trim()}</bdi></th><td>{fte(p.budgetBefore)}</td><td>{fte(p.budgetAfter)}</td><td>{fte(p.filledBefore)}</td><td>{fte(p.filledAfter)}</td>
                  <td>{p.isNew ? t('ptl.rs.isNew') : p.closed ? t('ptl.rs.isClosed') : ''}</td></tr>))}</tbody>
            </table>
          )}
        </>
      )}
      {editing && (
        <StepDialog companyId={companyId} asOf={String(row.effectiveDate)} initial={editing.draft} positions={positions.data ?? []} onClose={() => setEditing(null)}
          onSave={(step) => { save(editing.at >= current.length ? [...current, step] : current.map((s, i) => (i === editing.at ? step : s))); setEditing(null); }} />
      )}
    </div>
  );
}

function StepDialog({ companyId, asOf, initial, positions, onClose, onSave }: { companyId: string; asOf: string; initial: Draft; positions: PositionRow[]; onClose: () => void; onSave: (step: Step) => void }) {
  const { t } = useText();
  const [d, setDraft] = useState(initial);
  const set = (patch: Partial<Draft>) => setDraft((x) => ({ ...x, ...patch }));
  const part = (i: number, patch: Partial<Part>) => set({ parts: d.parts.map((p, at) => (at === i ? { ...p, ...patch } : p)) });
  const units = useCompanyOptions('units', companyId);
  const options: Option[] = positions.map((p) => ({ id: p.positionCode, label: `${p.positionCode} ${p.title ?? ''}`.trim() }));
  const source = positions.find((p) => p.positionCode === d.from);
  const holders = useQuery({ queryKey: ['ptl', 'holders', source?.id, asOf], enabled: d.kind === 'split' && !!source, retry: false, queryFn: () => positionsApi.holders(source?.id ?? '', asOf) });
  const holderNames = useQuery({ queryKey: ['ptl', 'holderNames', source?.id, asOf], enabled: !!holders.data, retry: false, queryFn: ({ signal }) => names((holders.data?.holders ?? []).map((h) => h.employmentId), signal) });
  const step = stepOf(d);
  const pick = (label: string, value: string, onChange: (code: string) => void, emptyId?: string) => (
    <RecordPicker label={label} options={emptyId ? [{ id: emptyId, label: t('ptl.rs.none') }, ...options] : options} value={value} onChange={onChange} {...(emptyId ? { emptyId } : { isRequired: true })} />
  );
  const unitPick = (value: string, onChange: (id: string) => void) => (
    <RecordPicker label={t('ptl.rs.unit')} emptyId="" options={[{ id: '', label: t('ptl.rs.unit.keep') }, ...units.options]} value={value} onChange={onChange} />
  );
  return (
    <Dialog title={t('ptl.rs.step')} drawer isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('ptl.rs.close')}</Button><Button variant="primary" isDisabled={!step} onPress={() => { if (step) onSave(step); }}>{t('ptl.rs.saveStep')}</Button></>)}>
      <div className="erp-stack">
        <SelectField label={t('ptl.rs.kind')} options={KINDS.map((k) => ({ id: k, label: t(`ptl.rs.kind.${k}` as MessageKey) }))} value={d.kind} onChange={(kind) => set({ kind: kind as Kind })} />
        {d.kind === 'move' && (
          <>
            {pick(t('ptl.rs.position'), d.position, (position) => set({ position }))}
            {unitPick(d.orgUnitId, (orgUnitId) => set({ orgUnitId }))}
            {!d.clearReportsTo && pick(t('ptl.rs.reportsTo'), d.reportsTo, (reportsTo) => set({ reportsTo }), '')}
            <CheckboxField label={t('ptl.rs.clearReportsTo')} isSelected={d.clearReportsTo} onChange={(clearReportsTo) => set({ clearReportsTo })} />
            <CheckboxField label={t('ptl.rs.moveHolders')} isSelected={d.moveHolders} onChange={(moveHolders) => set({ moveHolders })} />
          </>
        )}
        {d.kind === 'merge' && (
          <>
            {pick(t('ptl.rs.from'), d.from, (from) => set({ from }))}
            {pick(t('ptl.rs.into'), d.into, (into) => set({ into }))}
            <CheckboxField label={t('ptl.rs.addBudget')} isSelected={d.addBudget} onChange={(addBudget) => set({ addBudget })} />
          </>
        )}
        {d.kind === 'reassign' && (
          <>
            {pick(t('ptl.rs.to'), d.to, (to) => set({ to }))}
            <EmployeePicker label={t('ptl.rs.addPerson')} mode="employment" companyId={companyId} value={null} onChange={(o) => { if (o && !d.people.some((x) => x.id === o.id)) set({ people: [...d.people, o] }); }} />
            <ul aria-label={t('ptl.rs.people')}>
              {d.people.map((x) => (<li key={x.id} className="erp-row"><bdi>{x.label}</bdi><Button variant="quiet" aria-label={t('ptl.rs.removePerson', { name: x.label })} onPress={() => set({ people: d.people.filter((y) => y.id !== x.id) })}>{t('ptl.rs.remove')}</Button></li>))}
            </ul>
            {unitPick(d.orgUnitId, (orgUnitId) => set({ orgUnitId }))}
          </>
        )}
        {d.kind === 'split' && (
          <>
            {pick(t('ptl.rs.splitFrom'), d.from, (from) => set({ from, parts: d.parts.map((p) => ({ ...p, holders: [] })) }))}
            <TextField label={t('ptl.rs.remaining')} help={t('ptl.rs.remaining.help')} isRequired value={d.remainingFte} onChange={(remainingFte) => set({ remainingFte })} inputMode="numeric" isCode />
            {d.parts.map((p, i) => (
              <fieldset key={i} className="erp-card erp-stack">
                <legend>{t('ptl.rs.part', { n: i + 1 })}</legend>
                <TextField label={t('ptl.rs.newCode')} isRequired value={p.code} onChange={(code) => part(i, { code })} isCode maxLength={40} />
                <TextField label={t('ptl.rs.newTitle')} value={p.title} onChange={(title) => part(i, { title })} />
                {unitPick(p.orgUnitId, (orgUnitId) => part(i, { orgUnitId }))}
                <TextField label={t('ptl.rs.fte')} isRequired value={p.budgetedFte} onChange={(budgetedFte) => part(i, { budgetedFte })} inputMode="numeric" isCode />
                {(holders.data?.holders.length ?? 0) > 0 && (
                  <div role="group" aria-label={t('ptl.rs.partPeople', { n: i + 1 })}>
                    {holders.data?.holders.map((h) => {
                      const elsewhere = d.parts.some((x, at) => at !== i && x.holders.includes(h.employmentId));
                      return <CheckboxField key={h.employmentId} label={holderNames.data?.get(h.employmentId) ?? h.employeeNo} isDisabled={elsewhere} isSelected={p.holders.includes(h.employmentId)}
                        onChange={(on) => part(i, { holders: on ? [...p.holders, h.employmentId] : p.holders.filter((id) => id !== h.employmentId) })} />;
                    })}
                  </div>
                )}
                {d.parts.length > 1 && <Button variant="quiet" aria-label={t('ptl.rs.removePart', { n: i + 1 })} onPress={() => set({ parts: d.parts.filter((_, at) => at !== i) })}>{t('ptl.rs.remove')}</Button>}
              </fieldset>))}
            <div><Button variant="secondary" onPress={() => set({ parts: [...d.parts, noPart()] })}>{t('ptl.rs.addPart')}</Button></div>
          </>
        )}
      </div>
    </Dialog>
  );
}
