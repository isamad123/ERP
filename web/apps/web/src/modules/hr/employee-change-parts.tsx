// Parts the change, correction, transfer and rehire dialogs share (slice S1.21b Build items 7 and 8; FR-HRM-EMP-03, GHR-04, FR-XM-30): the job-detail fields as the server takes them (an empty field means "leave as it
// is" on a change, "needed" on a transfer or rehire), the impact of a backdated date as the server's modules answered it, and the readable words of a refusal with the field errors next to their fields.
import { everyPage } from '../../api/every-page';
import { useQuery } from '@tanstack/react-query';
import { grades as gradeApi } from '@erp/generated/api/hrm';
import { Banner, TextField, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import type { ApiProblem } from '../../api/client';
import type { ChangeAssignment, ImpactReport } from '../../api/employees';
import { EmployeePicker, nameOf, PayGroupField, useCompanyOptions } from './employee-pickers';
import { useDay } from './employees-common';
import { PositionPicker } from './position-picker';
import './employee-changes-messages';
import { RecordPicker } from '../organization/org-record-picker';
import { shareProblem, toCostAllocation, type Share } from './employee-cost-model';
import { CostSplitFields, PlaceField } from './employee-job-fields';

export interface AssignmentDraft { orgUnitId: string; branchId: string; title: string; manager: Option | null; gradeId: string; positionId: string | null; payGroupId: string; fte: string; locationId: string; shares: Share[] }
export const emptyAssignment = (): AssignmentDraft => ({ orgUnitId: '', branchId: '', title: '', manager: null, gradeId: '', positionId: null, payGroupId: '', fte: '', locationId: '', shares: [] });

/** The request's job details: only what was filled in (a change leaves the rest as it is). */
export function toAssignment(d: AssignmentDraft, extra: Partial<ChangeAssignment> = {}): ChangeAssignment {
  const out: ChangeAssignment = { ...extra };
  if (d.orgUnitId) out.orgUnitId = d.orgUnitId;
  if (d.branchId) out.branchId = d.branchId;
  if (d.title.trim()) out.title = d.title.trim();
  if (d.manager) out.managerEmploymentId = d.manager.id;
  if (d.gradeId) out.gradeId = d.gradeId;
  if (d.positionId) out.positionId = d.positionId;
  if (d.payGroupId) out.payGroupId = d.payGroupId;
  if (d.locationId) out.locationId = d.locationId;
  if (d.shares.length > 0) out.costAllocation = toCostAllocation(d.shares) ?? [];
  if (d.fte.trim() !== '' && !Number.isNaN(Number(d.fte))) out.fte = Number(d.fte);
  return out;
}

export const hasAssignment = (a: ChangeAssignment): boolean => Object.keys(a).filter((k) => k !== 'clear').length > 0;

/** Whether every share typed can be sent; the sum is the server's to check. */
export const sharesComplete = (d: AssignmentDraft): boolean => d.shares.every((s) => shareProblem(s) === null);

/** A field error of the server for a field name, whatever its prefix ("assignment.title" or "title"), as text. */
export function fieldError(problem: ApiProblem | null, name: string, server: (key: string) => string | null | undefined): string | null {
  if (!problem) return null;
  const key = Object.keys(problem.fieldErrors).find((k) => k.replace(/\[\d+\]/g, '').split('.').pop()?.toLowerCase() === name.toLowerCase());
  const first = key ? problem.fieldErrors[key]?.[0] : undefined;
  return first ? server(first) ?? first : null;
}

export function ProblemBanner({ problem }: { problem: ApiProblem | null }) {
  const { t, server } = useText();
  const day = useDay();
  if (!problem) return null;
  const from = problem.extensions['possibleFrom']; // the first day another pay group can pay (R-2632)
  if (Object.keys(problem.fieldErrors).length > 0) return <Banner tone="danger" title={t('chg.error.fields')}>{typeof from === 'string' ? t('chg.possibleFrom', { day: day(from) }) : null}</Banner>;
  return <Banner tone="danger" title={problem.status === 0 ? t('emp.error.network') : server(problem.key) ?? t('emp.error.generic')}>{null}</Banner>;
}

/** `present`: the assignment a change starts from; without it the fields are those of a new employment (a transfer or a rehire). */
export function AssignmentFields({ companyId, draft, onChange, problem, asOf, only, present, recorded }: {
  companyId: string; draft: AssignmentDraft; onChange: (next: AssignmentDraft) => void; problem: ApiProblem | null; asOf: string; only?: readonly (keyof AssignmentDraft)[]; present?: { payGroupId?: string | null }; recorded?: string | undefined;
}) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const units = useCompanyOptions('units', companyId);
  const branches = useCompanyOptions('branches', companyId);
  const grades = useQuery({ queryKey: ['hrm', 'pick', 'grades', companyId], enabled: companyId !== '', queryFn: () => everyPage((page) => gradeApi.list({ companyId, isActive: true, sort: 'code', ...page })) });
  const set = (patch: Partial<AssignmentDraft>) => onChange({ ...draft, ...patch });
  const show = (k: keyof AssignmentDraft) => !only || only.includes(k);
  const err = (name: string) => fieldError(problem, name, server);
  const gradeOptions: Option[] = (grades.data ?? []).map((g) => ({ id: g.id, label: nameOf((g as { nameI18n?: Record<string, string> }).nameI18n, lang, g.code), detail: g.code }));
  return (
    <div className="erp-emp-grid">
      {show('title') && <TextField label={t('emp.field.title')} value={draft.title} onChange={(v) => set({ title: v })} error={err('title')} />}
      {show('orgUnitId') && <RecordPicker label={t('emp.col.unit')} options={units.options} value={draft.orgUnitId} onChange={(v) => set({ orgUnitId: v })} error={err('orgUnitId')} isDisabled={units.isPending} />}
      {show('branchId') && <RecordPicker label={t('emp.field.branch')} options={branches.options} value={draft.branchId} onChange={(v) => set({ branchId: v })} error={err('branchId')} isDisabled={branches.isPending} />}
      {show('manager') && <EmployeePicker label={t('emp.col.manager')} mode="employment" value={draft.manager} onChange={(o) => set({ manager: o })} error={err('managerEmploymentId')} />}
      {show('gradeId') && <RecordPicker label={t('chg.field.grade')} options={gradeOptions} value={draft.gradeId} onChange={(v) => set({ gradeId: v })} error={err('gradeId')} isDisabled={grades.isPending} />}
      {show('positionId') && <PositionPicker companyId={companyId} asOf={asOf || '2000-01-01'} value={draft.positionId} onChange={(v) => set({ positionId: v })} />}
      {show('locationId') && <PlaceField companyId={companyId} value={draft.locationId} onChange={(v) => set({ locationId: v })} error={err('locationId')} />}
      {show('payGroupId') && <PayGroupField companyId={companyId} value={draft.payGroupId} onChange={(v) => set({ payGroupId: v })} error={err('payGroupId')} fresh={!present} present={present?.payGroupId} recorded={recorded} />}
      {show('fte') && <TextField label={t('emp.field.fte')} help={t('chg.field.fte.help')} value={draft.fte} onChange={(v) => set({ fte: v })} error={err('fte')} inputMode="numeric" />}
      {show('shares') && <CostSplitFields companyId={companyId} shares={draft.shares} onChange={(shares) => set({ shares })} error={err('costAllocation')} help={present ? 'emp.cost.help.change' : 'emp.cost.help.new'} />}
    </div>
  );
}

