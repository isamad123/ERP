// Salary structures (slice S1.86 item 2; FR-HRM-PAY-04, GHR-06, FR-XM-32): the list, a structure's name and switch by the engine, the components in force on a chosen day with the earlier and later
// rows, who the structure is for, and the two changes a second person may have to approve: the whole list of components from a date, and who it is for. Default amounts show only when the server sends
// them; a default this person may not change is refused by the server in its words.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query';
import { Trash2 } from 'lucide-react';
import { EngineProvider, FormPage, ListPage, nameIn, type EngineApi, type FormValues, type Row, type TableMetadata, type ValidationSchema } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { Banner, Button, CheckboxField, EmptyState, IconButton, ScrollRegion, SelectField, TextField, useToast } from '@erp/ui';
import metadataJson from '@erp/generated/metadata/hrm.salary_structures.json';
import schemaJson from '@erp/generated/validation/hrm.salary_structures.json';
import { sendText } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { salaryApi, type AssignRule, type StructureDetail, type StructureItem, type StructureLine } from '../../api/salary';
import { useShell } from '../../shell/context';
import { decimalText, isDay, valueField, type ValueField } from './salary-model';
import { ChangeDialog, CONFIDENTIAL, DayField, LoadProblem, Loading, SALARY_KEY, STRUCTURES_PATH, useCode, useCompanies, useShown, useTodayIso } from './salary-parts';

const metadata = metadataJson as TableMetadata;
const schema = schemaJson as ValidationSchema;
const api: EngineApi = { send: sendText };

export default function StructuresScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<StructureList />} />
        <Route path="new" element={<StructureForm />} />
        <Route path=":id" element={<StructureForm />} />
      </Routes>
    </EngineProvider>
  );
}

function useTitle() {
  const { locale } = useLocaleSettings();
  return (row: FormValues) => `${String(row.code ?? '')} ${nameIn(row.nameI18n, locale)}`.trim();
}

function StructureList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  const title = useTitle();
  const { options } = useCompanies('hrm.salary_structures.read');
  return (
    <ListPage metadata={metadata} columns={['code', 'nameI18n', 'companyId', 'isActive']} companies={{ activeId: activeCompany?.id ?? null, options }}
      canCreate={writable && can('hrm.salary_structures.create', activeCompany?.id)} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')} description={t('sal.str.description')}
      onCreate={() => { void navigate(`${STRUCTURES_PATH}/new`); }} onOpen={(row: Row) => { void navigate(`${STRUCTURES_PATH}/${row.id}`); }} rowLabel={title} />
  );
}

function StructureForm() {
  const { id } = useParams();
  const navigate = useNavigate();
  const toast = useToast();
  const { t } = useText();
  const { can, writable } = useShell();
  const title = useTitle();
  const queryClient = useQueryClient();
  const creatable = useCompanies('hrm.salary_structures.create');
  const readable = useCompanies('hrm.salary_structures.read');
  return (
    <>
      <FormPage metadata={metadata} schema={schema} id={id ?? null} fields={id ? ['companyId', 'nameI18n', 'isActive'] : ['companyId', 'code', 'nameI18n', 'isActive']}
        defaults={{ companyId: creatable.inHand, isActive: true, nameI18n: {} }} companies={id ? readable.options : creatable.options}
        canCreate={writable && creatable.options.length > 0} canUpdate={writable && can('hrm.salary_structures.update')} canDelete={false} canHistory={can('aud.history.view')} recordTitle={title}
        onSaved={(row, created) => {
          toast.success(t(created ? 'sal.str.created' : 'sal.saved'));
          if (created) void navigate(`${STRUCTURES_PATH}/${row.id}`, { replace: true }); else void queryClient.invalidateQueries({ queryKey: SALARY_KEY });
        }}
        onDeleted={() => { void navigate(STRUCTURES_PATH); }} onCancel={() => { void navigate(STRUCTURES_PATH); }} />
      {id && <Contents id={id} />}
    </>
  );
}

