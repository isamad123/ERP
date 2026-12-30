// The transfer wizard and the rehire dialog (slice S1.21b Build item 8; FR-XM-30, FR-HRM-EMP-02, BR-01): a transfer to a sister company in four steps (where and when, the new assignment, the three carry-over choices with the
// receiving company's defaults, and a summary of what ends and what starts with the impact of the date); a rehire from a former employee's profile. The server's check runs before anything is saved; a transfer
// that leaves open items its carry-over does not carry is refused there and the items are listed. Both end on the new employment's profile.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, RadioGroupField, SelectField, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type CarryOver, type EmploymentAsOf, type RehireBody, type TransferBody, type TransferCheck } from '../../api/employees';
import { companyName, useShell } from '../../shell/context';
import { AssignmentFields, emptyAssignment, fieldError, ImpactPanel, ProblemBanner, sharesComplete, toAssignment, type AssignmentDraft } from './employee-change-parts';
import { CatalogueSelect, IsoDateField, usePayGroups } from './employee-pickers';
import { EMPLOYEES_PATH, useDay, useRefusal } from './employees-common';
import './employee-changes-messages';
import { useOwnFields } from '../organization/own-fields';

const CARRY = {
  service: ['keep', 'restart'],
  leave: ['carry', 'encash', 'lapse'],
  loans: ['carry', 'settle'],
} as const;
const STEPS = ['where', 'job', 'carry', 'summary'] as const;
type Step = (typeof STEPS)[number];

