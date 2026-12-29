// HR's checklist templates (slice S1.25a Build item 1; FR-HRM-ONB-01, ONB-04): the onboarding and offboarding templates of each company with the rule that says who gets them (unit, location, branch, grade, employee type;
// R-3262), their order, and their tasks (title in two languages, who does it, the role for the kinds that need one, due days from joining or the last working day,
// the clearance flag). Changing a template does not change checklists already made; a template is retired, never deleted. The server checks every rule and answers with keys.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, NumberField, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { ACTION_KINDS, ACTION_NEEDS_REF, checklistsApi, OWNER_KINDS, ROLE_KINDS, type RoleChoice, type RuleCondition, type TemplateRow } from '../../api/checklists';
import { useShell } from '../../shell/context';
import type { PolicyType } from '../../api/policies';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { toInputs, type DraftCondition } from '../hr/policies-model';
import { itemWrite, textIn, typesOf } from './checklists-model';
import { useRefusal } from './my-tasks';
import './checklists-messages';

const TEMPLATES_KEY = ['hrm', 'checklist-templates'] as const;
const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];

export default function ChecklistTemplatesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  useDocumentTitle(t('ck.tpl.title'));
  const [editing, setEditing] = useState<TemplateRow | 'new' | null>(null);
  const list = useQuery({ queryKey: TEMPLATES_KEY, queryFn: ({ signal }) => checklistsApi.templates(undefined, signal), enabled: can('hrm.checklist_templates.read') });
  const retire = useMutation({
    mutationFn: (x: TemplateRow) => checklistsApi.retireTemplate(x.id),
    onSuccess: async () => { toast.success(t('ck.tpl.retired')); await queryClient.invalidateQueries({ queryKey: TEMPLATES_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('hrm.checklist_templates.read')) return <div className="erp-page"><PageHeader title={t('ck.tpl.title')} /><EmptyState title={t('ck.tpl.denied')} /></div>;
  const items = list.data?.items ?? [];
  return (
    <div className="erp-page">
      <PageHeader title={t('ck.tpl.title')} description={t('ck.tpl.description')}
        actions={can('hrm.checklist_templates.create') ? <Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('ck.tpl.add')}</Button> : undefined} />
      <div className="erp-stack">
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('ck.loadError')} message={refusal(list.error)} />}
        {list.data && (items.length === 0 ? <EmptyState title={t('ck.tpl.empty')}>{t('ck.tpl.empty.body')}</EmptyState> : (
          <ScrollRegion label={t('ck.tpl.title')}>
            <table className="erp-table erp-pos-table">
              <thead><tr>
                <th scope="col">{t('ck.tpl.col.code')}</th><th scope="col">{t('ck.tpl.col.name')}</th><th scope="col">{t('ck.tpl.col.kind')}</th><th scope="col">{t('ck.tpl.col.order')}</th>
                <th scope="col">{t('ck.tpl.col.rule')}</th><th scope="col">{t('ck.tpl.col.items')}</th><th scope="col">{t('ck.tpl.col.actions')}</th>
              </tr></thead>
              <tbody>{items.map((x) => {
                const types = typesOf(x.appliesRule);
                const more = (x.appliesRule.conditions ?? []).length > (types.length > 0 ? 1 : 0);
                return (
                  <tr key={x.id}>
                    <td><bdi>{x.code}</bdi></td>
                    <td><bdi>{textIn(x.name, lang)}</bdi>{!x.isActive ? <> <StatusChip status="inactive" label={t('ck.tpl.inactive')} /></> : null}</td>
                    <td>{t(`ck.kind.${x.kind}` as MessageKey)}</td>
                    <td>{x.seq ?? ''}</td>
                    <td>{types.length === 0 && !more ? t('ck.tpl.rule.everyone') : <>{types.length > 0 ? t('ck.tpl.rule.types', { types: types.join(', ') }) : null}{more ? <> {t('ck.tpl.rule.more')}</> : null}</>}</td>
                    <td>{x.itemCount}</td>
                    <td className="erp-row erp-wrap">
                      {can('hrm.checklist_templates.update') && x.isActive && <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(x)}>{t('ck.tpl.edit')}</Button>}
                      {can('hrm.checklist_templates.delete') && x.isActive && <Button variant="quiet" isDisabled={!writable || retire.isPending} onPress={() => retire.mutate(x)}>{t('ck.tpl.retire')}</Button>}
                    </td>
                  </tr>);
              })}</tbody>
            </table>
          </ScrollRegion>))}
      </div>
      {editing && <TemplateDialog row={editing === 'new' ? null : editing} roles={list.data?.roles ?? []} onOpenChange={(open) => { if (!open) setEditing(null); }} />}
    </div>
  );
}

