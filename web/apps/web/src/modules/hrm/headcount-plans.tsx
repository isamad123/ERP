// Headcount plans (slice S1.73e over S1.73d; FR-HRM-WFP-01, FR-XM-32): `/planning/headcount`. A plan is a draft for one unit and period with a scenario name; its lines name positions or grades with the
// planned number and, for those who may see amounts, a budget. A second person approves it. Amounts are shown only when the server sends them.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { Banner, Button, Dialog, EmptyState, Link, ScrollRegion, SelectField, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDecimal, formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { orgUnits } from '@erp/generated/api/org';
import { talentApi, type HeadcountLine, type HeadcountPlan, type HeadcountStatus } from '../../api/talent';
import { positionsApi } from '../../api/positions';
import { useShell } from '../../shell/context';
import { IsoDateField, nameOf, useCompanyOptions } from '../hr/employee-pickers';
import { Frame, Loaded, useDay, useFieldErrors, useRefusal } from './talent-parts';
import { everyPage } from '../../api/every-page';
import { recruitmentApi, type Requisition } from '../../api/recruitment';
import { RecordPicker } from '../organization/org-record-picker';

const BASE = '/planning/headcount';
const KEY = ['hrm', 'talent', 'headcount'];
const CHIP: Record<HeadcountStatus, 'draft' | 'approved' | 'inactive'> = { draft: 'draft', approved: 'approved', superseded: 'inactive', cancelled: 'inactive' };
const MONEY = /^\d{1,14}(\.\d{1,4})?$/;
const requestName = (r: Requisition) => (r.requisitionNo ? `${r.requisitionNo} · ${r.jobTitle}` : r.jobTitle);

/** The company's vacancy requests, for a person who may read them and where recruitment is used (gap part G16, B14). */
function useVacancyRequests(companyId: string) {
  const { can, capabilities } = useShell();
  const may = capabilities.features.includes('hrm.recruitment') && can('hrm.requisitions.read', companyId);
  const list = useQuery({ queryKey: ['hrm', 'talent', 'requisitions', companyId], enabled: may && companyId !== '', retry: false, queryFn: ({ signal }) => recruitmentApi.requisitions(companyId, null, signal) });
  return { may, items: list.data?.items ?? [] };
}

function useFormat() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' as const : 'en' as const;
  const day = useDay();
  return {
    day,
    int: (v: number) => formatInteger(v, numbers),
    money: (amount: string | null, currency: string | null) => (amount === null || currency === null ? '' : formatMoney(amount, currency, lang, numbers)),
    percent: (v: number) => formatDecimal(String(v), numbers),
  };
}

export default function HeadcountPlansScreen() {
  const { '*': id } = useParams();
  const { can } = useShell();
  const allowed = can('hrm.headcount_plans.read');
  return id ? <Detail id={id} allowed={allowed} /> : <List allowed={allowed} />;
}

