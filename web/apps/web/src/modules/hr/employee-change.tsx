// The "Change" and "Correct" dialogs of an employment (slice S1.21b Build item 7; FR-HRM-EMP-03, GHR-04, FR-XM-05, FR-XM-32): kind, reason code, effective date and the job details that kind may change. The server's check
// runs first; for a date before today the answers of the modules (what would be recalculated, what is locked) are shown and must be confirmed before saving. A kind that needs approval says "sent for approval".
// "Correct" opens a correction (a new event that replaces the earlier one; nothing is edited in place) with the original's values.
import { useEffect, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, SelectField, TextAreaField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type ChangeBody, type ChangeCheck, type EmploymentAsOf, type TimelineEvent } from '../../api/employees';
import { AssignmentFields, emptyAssignment, fieldError, hasAssignment, ImpactPanel, ProblemBanner, sharesComplete, toAssignment, type AssignmentDraft } from './employee-change-parts';
import { CatalogueSelect, IsoDateField, nameOf } from './employee-pickers';
import { useRefusal } from './employees-common';
import { sharesFromStored } from './employee-cost-model';
import './employee-changes-messages';

/** The kinds the change service records (the server's list; a salary revision is recorded by the compensation screens, a separation by the separation screens). */
export const CHANGE_KINDS = ['promotion', 'demotion', 'transfer', 'grade_change', 'acting', 'secondment', 'confirmation', 'data_correction'] as const;
const NO_JOB_DETAILS = ['confirmation'];

/** Kinds that start an employment: a correction of one that has no pay group says so, as the hire form does. */
const STARTS = ['hire', 'rehire'];
const CAMEL: Record<string, keyof AssignmentDraft> = { org_unit_id: 'orgUnitId', branch_id: 'branchId', title: 'title', grade_id: 'gradeId', position_id: 'positionId', pay_group_id: 'payGroupId', fte: 'fte', location_id: 'locationId' };

/** The values of the event being corrected, as the form holds them. */
export function draftOf(event: TimelineEvent | null): { draft: AssignmentDraft; managerId: string | null } {
  const draft = emptyAssignment();
  const set = (event?.changes?.assignment ?? {}) as Record<string, unknown>;
  for (const [key, value] of Object.entries(set)) {
    const field = CAMEL[key];
    if (field && value !== null && value !== undefined) (draft as unknown as Record<string, unknown>)[field] = field === 'fte' ? String(value) : value;
  }
  draft.shares = sharesFromStored(set.cost_allocation);
  return { draft, managerId: typeof set.manager_employment_id === 'string' ? set.manager_employment_id : null };
}