function Contents({ id }: { id: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const [asOf, setAsOf] = useState('');
  const [dialog, setDialog] = useState<'components' | 'rule' | null>(null);
  const [history, setHistory] = useState(false);
  const detail = useQuery({ queryKey: [...SALARY_KEY, 'structure', id, asOf], queryFn: ({ signal }) => salaryApi.structure(id, asOf || undefined, signal), ...CONFIDENTIAL,
    placeholderData: keepPreviousData }); // another day keeps the section, and the keyboard in it, until its list is there (review M5)
  if (detail.isPending) return <div className="erp-page"><Loading /></div>;
  if (detail.isError) return <div className="erp-page"><LoadProblem error={detail.error} retry={() => { void detail.refetch(); }} /></div>;
  const s = detail.data;
  const mayChange = writable && can('hrm.salary_structures.update', s.companyId);
  return (
    <section className="erp-page erp-stack" aria-labelledby="erp-sal-contents">
      <h2 id="erp-sal-contents">{t('sal.str.components')}</h2>
      {s.pending > 0 && <Banner tone="info" title={t('sal.waiting')}>{t('sal.waiting.structure')}</Banner>}
      <RuleWords rule={s.assignRule} companyId={s.companyId} />
      {mayChange && s.pending === 0 && ( // one change at a time: the waiting one is not in the list a second one would replace (review M4)
        <div className="erp-row erp-wrap">
          {can('hrm.salary_structure_components.update', s.companyId) && <Button variant="secondary" onPress={() => setDialog('components')}>{t('sal.str.change')}</Button>}
          <Button variant="secondary" onPress={() => setDialog('rule')}>{t('sal.str.rule.change')}</Button>
        </div>
      )}
      <div className="erp-row erp-wrap"><AsOfField label={t('sal.str.asOf')} day={s.asOf} onChange={setAsOf} /></div>
      {s.components.length === 0 ? <EmptyState title={t('sal.str.none', { day: shown.day(s.asOf) })} /> : <Lines label={t('sal.str.inForce', { day: shown.day(s.asOf) })} lines={s.components} />}
      {s.history.length > s.components.length && <div><Button variant="quiet" aria-expanded={history} onPress={() => setHistory(!history)}>{t(history ? 'sal.str.history.hide' : 'sal.str.history')}</Button></div>}
      {history && <Lines label={t('sal.str.history')} lines={s.history} dates />}
      {dialog === 'components' && <ComponentsDialog structure={s} onClose={() => setDialog(null)} />}
      {dialog === 'rule' && <RuleDialog structure={s} onClose={() => setDialog(null)} />}
    </section>
  );
}

/** The day of the list: asked for only once it is a whole day, because the year is typed digit by digit (review M5). */
function AsOfField({ label, day, onChange }: { label: string; day: string; onChange: (iso: string) => void }) {
  const [typed, setTyped] = useState(day);
  return <DayField label={label} value={typed} onChange={(d) => { setTyped(d); if (isDay(d)) onChange(d); }} />;
}

function Lines({ label, lines, dates }: { label: string; lines: StructureLine[]; dates?: boolean }) {
  const { t } = useText();
  const shown = useShown();
  const code = useCode();
  const standard = (l: StructureLine) => (l.defaultAmount === undefined && l.defaultPercent === undefined ? t('sal.hidden')
    : l.defaultAmount ? shown.money(l.defaultAmount, l.currencyCode) : l.defaultPercent ? t('sal.percent', { value: shown.decimal(l.defaultPercent) }) : '');
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-run-table">
        <caption>{label}</caption>
        <thead><tr>
          <th scope="col">{t('sal.str.order')}</th><th scope="col">{t('sal.col.component')}</th><th scope="col">{t('sal.col.kind')}</th><th scope="col" className="erp-run-num">{t('sal.str.default')}</th>
          <th scope="col">{t('sal.str.mandatory')}</th><th scope="col">{t('sal.col.currency')}</th>{dates && <><th scope="col">{t('sal.col.from')}</th><th scope="col">{t('sal.col.until')}</th></>}
        </tr></thead>
        <tbody>{lines.map((l) => (
          <tr key={l.id}>
            <td>{shown.decimal(String(l.evaluationOrder))}</td><th scope="row"><bdi className="erp-code">{l.componentCode}</bdi></th><td>{code('kind', l.kind)}</td><td className="erp-run-num">{standard(l)}</td>
            <td>{t(l.isMandatory ? 'sal.yes' : 'sal.no')}</td><td><bdi>{l.currencyCode}</bdi></td>{dates && <><td>{shown.day(l.validFrom)}</td><td>{l.validTo ? shown.day(l.validTo) : t('sal.open')}</td></>}
          </tr>
        ))}</tbody>
      </table>
    </ScrollRegion>
  );
}