export function TransferWizard({ employment, onClose }: { employment: EmploymentAsOf; onClose: () => void }) {
  const { t, server } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const [step, setStep] = useState<Step>('where');
  const [toCompanyId, setToCompanyId] = useState('');
  const [date, setDate] = useState('');
  const [employeeType, setEmployeeType] = useState(employment.employeeType);
  const [draft, setDraft] = useState<AssignmentDraft>(emptyAssignment());
  const [endDate, setEndDate] = useState('');
  const [carry, setCarry] = useState<CarryOver>({});
  const [checked, setChecked] = useState<TransferCheck | null>(null);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [missing, setMissing] = useState<Record<string, boolean>>({});
  const body = (withCarry: boolean): TransferBody => ({
    toCompanyId, effectiveDate: date, ...(endDate ? { expectedEndDate: endDate } : {}), ...(employeeType ? { employeeType } : {}), assignment: toAssignment(draft), ...(withCarry ? { carryOver: carry } : {}), rowVersion: employment.rowVersion,
  });
  const check = useMutation({
    mutationFn: ({ withCarry }: { withCarry: boolean; next: Step }) => employeesApi.checkTransfer(employment.id, body(withCarry)),
    onSuccess: (r, v) => { setChecked(r); setCarry(v.withCarry ? carry : { ...r.carryOver }); setProblem(null); setStep(v.next); },
    onError: (e) => { setProblem(e instanceof ApiProblem ? e : null); if (!(e instanceof ApiProblem)) toast.error(refusal(e)); },
  });
  const save = useMutation({
    mutationFn: () => employeesApi.transfer(employment.id, body(true)),
    onSuccess: async (r) => {
      toast.success(t(r.status === 'pending_approval' ? 'chg.transfer.sent' : 'chg.transfer.done'));
      await queryClient.invalidateQueries({ queryKey: ['hrm'] });
      onClose();
      void navigate(`${EMPLOYEES_PATH}/${r.id}`);
    },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const companies = me.companies.filter((c) => c.id !== employment.companyId).map((c) => ({ id: c.id, label: companyName(c, lang) }));
  const need = (flags: Record<string, boolean>) => { setMissing(flags); return !Object.values(flags).some(Boolean); };
  const next = () => {
    if (step === 'where' && need({ company: toCompanyId === '', date: date === '' })) setStep('job');
    if (step === 'job' && need({ unit: draft.orgUnitId === '', branch: draft.branchId === '', title: draft.title.trim() === '', shares: !sharesComplete(draft) })) check.mutate({ withCarry: false, next: 'carry' });
    if (step === 'carry') check.mutate({ withCarry: true, next: 'summary' });
  };
  const day = useDay();
  const err = (name: string) => (missing[name] ? t('emp.error.required') : fieldError(problem, name, server));
  const open = (checked?.impact.openItems?.length ?? 0) > 0;
  const groups = usePayGroups(toCompanyId);
  const index = STEPS.indexOf(step);
  return (
    <Dialog title={t('chg.transfer.title')} drawer isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (
        <>
          <Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button>
          {index > 0 && <Button variant="secondary" onPress={() => setStep(STEPS[index - 1] as Step)}>{t('emp.hire.back')}</Button>}
          {step === 'summary'
            ? <Button variant="primary" isPending={save.isPending} isDisabled={open || checked?.impact.terminationNeedsOverride === true} onPress={() => save.mutate()}>{t('chg.transfer.save')}</Button>
            : <Button variant="primary" isPending={check.isPending} onPress={next}>{t('emp.hire.next')}</Button>}
        </>
      )}>
      <div className="erp-stack">
        <ol className="erp-emp-steps" aria-label={t('chg.transfer.steps')}>
          {STEPS.map((s, i) => <li key={s} data-done={i < index} {...(i === index ? { 'aria-current': 'step' as const } : {})}>{t(`chg.transfer.step.${s}` as MessageKey)}</li>)}
        </ol>
        <ProblemBanner problem={problem} />
        {step === 'where' && (
          <div className="erp-emp-grid">
            <SelectField label={t('chg.transfer.company')} isRequired options={companies} value={toCompanyId} onChange={(v) => { if (v !== toCompanyId) setDraft(emptyAssignment()); setToCompanyId(v); }} error={err('company') ?? fieldError(problem, 'toCompanyId', server)} help={companies.length === 0 ? t('chg.transfer.noCompany') : undefined} />
            <IsoDateField label={t('chg.transfer.date')} isRequired value={date} onChange={setDate} error={err('date') ?? fieldError(problem, 'effectiveDate', server)} />
            <CatalogueSelect label={t('emp.field.employeeType')} items={catalogue.data?.employeeTypes ?? []} value={employeeType} onChange={setEmployeeType} error={fieldError(problem, 'employeeType', server)} />
            <IsoDateField label={t('emp.field.expectedEndDate')} value={endDate} onChange={setEndDate} error={fieldError(problem, 'expectedEndDate', server)} />
          </div>
        )}
        {step === 'job' && (
          <>
            <p className="erp-muted">{t('chg.transfer.job.help')}</p>
            <AssignmentFields companyId={toCompanyId} draft={draft} onChange={setDraft} problem={problem} asOf={date} />
            {(missing.unit || missing.branch || missing.title) && <Banner tone="danger" title={t('chg.transfer.job.required')}>{null}</Banner>}
            {missing.shares && <Banner tone="danger" title={t('emp.cost.incomplete')}>{null}</Banner>}
          </>
        )}
        {step === 'carry' && checked && (
          <>
            <p className="erp-muted">{t('chg.transfer.carry.help')}</p>
            {(Object.keys(CARRY) as (keyof typeof CARRY)[]).map((k) => (
              <RadioGroupField key={k} label={t(`chg.carry.${k}` as MessageKey)} value={carry[k] ?? checked.carryOver[k]} onChange={(v) => setCarry((c) => ({ ...c, [k]: v }))}
                options={CARRY[k].map((o) => ({ id: o, label: t(`chg.carry.${k}.${o}` as MessageKey) }))} />
            ))}
          </>
        )}
        {step === 'summary' && checked && (
          <>
            <Banner tone={checked.needsApproval ? 'warning' : 'info'} title={checked.needsApproval ? t('chg.willBeSent') : t('chg.transfer.willApply')}>{null}</Banner>
            <div className="erp-emp-grid">
              <section className="erp-stack" aria-label={t('chg.transfer.ends')}>
                <h3 className="erp-emp-h3">{t('chg.transfer.ends')}</h3>
                <dl className="erp-emp-review"><div><dt>{t('emp.col.number')}</dt><dd><bdi>{employment.employeeNo}</bdi></dd></div><div><dt>{t('emp.field.separationDate')}</dt><dd>{day(checked.separationDate)}</dd></div></dl>
              </section>
              <section className="erp-stack" aria-label={t('chg.transfer.starts')}>
                <h3 className="erp-emp-h3">{t('chg.transfer.starts')}</h3>
                <dl className="erp-emp-review">
                  <div><dt>{t('emp.col.company')}</dt><dd>{companies.find((c) => c.id === toCompanyId)?.label ?? ''}</dd></div>
                  <div><dt>{t('chg.transfer.date')}</dt><dd>{day(date)}</dd></div>
                  <div><dt>{t('chg.transfer.serviceStart')}</dt><dd>{day(checked.serviceStartDate)}</dd></div>
                  <div><dt>{t('emp.field.title')}</dt><dd>{draft.title}</dd></div>
                  {endDate && <div><dt>{t('emp.field.expectedEndDate')}</dt><dd>{day(endDate)}</dd></div>}
                  {groups.may && <div><dt>{t('emp.field.payGroup')}</dt><dd>{draft.payGroupId ? groups.nameOfGroup(draft.payGroupId) : t('emp.payGroup.warning')}</dd></div>}
                </dl>
              </section>
            </div>
            <dl className="erp-emp-review" aria-label={t('chg.transfer.carry.title')}>
              {(Object.keys(CARRY) as (keyof typeof CARRY)[]).map((k) => (<div key={k}><dt>{t(`chg.carry.${k}` as MessageKey)}</dt><dd>{t(`chg.carry.${k}.${checked.carryOver[k]}` as MessageKey)}</dd></div>))}
            </dl>
            <ImpactPanel impact={checked.impact} />
          </>
        )}
      </div>
    </Dialog>
  );
}

export function RehireDialog({ former, onClose }: { former: EmploymentAsOf; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const [joining, setJoining] = useState('');
  const [service, setService] = useState('');
  const [endDate, setEndDate] = useState('');
  const [reason, setReason] = useState('rejoining');
  const [employeeType, setEmployeeType] = useState(former.employeeType);
  const [notes, setNotes] = useState('');
  const [draft, setDraft] = useState<AssignmentDraft>(emptyAssignment());
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [missing, setMissing] = useState<Record<string, boolean>>({});
  const own = useOwnFields('hrm.employments', former.companyId); // the new employment's own fields (gap part G16)
  const reasons = catalogue.data?.kinds.find((k) => k.code === 'rehire')?.reasons ?? [];
  const save = useMutation({
    mutationFn: () => {
      const body: RehireBody = { companyId: former.companyId, joiningDate: joining, ...(employeeType ? { employeeType } : {}), reasonCode: reason, ...(service ? { serviceStartDate: service } : {}), ...(endDate ? { expectedEndDate: endDate } : {}), ...(notes.trim() ? { notes: notes.trim() } : {}), assignment: toAssignment(draft), ...(own.body ? { custom: own.body } : {}) };
      return employeesApi.rehire(former.id, body);
    },
    onSuccess: async (r) => { toast.success(t('chg.rehire.done')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onClose(); void navigate(`${EMPLOYEES_PATH}/${r.id}`); },
    onError: (e) => { own.refused(e); setProblem(e instanceof ApiProblem ? e : null); if (!(e instanceof ApiProblem)) toast.error(refusal(e)); },
  });
  const submit = () => {
    const bad = { joining: joining === '', unit: draft.orgUnitId === '', branch: draft.branchId === '', title: draft.title.trim() === '', shares: !sharesComplete(draft) };
    setMissing(bad);
    const filled = own.check();
    if (!Object.values(bad).some(Boolean) && filled) { setProblem(null); save.mutate(); }
  };
  return (
    <Dialog title={t('chg.rehire.title')} drawer isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={save.isPending} isDisabled={!own.ready} onPress={submit}>{t('chg.rehire.save')}</Button></>)}>
      <div className="erp-stack">
        <p className="erp-muted">{t('chg.rehire.help')}</p>
        <ProblemBanner problem={problem} />
        <div className="erp-emp-grid">
          <IsoDateField label={t('emp.field.joiningDate')} isRequired value={joining} onChange={setJoining} error={missing.joining ? t('emp.error.required') : fieldError(problem, 'joiningDate', server)} />
          <IsoDateField label={t('chg.rehire.serviceStart')} value={service} onChange={setService} error={fieldError(problem, 'serviceStartDate', server)} />
          <IsoDateField label={t('emp.field.expectedEndDate')} value={endDate} onChange={setEndDate} error={fieldError(problem, 'expectedEndDate', server)} />
          <CatalogueSelect label={t('chg.field.reason')} items={reasons} value={reason} onChange={setReason} error={fieldError(problem, 'reasonCode', server)} />
          <CatalogueSelect label={t('emp.field.employeeType')} items={catalogue.data?.employeeTypes ?? []} value={employeeType} onChange={setEmployeeType} error={fieldError(problem, 'employeeType', server)} />
        </div>
        <AssignmentFields companyId={former.companyId} draft={draft} onChange={setDraft} problem={problem} asOf={joining} />
        {own.section(true)}
        {(missing.unit || missing.branch || missing.title) && <Banner tone="danger" title={t('chg.transfer.job.required')}>{null}</Banner>}
        {missing.shares && <Banner tone="danger" title={t('emp.cost.incomplete')}>{null}</Banner>}
        <TextAreaField label={t('chg.field.notes')} value={notes} onChange={setNotes} />
      </div>
    </Dialog>
  );
}