function List({ allowed }: { allowed: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useFormat();
  const [drafting, setDrafting] = useState(false);
  const data = useQuery({ queryKey: KEY, queryFn: ({ signal }) => talentApi.headcountPlans(signal), enabled: allowed });
  return (
    <Frame name="nav.headcountPlans" intro="tal.hc.description" allowed={allowed}
      actions={writable && can('hrm.headcount_plans.manage') ? <Button variant="primary" onPress={() => setDrafting(true)}>{t('tal.hc.draft')}</Button> : null}>
      <Loaded query={data}>{(rows) => (rows.length === 0 ? <EmptyState title={t('tal.hc.empty')}>{t('tal.hc.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('nav.headcountPlans')}>
          <table className="erp-table erp-tal-table">
            <caption className="erp-visually-hidden">{t('nav.headcountPlans')}</caption>
            <thead><tr><th scope="col">{t('tal.hc.name')}</th><th scope="col">{t('tal.hc.scenario')}</th><th scope="col">{t('tal.hc.period')}</th><th scope="col">{t('tal.status')}</th><th scope="col">{t('tal.hc.planned')}</th><th scope="col">{t('tal.hc.budget')}</th></tr></thead>
            <tbody>
              {rows.map((p) => (
                <tr key={p.id}>
                  <th scope="row"><Link href={`${BASE}/${p.id}`}><bdi>{p.name}</bdi></Link></th>
                  <td><bdi>{p.scenario}</bdi></td>
                  <td>{t('tal.period', { from: f.day(p.periodStart), to: f.day(p.periodEnd) })}</td>
                  <td><StatusChip status={CHIP[p.status]} label={t(`tal.hc.status.${p.status}` as MessageKey)} /></td>
                  <td>{f.int(p.plannedHeadcount)}</td>
                  <td><bdi>{f.money(p.budgetAmount, p.currencyCode)}</bdi></td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>))}</Loaded>
      {drafting && <DraftDialog onClose={() => setDrafting(false)} />}
    </Frame>
  );
}

function DraftDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  const client = useQueryClient();
  const navigate = useNavigate();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [companyId, setCompany] = useState(me.defaultCompanyId ?? me.companies[0]?.id ?? '');
  const units = useCompanyOptions('units', companyId);
  const [d, setDraft] = useState({ unit: '', name: '', scenario: '', from: '', to: '', growth: '', budget: '', currency: '', assumptions: '' });
  const set = (k: keyof typeof d, v: string) => setDraft((x) => ({ ...x, [k]: v }));
  const growthOk = d.growth.trim() === '' || /^-?\d{1,4}(\.\d{1,2})?$/.test(d.growth.trim());
  const budgetOk = d.budget.trim() === '' || (MONEY.test(d.budget.trim()) && /^[A-Z]{3}$/.test(d.currency.trim()));
  const save = useMutation({
    mutationFn: () => talentApi.draftHeadcount({
      orgUnitId: d.unit, name: d.name.trim(), scenario: d.scenario.trim(), periodStart: d.from, periodEnd: d.to, growthPercent: d.growth.trim() === '' ? null : Number(d.growth.trim()),
      budgetAmount: d.budget.trim() || null, currencyCode: d.budget.trim() ? d.currency.trim() : null, assumptions: d.assumptions.trim() || null,
    }),
    onSuccess: async (answer) => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: KEY }); onClose(); void navigate(`${BASE}/${answer.planId}`); },
  });
  const errors = save.isError ? fieldErrors(save.error) : {};
  return (
    <Dialog title={t('tal.hc.draft')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!d.unit || !d.name.trim() || !d.scenario.trim() || !d.from || !d.to || !growthOk || !budgetOk} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && Object.keys(errors).length === 0 && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        {me.companies.length > 1 && <SelectField label={t('tal.company')} value={companyId} onChange={(v) => { setCompany(v); set('unit', ''); }} options={me.companies.map((c) => ({ id: c.id, label: nameOf(c.name, lang, c.code) }))} />}
        <SelectField label={t('tal.hc.unit')} isRequired value={d.unit || null} onChange={(v) => set('unit', v)} options={units.options} isDisabled={units.isPending} {...(errors.orgUnitId ? { error: errors.orgUnitId } : {})} />
        <TextField label={t('tal.hc.name')} isRequired value={d.name} onChange={(v) => set('name', v)} maxLength={200} {...(errors.name ? { error: errors.name } : {})} />
        <TextField label={t('tal.hc.scenario')} isRequired value={d.scenario} onChange={(v) => set('scenario', v)} />
        <IsoDateField label={t('tal.from')} value={d.from} onChange={(v) => set('from', v)} isRequired />
        <IsoDateField label={t('tal.to')} value={d.to} onChange={(v) => set('to', v)} isRequired />
        <TextField label={t('tal.hc.growth')} value={d.growth} onChange={(v) => set('growth', v)} isCode {...(growthOk ? {} : { error: t('tal.hc.number') })} />
        <TextField label={t('tal.hc.budget')} value={d.budget} onChange={(v) => set('budget', v)} isCode {...(errors.budgetAmount ? { error: errors.budgetAmount } : {})} />
        <TextField label={t('tal.hc.currency')} help={t('tal.hc.currency.help')} value={d.currency} onChange={(v) => set('currency', v.toUpperCase())} maxLength={3} isCode />
        <TextAreaField label={t('tal.hc.assumptions')} value={d.assumptions} onChange={(v) => set('assumptions', v)} maxLength={4000} />
      </div>
    </Dialog>
  );
}

function Detail({ id, allowed }: { id: string; allowed: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const f = useFormat();
  const [editing, setEditing] = useState(false);
  const data = useQuery({ queryKey: [...KEY, id], queryFn: ({ signal }) => talentApi.headcountPlan(id, signal), enabled: allowed });
  const unit = useCompanyUnitName(data.data?.orgUnitId ?? null);
  const act = useMutation({
    mutationFn: (action: 'approve' | 'cancel') => (action === 'approve' ? talentApi.approveHeadcount(id) : talentApi.cancelHeadcount(id)),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: KEY }); },
  });
  return (
    <Frame name="nav.headcountPlans" intro="tal.hc.description" allowed={allowed}>
      <p><Link href={BASE}>{t('tal.back')}</Link></p>
      <Loaded query={data}>{(p: HeadcountPlan) => (
        <div className="erp-stack">
          <h2><bdi>{p.name}</bdi> <StatusChip status={CHIP[p.status]} label={t(`tal.hc.status.${p.status}` as MessageKey)} /></h2>
          <p>{t('tal.hc.summary', { scenario: p.scenario, from: f.day(p.periodStart), to: f.day(p.periodEnd) })}{unit ? ` · ${unit}` : ''}</p>
          {p.growthPercent !== null && <p>{t('tal.hc.growthValue', { value: f.percent(p.growthPercent) })}</p>}
          {p.budgetAmount !== null && <p>{t('tal.hc.budgetValue', { value: f.money(p.budgetAmount, p.currencyCode) })}</p>}
          {p.assumptions && <p className="erp-tal-text" dir="auto">{p.assumptions}</p>}
          <p>{t('tal.hc.comparison', { current: p.comparison.currentHeadcount, planned: p.comparison.plannedHeadcount, difference: p.comparison.difference, date: f.day(p.comparison.asOf) })}</p>
          {act.isError && <Banner tone="danger" title={refusal(act.error)}>{null}</Banner>}
          <div className="erp-row erp-wrap">
            {writable && p.status === 'draft' && can('hrm.headcount_plans.manage') && <Button onPress={() => setEditing(true)}>{t('tal.hc.lines.edit')}</Button>}
            {writable && p.status === 'draft' && can('hrm.headcount_plans.approve') && <Button variant="primary" onPress={() => act.mutate('approve')}>{t('tal.hc.approve')}</Button>}
            {writable && (p.status === 'draft' || p.status === 'approved') && can('hrm.headcount_plans.manage') && <Button variant="danger" onPress={() => act.mutate('cancel')}>{t('tal.hc.cancel')}</Button>}
          </div>
          {p.lines.length === 0 ? <EmptyState title={t('tal.hc.lines.empty')}>{t('tal.hc.lines.empty.body')}</EmptyState> : <Lines lines={p.lines} currency={p.currencyCode} />}
          {editing && <LinesDialog plan={p} onClose={() => setEditing(false)} />}
        </div>)}</Loaded>
    </Frame>
  );
}