function useRuleChoices(companyId: string) {
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const mayGrades = can('hrm.grades.read', companyId);
  const grades = useQuery({ queryKey: [...SALARY_KEY, 'grades', companyId], queryFn: ({ signal }) => salaryApi.grades(companyId, signal), enabled: mayGrades });
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, enabled: can('hrm.employments.read') });
  return {
    mayGrades, grades: (grades.data ?? []).map((g) => ({ id: g.id, label: `${g.code} ${nameIn(g.nameI18n, locale)}`.trim() })),
    types: (catalogue.data?.employeeTypes ?? []).map((x) => ({ id: x.code, label: nameIn(x.name, locale) || x.code })),
  };
}

function RuleWords({ rule, companyId }: { rule: AssignRule | null; companyId: string }) {
  const { t } = useText();
  const choices = useRuleChoices(companyId);
  const named = (ids: string[], from: { id: string; label: string }[]) => {
    const known = ids.map((id) => from.find((x) => x.id === id)?.label).filter(Boolean);
    return known.length === ids.length ? known.join(', ') : t('sal.str.rule.count', { count: ids.length });
  };
  return <p>{!rule ? t('sal.str.rule.none') : rule.by === 'individual' ? t('sal.str.rule.individual')
    : rule.by === 'grade' ? t('sal.str.rule.grades', { names: named(rule.gradeIds, choices.grades) }) : t('sal.str.rule.types', { names: named(rule.employeeTypes, choices.types) })}</p>;
}

/** After a change of a structure: in force, or waiting for a second person. */
function useChanged(onClose: () => void) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  return async (answer: { status?: string }) => {
    toast.success(t(answer.status === 'pending' ? 'sal.waiting' : 'sal.saved'));
    onClose();
    await queryClient.invalidateQueries({ queryKey: SALARY_KEY });
  };
}

function RuleDialog({ structure, onClose }: { structure: StructureDetail; onClose: () => void }) {
  const { t } = useText();
  const code = useCode();
  const choices = useRuleChoices(structure.companyId);
  const now = structure.assignRule;
  const [by, setBy] = useState<AssignRule['by']>(now?.by ?? 'individual');
  const [grades, setGrades] = useState<string[]>(now?.by === 'grade' ? now.gradeIds : []);
  const [types, setTypes] = useState<string[]>(now?.by === 'employee_type' ? now.employeeTypes : []);
  const [reason, setReason] = useState('');
  const changed = useChanged(onClose);
  const rule: AssignRule = by === 'grade' ? { by, gradeIds: grades } : by === 'employee_type' ? { by, employeeTypes: types } : { by: 'individual' };
  const [chosen, setChosen, options] = by === 'grade' ? [grades, setGrades, choices.grades] : [types, setTypes, choices.types];
  return (
    <ChangeDialog title={t('sal.str.rule.change')} action={t('sal.save')} help={t('sal.str.rule.help')} onClose={onClose} ready={() => true}
      send={() => salaryApi.changeStructure(structure.id, { rowVersion: structure.rowVersion, assignRule: rule, ...(reason.trim() ? { reason: reason.trim() } : {}) })} onDone={changed}>
      <SelectField label={t('sal.str.rule')} options={['individual', 'grade', 'employee_type'].map((b) => ({ id: b, label: code('by', b) }))} value={by} onChange={(b) => setBy(b as AssignRule['by'])} />
      {by === 'grade' && !choices.mayGrades && <Banner tone="warning">{t('sal.str.rule.noGrades')}</Banner>}
      {by !== 'individual' && (
        <fieldset className="erp-stack"><legend>{code('by', by)}</legend>
          {options.map((o) => <CheckboxField key={o.id} label={o.label} isSelected={chosen.includes(o.id)} onChange={(on) => setChosen(on ? [...chosen, o.id] : chosen.filter((x) => x !== o.id))} />)}
        </fieldset>
      )}
      <ReasonField value={reason} onChange={setReason} />
    </ChangeDialog>
  );
}