interface Row { key: number; id: string | null; titleEn: string; titleUr: string; ownerKind: string; ownerRoleId: string; dueOffsetDays: number; isClearance: boolean; actionKind: string; actionRef: string }

/** Adds a template or changes one (its tasks are loaded with it); a task keeps its id so checklists already made keep pointing at it. */
function TemplateDialog({ row, roles, onOpenChange }: { row: TemplateRow | null; roles: readonly RoleChoice[]; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const detail = useQuery({ queryKey: [...TEMPLATES_KEY, row?.id], queryFn: () => checklistsApi.template(row?.id ?? ''), enabled: !!row });
  if (row && !detail.data) return <Dialog title={t('ck.tpl.form.title.edit')} isOpen onOpenChange={onOpenChange}>{detail.isError ? <Banner tone="danger" title={refusal(detail.error)}>{null}</Banner> : <Skeleton />}</Dialog>;
  return <Form row={detail.data ?? null} roles={roles.map((r) => ({ id: r.id, label: textIn(r.name, lang) || r.code }))}
    company={activeCompany?.id ?? me.companies[0]?.id ?? ''} companies={me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }))}
    writable={writable} t={t} server={server} refusal={refusal} onOpenChange={onOpenChange}
    onSaved={async () => { toast.success(t('ck.tpl.saved')); await queryClient.invalidateQueries({ queryKey: TEMPLATES_KEY }); onOpenChange(false); }} />;
}

type TextFn = ReturnType<typeof useText>['t'];