/** What a backdated date disturbs, as the modules answered (GHR-04): the periods to be recalculated (a locked one becomes an adjustment in the next open payroll), the notes and the open items of a transfer. */
export function ImpactPanel({ impact }: { impact: ImpactReport }) {
  const { t, server } = useText();
  const day = useDay();
  const notes = impact.answers.flatMap((a) => a.notes.map((n) => ({ module: a.module, note: n })));
  return (
    <section className="erp-stack" aria-label={t('chg.impact.title')}>
      <Banner tone={impact.backdated ? 'warning' : 'info'} title={server(impact.summary) ?? t('chg.impact.title')}>
        {impact.backdated ? t('chg.impact.backdated', { date: day(impact.earliestDate) }) : null}
      </Banner>
      {impact.flagged.length > 0 && (
        <ul className="erp-emp-matches" aria-label={t('chg.impact.periods')}>
          {impact.flagged.map((p, i) => (
            <li key={`${p.kind}-${p.from}-${i}`}><bdi>{day(p.from)} – {day(p.to)}</bdi> <span>{server(`hrm.impact.kind.${p.kind}`) ?? p.kind}</span> <strong>{p.locked ? t('chg.impact.locked') : t('chg.impact.recalc')}</strong></li>
          ))}
        </ul>
      )}
      {notes.length > 0 && <ul className="erp-emp-matches">{notes.map((n, i) => <li key={i}>{server(n.note) ?? n.note}</li>)}</ul>}
      {impact.terminationNeedsOverride && <Banner tone="danger" title={server('errors.hrm.employment.termination_in_locked_period') ?? t('emp.error.generic')}>{null}</Banner>}
      {(impact.openItems?.length ?? 0) > 0 && (
        <Banner tone="danger" title={t('chg.transfer.openItems')}>
          <ul className="erp-emp-matches">{impact.openItems?.map((k) => <li key={k}>{server(k) ?? k}</li>)}</ul>
        </Banner>
      )}
    </section>
  );
}