const ReasonField = ({ value, onChange }: { value: string; onChange: (x: string) => void }) => { const { t } = useText(); return <TextField label={t('sal.reason')} maxLength={500} value={value} onChange={onChange} help={t('sal.reason.help')} />; };

/** `typed` is what the person typed for the default (null: nothing yet, so the default in force stays); `kept` and `was` are that default and whether it is an amount or a percentage. */
interface Draft { componentId: string; code: string; order: string; typed: string | null; kept: string; was: ValueField | null; mandatory: boolean; /** The day the component already ends (an earlier change removed it from then). */ until: string | null }

function ComponentsDialog({ structure, onClose }: { structure: StructureDetail; onClose: () => void }) {
  const { t } = useText();
  const shown = useShown();
  const today = useTodayIso();
  const changed = useChanged(onClose);
  // The newest list, whatever day is on show: a change always follows the last one recorded, so a component that starts later is in it, and one that ends later stays until that day (review M4).
  // Of a component whose default changes on a later day only the row that starts last is listed: the change follows that one (review L8).
  const [newest] = useState(() => structure.history.filter((l) => (l.validTo === null || l.validTo > today) && !structure.history.some((o) => o.componentId === l.componentId && o.validFrom > l.validFrom)).sort((a, b) => a.evaluationOrder - b.evaluationOrder));
  const [from, setFrom] = useState('');
  const [reason, setReason] = useState('');
  const [currency, setCurrency] = useState(newest.at(-1)?.currencyCode ?? '');
  const [drafts, setRows] = useState<Draft[]>(newest.map((l) => ({ componentId: l.componentId, code: l.componentCode, order: String(l.evaluationOrder), typed: null, kept: l.defaultAmount ?? l.defaultPercent ?? '', was: l.defaultAmount ? 'amount' : l.defaultPercent ? 'percent' : null, mandatory: l.isMandatory, until: l.validTo })));
  const day = isDay(from) ? from : '';
  const rows = drafts.filter((r) => r.until === null || day === '' || day < r.until);
  const [tried, setTried] = useState(false);
  const all = useQuery({ queryKey: [...SALARY_KEY, 'components', structure.companyId], queryFn: ({ signal }) => salaryApi.components(structure.companyId, signal) });
  const versions = useQuery({ queryKey: [...SALARY_KEY, 'versions', day || today], queryFn: ({ signal }) => salaryApi.versions(day || today, signal) });
  const field = (componentId: string) => (versions.data ? valueField(versions.data.find((v) => v.componentId === componentId)?.method) : null);
  // Without the right to see the defaults nothing is shown and nothing is sent for them; the server keeps what is in force.
  const hidden = newest.some((l) => l.defaultAmount === undefined && l.defaultPercent === undefined);
  const free = (all.data ?? []).filter((c) => c.isActive && rows.every((r) => r.componentId !== c.id));
  const patch = (id: string, change: Partial<Draft>) => setRows(drafts.map((r) => (r.componentId === id ? { ...r, ...change } : r)));
  const badOrder = (r: Draft) => !/^\d{1,4}$/.test(r.order.trim());
  // A default is an amount or a percentage as the component's method says on the day; one of the other sort is not carried over (45% never becomes an amount of 45).
  const sort = (r: Draft) => field(r.componentId) ?? r.was;
  const standard = (r: Draft) => r.typed ?? (sort(r) === r.was ? r.kept : '');
  const badValue = (r: Draft) => standard(r).trim() !== '' && decimalText(standard(r)) === null;
  const items = (): StructureItem[] => rows.map((r) => {
    const value = standard(r).trim() === '' ? null : decimalText(standard(r));
    const percent = sort(r) === 'percent';
    return { componentId: r.componentId, evaluationOrder: Number(r.order.trim()), defaultAmount: percent ? null : value, defaultPercent: percent ? value : null, isMandatory: r.mandatory, ...(currency.trim() ? { currencyCode: currency.trim().toUpperCase() } : {}) };
  });
  return (
    <ChangeDialog title={t('sal.str.change')} action={t('sal.save')} help={t('sal.str.change.help')} onClose={onClose}
      ready={() => { setTried(true); return day !== '' && versions.isSuccess && !rows.some((r) => badOrder(r) || badValue(r)); }}
      send={() => salaryApi.changeStructure(structure.id, { rowVersion: structure.rowVersion, components: { validFrom: from, items: items() }, ...(reason.trim() ? { reason: reason.trim() } : {}) })} onDone={changed}>
      <DayField label={t('sal.col.from')} value={from} onChange={setFrom} error={tried && day === '' ? t('sal.need.date') : null} />
      {rows.map((r) => {
        const kind = field(r.componentId);
        return (
          <fieldset key={r.componentId} className="erp-stack"><legend><bdi className="erp-code">{r.code}</bdi></legend>
            {r.until && <p className="erp-muted">{t('sal.str.until', { day: shown.day(r.until) })}</p>}
            <div className="erp-row erp-wrap">
              <TextField label={t('sal.str.order')} isRequired inputMode="numeric" maxLength={4} value={r.order} onChange={(order) => patch(r.componentId, { order })} error={tried && badOrder(r) ? t('sal.need.number') : null} />
              {!hidden && (kind !== null || standard(r) !== '') && <TextField label={t(sort(r) === 'percent' ? 'sal.str.default.percent' : 'sal.str.default.amount')} maxLength={24} value={standard(r)} onChange={(typed) => patch(r.componentId, { typed })} error={tried && badValue(r) ? t('sal.need.number') : null} />}
              <IconButton label={t('sal.str.remove', { code: r.code })} icon={<Trash2 size={16} aria-hidden="true" />} onPress={() => setRows(drafts.filter((x) => x.componentId !== r.componentId))} />
            </div>
            <CheckboxField label={t('sal.str.mandatory')} {...(kind === null && versions.isSuccess ? { help: t('sal.str.mandatory.none') } : {})} isSelected={r.mandatory} onChange={(mandatory) => patch(r.componentId, { mandatory })} />
          </fieldset>
        );
      })}
      {free.length > 0 && (
        <SelectField key={rows.length} label={t('sal.str.add')} options={free.map((c) => ({ id: c.id, label: c.code }))} value={null}
          onChange={(id) => { const c = free.find((x) => x.id === id); if (c) setRows([...drafts.filter((x) => x.componentId !== c.id), { componentId: c.id, code: c.code, order: String(Math.max(0, ...rows.map((r) => Number(r.order) || 0)) + 10), typed: null, kept: '', was: null, mandatory: false, until: null }]); }} />
      )}
      <TextField label={t('sal.col.currency')} isCode maxLength={3} value={currency} onChange={setCurrency} help={t('sal.str.currency.help')} />
      <ReasonField value={reason} onChange={setReason} />
    </ChangeDialog>
  );
}