function Form({ row, roles, company: defaultCompany, companies, writable, t, server, refusal, onSaved, onOpenChange }: {
  row: TemplateRow | null; roles: { id: string; label: string }[]; company: string; companies: { id: string; label: string }[]; writable: boolean; t: TextFn; server: (key: string) => string | null;
  refusal: (e: unknown) => string; onSaved: () => Promise<void>; onOpenChange: (open: boolean) => void;
}) {
  const [company, setCompany] = useState(row?.companyId ?? defaultCompany);
  const [code, setCode] = useState(row?.code ?? '');
  const [nameEn, setNameEn] = useState(row?.name.en ?? '');
  const [nameUr, setNameUr] = useState(row?.name.ur ?? '');
  const [kind, setKind] = useState<'onboarding' | 'offboarding'>(row?.kind ?? 'onboarding');
  const [order, setOrder] = useState<number>(row?.seq ?? 100);
  const types = useTypes();
  const [conditions, setConditions] = useState<DraftCondition[]>(() => (row?.appliesRule.conditions ?? []).map((c) => ({ attribute: c.attribute, field: c.field ?? '', operator: c.operator, values: [...c.values], subUnits: !!c.subUnits }) as DraftCondition));
  const [next, setNext] = useState(1000);
  const [rows, setRows] = useState<Row[]>((row?.items ?? []).map((i, n) => ({ key: n, id: i.id ?? null, titleEn: i.title.en ?? '', titleUr: i.title.ur ?? '', ownerKind: i.ownerKind, ownerRoleId: i.ownerRoleId ?? '', dueOffsetDays: i.dueOffsetDays, isClearance: i.isClearance, actionKind: i.actionKind ?? '', actionRef: i.actionRef ?? '' })));
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const change = (key: number, patch: Partial<Row>) => setRows((all) => all.map((r) => (r.key === key ? { ...r, ...patch } : r)));
  const save = useMutation({
    mutationFn: () => {
      const body = {
        name: { en: nameEn.trim(), ...(nameUr.trim() ? { ur: nameUr.trim() } : {}) }, appliesRule: toInputs([{ key: '', policyId: '', precedence: 0, conditions }])[0]?.rule as { conditions: RuleCondition[] }, seq: order,
        items: rows.map((r) => itemWrite(r)),
      };
      return row ? checklistsApi.changeTemplate(row.id, { ...body, rowVersion: row.rowVersion }) : checklistsApi.createTemplate({ ...body, companyId: company, code: code.trim(), kind });
    },
    onSuccess: onSaved,
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t(row ? 'ck.tpl.form.title.edit' : 'ck.tpl.form.title.add')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('ck.dialog.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || nameEn.trim() === '' || (!row && code.trim() === '') || rows.length === 0} onPress={() => save.mutate()}>{t('ck.tpl.form.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {!row && companies.length > 1 && <SelectField label={t('ck.tpl.form.company')} options={companies} value={company} onChange={setCompany} error={field('companyId')} />}
      {!row && <TextField label={t('ck.tpl.form.code')} isCode isRequired value={code} onChange={setCode} maxLength={40} error={field('code')} />}
      <TextField label={t('ck.tpl.form.nameEn')} isRequired value={nameEn} onChange={setNameEn} maxLength={200} error={field('name')} />
      <TextField label={t('ck.tpl.form.nameUr')} value={nameUr} onChange={setNameUr} maxLength={200} />
      {!row && <SelectField label={t('ck.tpl.form.kind')} options={[{ id: 'onboarding', label: t('ck.kind.onboarding') }, { id: 'offboarding', label: t('ck.kind.offboarding') }]} value={kind} onChange={(v) => setKind(v === 'offboarding' ? 'offboarding' : 'onboarding')} error={field('kind')} />}
      <NumberField label={t('ck.tpl.form.order')} value={order} onChange={setOrder} minValue={0} maxValue={100000} />
      <fieldset className="erp-fieldset">
        <legend className="erp-label">{t('ck.tpl.form.applies')}</legend>
        <RuleEditor type={{ attributes: ATTRIBUTES }} companyId={company} names={{ records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] }} conditions={conditions} error={field('appliesRule')} onChange={setConditions} />
      </fieldset>
      <fieldset className="erp-stack">
        <legend>{t('ck.tpl.form.items')}</legend>
        {field('items') && <span className="erp-error" role="alert">{field('items')}</span>}
        {rows.map((r, n) => {
          const at = (name: string) => field(`items[${n}].${name}`);
          return (
            <div key={r.key} className="erp-card erp-stack" role="group" aria-label={t('ck.tpl.form.item', { n: n + 1 })}>
              <TextField label={t('ck.tpl.form.itemEn')} isRequired value={r.titleEn} onChange={(v) => change(r.key, { titleEn: v })} maxLength={200} error={at('title')} />
              <TextField label={t('ck.tpl.form.itemUr')} value={r.titleUr} onChange={(v) => change(r.key, { titleUr: v })} maxLength={200} />
              <SelectField label={t('ck.tpl.form.owner')} options={OWNER_KINDS.map((k) => ({ id: k, label: t(`ck.owner.${k}` as MessageKey) }))} value={r.ownerKind} onChange={(v) => change(r.key, { ownerKind: v })} error={at('ownerKind')} />
              {ROLE_KINDS.includes(r.ownerKind) && <SelectField label={t('ck.tpl.form.role')} isRequired options={roles} value={r.ownerRoleId} onChange={(v) => change(r.key, { ownerRoleId: v })} error={at('ownerRoleId')} />}
              <NumberField label={t('ck.tpl.form.offset')} value={r.dueOffsetDays} onChange={(v) => change(r.key, { dueOffsetDays: v })} minValue={-365} maxValue={365} error={at('dueOffsetDays')} />
              <SelectField label={t('ck.tpl.form.action')} options={[{ id: '', label: t('ck.tpl.form.actionNone') }, ...ACTION_KINDS.map((k) => ({ id: k, label: t(`ck.action.${k}` as MessageKey) }))]} value={r.actionKind} onChange={(v) => change(r.key, { actionKind: v })} error={at('actionKind')} />
              {ACTION_NEEDS_REF.includes(r.actionKind) && <TextField label={t('ck.tpl.form.actionRef')} isRequired value={r.actionRef} onChange={(v) => change(r.key, { actionRef: v })} maxLength={80} error={at('actionRef')} />}
              {kind === 'offboarding' && <CheckboxField label={t('ck.tpl.form.clearance')} isSelected={r.isClearance} onChange={(v) => change(r.key, { isClearance: v })} />}
              <Button variant="quiet" aria-label={t('ck.tpl.form.removeItem', { n: n + 1 })} onPress={() => setRows((all) => all.filter((x) => x.key !== r.key))}>{t('ck.tpl.form.removeItem', { n: n + 1 })}</Button>
            </div>);
        })}
        <Button variant="secondary" onPress={() => { setRows((all) => [...all, { key: next, id: null, titleEn: '', titleUr: '', ownerKind: 'employee', ownerRoleId: '', dueOffsetDays: 0, isClearance: false, actionKind: '', actionRef: '' }]); setNext(next + 1); }}>{t('ck.tpl.form.addItem')}</Button>
      </fieldset>
    </Dialog>
  );
}