/** The unit's name from the generated read, when the caller may read units; else nothing. */
function useCompanyUnitName(unitId: string | null): string {
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const found = useQuery({
    queryKey: ['hrm', 'talent', 'unit', unitId], enabled: !!unitId, retry: false,
    queryFn: async () => {
      for (const company of me.companies) {
        const unit = (await everyPage((page) => orgUnits.list({ companyId: company.id, ...page }))).find((u) => u.id === unitId);
        if (unit) return nameOf(unit.nameI18n, locale === 'ur' ? 'ur' : 'en', unit.code);
      }
      return '';
    },
  });
  return found.data ?? '';
}

function Lines({ lines, currency }: { lines: HeadcountLine[]; currency: string | null }) {
  const { t } = useText();
  const { me } = useShell();
  const f = useFormat();
  // The plan is of one company; the requests of each of the person's companies are asked until the link is found.
  const linked = lines.some((l) => l.requisitionId);
  const all = useQuery({ queryKey: ['hrm', 'talent', 'requisitionNames', me.companies.map((c) => c.id)], enabled: linked, retry: false,
    queryFn: async () => (await Promise.all(me.companies.map((c) => recruitmentApi.requisitions(c.id, null).catch(() => ({ items: [] as Requisition[] }))))).flatMap((x) => x.items) });
  const vacancy = (id: string | null) => { if (!id) return ''; const found = all.data?.find((r) => r.id === id); return found ? requestName(found) : t('tal.hc.line.linked'); };
  const amounts = lines.some((l) => l.lineBudget !== null);
  return (
    <ScrollRegion label={t('tal.hc.lines')}>
      <table className="erp-table erp-tal-table">
        <caption className="erp-visually-hidden">{t('tal.hc.lines')}</caption>
        <thead><tr><th scope="col">{t('tal.hc.line.target')}</th><th scope="col">{t('tal.hc.line.current')}</th><th scope="col">{t('tal.hc.planned')}</th>{amounts && <th scope="col">{t('tal.hc.budget')}</th>}{linked && <th scope="col">{t('tal.hc.line.vacancy')}</th>}<th scope="col">{t('tal.note')}</th></tr></thead>
        <tbody>
          {lines.map((l) => (
            <tr key={l.id}>
              <th scope="row"><bdi>{l.positionCode ? `${l.positionCode} ${l.positionTitle ?? ''}`.trim() : t('tal.hc.line.gradeOnly')}</bdi></th>
              <td>{l.currentHeadcount === null ? '' : f.int(l.currentHeadcount)}</td>
              <td>{f.int(l.plannedHeadcount)}</td>
              {amounts && <td><bdi>{f.money(l.lineBudget, currency)}</bdi></td>}
              {linked && <td><bdi>{vacancy(l.requisitionId)}</bdi></td>}
              <td dir="auto">{l.note ?? ''}</td>
            </tr>))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

/** `kept`: the server left the planned number out, because the person may not read it (R-3198); left empty it stays as stored. */
interface LineDraft { positionId: string; gradeId: string; planned: string; kept: boolean; budget: string; note: string; requisitionId: string | null }

function LinesDialog({ plan, onClose }: { plan: HeadcountPlan; onClose: () => void }) {
  const { t } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [companyId, setCompany] = useState(me.defaultCompanyId ?? me.companies[0]?.id ?? '');
  const positions = useQuery({ queryKey: ['hrm', 'talent', 'positions', companyId], enabled: companyId !== '', retry: false, queryFn: async () => (await positionsApi.list(companyId, null)).items });
  const grades = useQuery({ queryKey: ['hrm', 'talent', 'grades', companyId], enabled: companyId !== '', retry: false, queryFn: async () => (await positionsApi.grades(companyId)).items });
  const requests = useVacancyRequests(companyId);
  const requestOptions = (current: string | null) => [{ id: '', label: t('tal.none') },
    ...requests.items.filter((r) => r.id === current || (r.status !== 'rejected' && r.status !== 'cancelled')).map((r) => ({ id: r.id, label: requestName(r) })),
    ...(current && !requests.items.some((r) => r.id === current) ? [{ id: current, label: t('tal.hc.line.linked') }] : [])];
  const blank: LineDraft = { positionId: '', gradeId: '', planned: '', kept: false, budget: '', note: '', requisitionId: null };
  const [rows, setRows] = useState<LineDraft[]>(plan.lines.length === 0 ? [blank] : plan.lines.map((l) => ({
    positionId: l.positionId ?? '', gradeId: l.gradeId ?? '', planned: String((l.plannedHeadcount as number | undefined) ?? ''), kept: (l.plannedHeadcount as number | undefined) === undefined, budget: l.lineBudget ?? '', note: l.note ?? '', requisitionId: l.requisitionId })));
  const set = (i: number, patch: Partial<LineDraft>) => setRows((list) => list.map((r, at) => (at === i ? { ...r, ...patch } : r)));
  const ok = rows.every((r) => (r.positionId || r.gradeId) && (/^\d{1,6}$/.test(r.planned) || (r.kept && r.planned === '')) && (r.budget === '' || MONEY.test(r.budget)));
  const save = useMutation({
    mutationFn: () => talentApi.replaceLines(plan.id, rows.map((r) => ({
      positionId: r.positionId || null, gradeId: r.gradeId || null, plannedHeadcount: r.planned === '' ? null : Number(r.planned), lineBudget: r.budget || null, requisitionId: r.requisitionId, note: r.note.trim() || null }))),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  const NONE = '_none';
  const positionOptions = [{ id: NONE, label: t('tal.none') }, ...(positions.data ?? []).map((p) => ({ id: p.id, label: `${p.positionCode} ${p.title ?? ''}`.trim() }))];
  const gradeOptions = [{ id: NONE, label: t('tal.none') }, ...(grades.data ?? []).map((g) => ({ id: g.id, label: nameOf(g.nameI18n, lang, g.code) }))];
  return (
    <Dialog title={t('tal.hc.lines.edit')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!ok} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <p className="erp-muted">{t('tal.hc.lines.help')}</p>
        {me.companies.length > 1 && <SelectField label={t('tal.company')} value={companyId} onChange={setCompany} options={me.companies.map((c) => ({ id: c.id, label: nameOf(c.name, lang, c.code) }))} />}
        {rows.map((r, i) => (
          <div key={i} className="erp-card erp-tal-card" role="group" aria-label={t('tal.hc.line.n', { n: i + 1 })}>
            <div className="erp-tal-fields">
              <SelectField label={t('tal.hc.line.position')} value={r.positionId || NONE} onChange={(v) => set(i, { positionId: v === NONE ? '' : v })} options={positionOptions} />
              <SelectField label={t('tal.hc.line.grade')} value={r.gradeId || NONE} onChange={(v) => set(i, { gradeId: v === NONE ? '' : v })} options={gradeOptions} />
              <TextField label={t('tal.hc.planned')} isRequired={!r.kept} value={r.planned} onChange={(v) => set(i, { planned: v })} inputMode="numeric" isCode />
              <TextField label={t('tal.hc.budget')} value={r.budget} onChange={(v) => set(i, { budget: v })} isCode />
              <TextField label={t('tal.note')} value={r.note} onChange={(v) => set(i, { note: v })} />
              {requests.may && <RecordPicker label={t('tal.hc.line.vacancy')} emptyId="" options={requestOptions(r.requisitionId)} value={r.requisitionId ?? ''} onChange={(v) => set(i, { requisitionId: v || null })} />}
            </div>
            <div><Button aria-label={t('tal.hc.line.remove', { n: i + 1 })} onPress={() => setRows((list) => list.filter((_, at) => at !== i))}>{t('tal.remove')}</Button></div>
          </div>))}
        <div><Button onPress={() => setRows((list) => [...list, blank])}>{t('tal.hc.line.add')}</Button></div>
      </div>
    </Dialog>
  );
}