export default function ChangeDialog({ employment, today, correcting, onClose }: { employment: EmploymentAsOf; today: string; correcting: TimelineEvent | null; onClose: () => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const original = useMemo(() => draftOf(correcting), [correcting]);
  const [kind, setKind] = useState<string>(correcting ? 'data_correction' : '');
  const [reason, setReason] = useState('');
  const [date, setDate] = useState(correcting?.effectiveDate ?? '');
  const [notes, setNotes] = useState('');
  const [draft, setDraft] = useState<AssignmentDraft>(original.draft);
  const [employeeType, setEmployeeType] = useState('');
  const [endDate, setEndDate] = useState('');
  const [noEnd, setNoEnd] = useState(false);
  const [checked, setChecked] = useState<{ body: string; result: ChangeCheck } | null>(null);
  const [confirmed, setConfirmed] = useState(false);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [missing, setMissing] = useState<Record<string, boolean>>({});
  const manager = useQuery({
    queryKey: ['hrm', 'manager-option', original.managerId], enabled: original.managerId !== null, retry: false,
    queryFn: async (): Promise<Option> => { const e = await employeesApi.employment(original.managerId ?? ''); const p = await employeesApi.person(e.personId); return { id: e.id, label: [p.firstName, p.lastName].filter(Boolean).join(' ') || e.employeeNo, detail: e.employeeNo }; },
  });
  useEffect(() => { if (manager.data) setDraft((d) => (d.manager ? d : { ...d, manager: manager.data })); }, [manager.data]);

  const kinds = (catalogue.data?.kinds ?? []).filter((k) => (correcting ? k.code === 'data_correction' : (CHANGE_KINDS as readonly string[]).includes(k.code)));
  const reasons = kinds.find((k) => k.code === kind)?.reasons ?? [];
  const body: ChangeBody = useMemo(() => {
    // The server keeps what the corrected change recorded: its pay group is sent only when another one is chosen, so one switched off since stops no other correction.
    // The same holds for the cost split: sent back unchanged it would count as one a person named (R-2207).
    const assignment = toAssignment(!correcting ? draft : {
      ...draft, ...(draft.payGroupId === original.draft.payGroupId ? { payGroupId: '' } : {}), ...(JSON.stringify(draft.shares) === JSON.stringify(original.draft.shares) ? { shares: [] } : {}),
    });
    return {
      kind, reasonCode: reason, effectiveDate: date,
      ...(notes.trim() ? { notes: notes.trim() } : {}), ...(correcting ? { correctsEventId: correcting.id } : {}),
      ...(hasAssignment(assignment) && !NO_JOB_DETAILS.includes(kind) ? { assignment } : {}),
      ...(kind === 'data_correction' && (employeeType || endDate || noEnd) ? { employment: { ...(employeeType ? { employeeType } : {}), ...(noEnd ? { clear: ['expectedEndDate'] } : endDate ? { expectedEndDate: endDate } : {}) } } : {}),
      rowVersion: employment.rowVersion,
    };
  }, [kind, reason, date, notes, draft, original, employeeType, endDate, noEnd, correcting, employment.rowVersion]);
  const key = JSON.stringify(body);
  const current = checked && checked.body === key ? checked.result : null;

  const done = async (message: string) => {
    toast.success(message);
    await Promise.all(['employment', 'as-of', 'timeline', 'section'].map((k) => queryClient.invalidateQueries({ queryKey: ['hrm', k] })));
    onClose();
  };
  const check = useMutation({
    mutationFn: () => employeesApi.checkChange(employment.id, body),
    onSuccess: (result) => { setChecked({ body: key, result }); setConfirmed(false); setProblem(null); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const save = useMutation({
    mutationFn: () => employeesApi.recordChange(employment.id, body),
    onSuccess: (r) => done(t(r.status === 'pending_approval' ? 'chg.sent' : 'chg.saved')),
    onError: (e) => { setProblem(e instanceof ApiProblem ? e : null); if (!(e instanceof ApiProblem)) toast.error(refusal(e)); },
  });
  const start = () => {
    const bad = { kind: kind === '', reason: reason === '', date: date === '', shares: !NO_JOB_DETAILS.includes(kind) && !sharesComplete(draft) };
    setMissing(bad);
    if (!Object.values(bad).some(Boolean)) { setProblem(null); check.mutate(); }
  };
  const need = current?.impact.backdated === true;
  const blocked = current?.impact.terminationNeedsOverride === true;
  const err = (name: string) => (missing[name] ? t('emp.error.required') : fieldError(problem, name, server));
  return (
    <Dialog title={correcting ? t('chg.correct.title') : t('chg.change.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (
        <>
          <Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button>
          {current
            ? <Button variant="primary" isPending={save.isPending} isDisabled={(need && !confirmed) || blocked} onPress={() => save.mutate()}>{t('chg.save')}</Button>
            : <Button variant="primary" isPending={check.isPending} onPress={start}>{t('chg.check')}</Button>}
        </>
      )}>
      <div className="erp-stack">
        {correcting && <Banner tone="info" title={t('chg.correct.note')}>{t('chg.correct.original', { kind: nameOf(kinds[0]?.name, lang, correcting.kind) })}</Banner>}
        <ProblemBanner problem={problem} />
        <div className="erp-emp-grid">
          {!correcting && <SelectField label={t('chg.field.kind')} isRequired options={kinds.map((k) => ({ id: k.code, label: nameOf(k.name, lang, k.code) }))} value={kind} onChange={(v) => { setKind(v); setReason(''); }} error={err('kind')} />}
          <CatalogueSelect label={t('chg.field.reason')} isRequired items={reasons} value={reason} onChange={setReason} error={err('reason') ?? fieldError(problem, 'reasonCode', server)} />
          <IsoDateField label={t('chg.field.date')} isRequired value={date} onChange={setDate} error={err('date') ?? fieldError(problem, 'effectiveDate', server)} />
        </div>
        {kind !== '' && !NO_JOB_DETAILS.includes(kind) && (
          <fieldset className="erp-stack"><legend className="erp-emp-h3">{t('chg.jobDetails')}</legend>
            <p className="erp-muted">{correcting ? t('chg.jobDetails.correcting') : t('chg.jobDetails.help')}</p>
            <AssignmentFields companyId={employment.companyId} draft={draft} onChange={(d) => setDraft(d)} problem={problem} asOf={date || today} recorded={correcting ? original.draft.payGroupId : undefined}
              {...(correcting && STARTS.includes(correcting.kind) ? {} : { present: employment.assignment ?? {} })} />
            {kind === 'data_correction' && <CatalogueSelect label={t('emp.field.employeeType')} items={catalogue.data?.employeeTypes ?? []} value={employeeType} onChange={setEmployeeType} error={fieldError(problem, 'employeeType', server)} />}
          </fieldset>
        )}
        {kind === 'data_correction' && (
          <div className="erp-emp-grid">
            {!noEnd && <IsoDateField label={t('emp.field.expectedEndDate')} help={t('emp.field.expectedEndDate.keep')} value={endDate} onChange={setEndDate} error={fieldError(problem, 'expectedEndDate', server)} />}
            <CheckboxField label={t('emp.field.expectedEndDate.none')} isSelected={noEnd} onChange={setNoEnd} />
          </div>
        )}
        {missing.shares && <Banner tone="danger" title={t('emp.cost.incomplete')}>{null}</Banner>}
        <TextAreaField label={t('chg.field.notes')} value={notes} onChange={setNotes} />
        {current && (
          <>
            <Banner tone={current.needsApproval ? 'warning' : 'success'} title={current.needsApproval ? t('chg.willBeSent') : current.status === 'approved' ? t('chg.willBeFuture') : t('chg.willApply')}>{null}</Banner>
            <ImpactPanel impact={current.impact} />
            {need && <CheckboxField label={t('chg.impact.confirm')} isSelected={confirmed} onChange={setConfirmed} />}
          </>
        )}
      </div>
    </Dialog>
  );
}


