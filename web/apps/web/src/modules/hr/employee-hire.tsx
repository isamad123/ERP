// The hire form (slice S1.21a Build items 2 and 3; FR-HRM-EMP-02, -04, -07, -18, FR-ADM-UXA-05, GHR-02): six steps, a draft kept on the server every few seconds and when a step is left, so closing the browser
// loses nothing (the draft is the owner's alone and is deleted when the hire is done). A refused hire says why in the server's words: a duplicate identifier names the person only when the server
// allows it; a possible duplicate (same name and birth date) offers "same person" (hire as an existing person) or "different person" (hire and send the pair to HR's review queue).
import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type PersonMatch } from '../../api/employees';
import { useShell } from '../../shell/context';
import { emptyHire, firstProblemStep, fromDraft, stepProblems, STEPS, toBankBody, toHireBody, type HireForm } from './employee-hire-model';
import { StepBody, useProblemText } from './employee-hire-steps';
import { DRAFTS_KEY, EMPLOYEES_PATH } from './employees-common';
import './employees-messages';
import './employees.css';

// S1.86 (FR-HRM-PAY-04): after the hire is saved, a person who may give salaries is offered the salary; it is a call of its own, so the hire never fails because of it.
const SalaryAfterHire = lazy(() => import('../payroll/salary-tab').then((m) => ({ default: m.SalaryAfterHire })));
const SALARY_RIGHTS = ['hrm.pay.compensation.read', 'hrm.compensation_assignments.create', 'hrm.compensation_lines.create', 'hrm.salary_structures.read'];

const AUTOSAVE_MS = 4000;
const POSSIBLE = 'errors.hrm.person.possible_duplicates';
const IDENTIFIER = 'errors.hrm.identifier.duplicate';

export default function HireScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [params] = useSearchParams();
  useDocumentTitle(t('emp.hire.title'));
  const draftId = params.get('draft');
  const drafts = useQuery({ queryKey: DRAFTS_KEY, queryFn: ({ signal }) => employeesApi.drafts(signal), enabled: draftId !== null });
  if (!can('hrm.employments.create')) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><EmptyState title={t('emp.hire.denied')} /></div>;
  if (draftId !== null && drafts.isPending) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><Skeleton /></div>;
  if (draftId !== null && drafts.isError) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><ErrorPanel message={t('emp.error.load')} /></div>;
  const found = draftId !== null ? drafts.data?.find((d) => d.id === draftId) : undefined;
  if (draftId !== null && !found) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><EmptyState title={t('emp.drafts.gone')}>{t('emp.drafts.gone.body')}</EmptyState></div>;
  return <HireWizard initial={found ? fromDraft(found.data) : emptyHire()} recordId={found?.recordId ?? null} draftRow={found?.id ?? null} writable={writable} />;
}

function HireWizard({ initial, recordId, draftRow, writable }: { initial: HireForm; recordId: string | null; draftRow: string | null; writable: boolean }) {
  const { t, server } = useText();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, capabilities } = useShell();
  const [hired, setHired] = useState<string | null>(null);
  const [form, setForm] = useState<HireForm>(initial);
  const [own, setOwn] = useState<Record<string, string>>({});
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [saved, setSaved] = useState<'idle' | 'saving' | 'saved' | 'failed'>('idle');
  const key = useRef(recordId ?? crypto.randomUUID());
  const draftId = useRef<string | null>(draftRow);
  const dirty = useRef(false);
  const chain = useRef<Promise<unknown>>(Promise.resolve());
  const formRef = useRef(form);
  formRef.current = form;

  const save = useCallback((): Promise<unknown> => {
    if (!dirty.current) return chain.current;
    dirty.current = false;
    setSaved('saving');
    const next = chain.current.then(() => employeesApi.saveDraft(formRef.current as unknown as Record<string, unknown>, key.current))
      .then((d) => { draftId.current = d.id; setSaved('saved'); })
      .catch(() => { dirty.current = true; setSaved('failed'); });
    chain.current = next;
    return next;
  }, []);

  const set = useCallback((patch: Partial<HireForm>) => { dirty.current = true; setOwn({}); setForm((f) => ({ ...f, ...patch })); }, []);
  useEffect(() => {
    if (!dirty.current) return undefined;
    const timer = window.setTimeout(() => { void save(); }, AUTOSAVE_MS);
    return () => window.clearTimeout(timer);
  }, [form, save]);

  const step = STEPS[form.step] ?? 'person';
  const stepRef = useRef<HTMLElement>(null);
  const { numbers } = useLocaleSettings();
  // S1.79b: the summary at the top names each field as the form does (the server may answer a path such as "person.firstName").
  const fieldLabel = (field: string) => {
    const name = field.replace(/\[\d+\]/g, '').split('.').pop() ?? field;
    return FIELD_LABELS.has(name) ? t(`emp.field.${FIELD_LABEL_KEYS[name] ?? name}` as MessageKey) : field;
  };
  const problems = useProblemText(own, problem?.fieldErrors ?? {});

  const go = (to: number) => { dirty.current = true; setForm((f) => ({ ...f, step: to })); void save(); };
  const next = () => {
    const found = stepProblems(form, step);
    if (Object.keys(found).length) { setOwn(found); return; }
    setOwn({});
    go(Math.min(form.step + 1, STEPS.length - 1));
  };

  const hire = useMutation({
    mutationFn: async () => {
      const result = await employeesApi.hire(toHireBody(form));
      const id = result.employment?.id ?? result.id ?? '';
      const bank = toBankBody(form);
      let bankFailed = false;
      if (bank && id) { try { await employeesApi.changeBank(id, bank); } catch { bankFailed = true; } }
      await chain.current;
      if (draftId.current) await employeesApi.deleteDraft(draftId.current).catch(() => undefined);
      return { id, bankFailed };
    },
    onSuccess: async ({ id, bankFailed }) => {
      dirty.current = false;
      toast.success(t('emp.hire.done'));
      if (bankFailed) toast.error(t('emp.hire.bankFailed'));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'employees'] });
      await queryClient.invalidateQueries({ queryKey: DRAFTS_KEY });
      const payroll = id !== '' && capabilities.features.includes('hrm.payroll');
      if (payroll && SALARY_RIGHTS.every((p) => can(p, form.companyId))) { setHired(id); return; }
      if (payroll) toast.info(t('emp.hire.salaryLater'));
      void navigate(id ? `${EMPLOYEES_PATH}/${id}` : EMPLOYEES_PATH);
    },
    onError: (e) => {
      const refused = e instanceof ApiProblem ? e : null;
      setProblem(refused);
      const own = firstProblemStep(form);
      if (refused && Object.keys(refused.fieldErrors).length > 0) {
        const fields = Object.keys(refused.fieldErrors);
        const byStep = STEPS.findIndex((s) => s !== 'review' && fields.some((f) => STEP_FIELDS[s]?.includes(f.replace(/\[\d+\]/g, '').split('.').pop() ?? '')));
        go(byStep >= 0 ? byStep : Math.max(own, 0));
      }
    },
  });

  const submit = () => {
    const bad = firstProblemStep(form);
    if (bad >= 0) { setOwn(stepProblems(form, STEPS[bad] ?? 'person')); go(bad); return; }
    setProblem(null);
    hire.mutate();
  };

  const matches = ((problem?.extensions.matches ?? []) as PersonMatch[]);
  const chooseSame = (m: PersonMatch) => { if (m.personId) { set({ personId: m.personId, personLabel: m.name ?? m.personNo ?? '', duplicates: '' }); setProblem(null); } };
  const chooseDifferent = () => { set({ duplicates: 'review' }); setProblem(null); window.setTimeout(() => hire.mutate(), 0); };

  const general = problem && problem.key !== POSSIBLE && problem.key !== IDENTIFIER && Object.keys(problem.fieldErrors).length === 0 ? (server(problem.key) ?? t('emp.error.generic')) : null;
  const savedText = useMemo(() => t(`emp.draft.${saved}` as MessageKey), [saved, t]);

  if (hired) {
    return (
      <Suspense fallback={<div className="erp-page"><Skeleton /></div>}>
        <SalaryAfterHire employmentId={hired} companyId={form.companyId} joiningDate={form.joiningDate} onDone={() => { void navigate(`${EMPLOYEES_PATH}/${hired}`); }} />
      </Suspense>
    );
  }

  return (
    <div className="erp-page">
      <PageHeader title={t('emp.hire.title')} description={t('emp.hire.description')}
        breadcrumbs={[{ label: t('emp.title'), href: EMPLOYEES_PATH }, { label: t('emp.hire.title') }]} />
      {Object.keys(own).length > 0 && (
        <Banner tone="danger" title={t('emp.hire.problems', { count: Object.keys(own).length, shown: formatInteger(Object.keys(own).length, numbers) })}>
          <ul className="erp-emp-problems">
            {Object.entries(own).map(([field, key]) => (
              <li key={field}>
                <Button variant="quiet" onPress={() => focusField(stepRef.current, fieldLabel(field))}>{`${fieldLabel(field)}: ${t(key as MessageKey)}`}</Button>
              </li>
            ))}
          </ul>
        </Banner>
      )}
      <ol className="erp-emp-steps" aria-label={t('emp.hire.steps')}>
        {STEPS.map((s, i) => (
          <li key={s} {...(i === form.step ? { 'aria-current': 'step' as const } : {})} data-done={i < form.step}>{t(`emp.step.${s}` as MessageKey)}</li>
        ))}
      </ol>
      <p className="erp-emp-saved" role="status" aria-live="polite">{savedText}</p>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {problem && Object.keys(problem.fieldErrors).length > 0 && (
        <Banner tone="danger" title={server(problem.key) ?? t('emp.error.generic')}>
          <ul>{Object.entries(problem.fieldErrors).map(([field, keys]) => (<li key={field}>{fieldLabel(field)}: {keys.map((k) => server(k) ?? k).join(' ')}</li>))}</ul>
        </Banner>
      )}
      {problem?.key === IDENTIFIER && (
        <Banner tone="danger" title={server(IDENTIFIER) ?? t('emp.error.generic')}>
          <DuplicateMatches matches={matches} onSame={chooseSame} />
          <Button variant="secondary" onPress={() => go(1)}>{t('emp.dup.fixIdentifier')}</Button>
        </Banner>
      )}
      {problem?.key === POSSIBLE && (
        <Banner tone="warning" title={t('emp.dup.possible')}>
          <p>{server(POSSIBLE)}</p>
          <DuplicateMatches matches={matches} onSame={chooseSame} />
          <Button variant="secondary" onPress={chooseDifferent}>{t('emp.dup.different')}</Button>
        </Banner>
      )}
      <section ref={stepRef} aria-label={t(`emp.step.${step}` as MessageKey)} className="erp-emp-step">
        <StepBody step={step} props={{ form, set, error: problems }} />
      </section>
      <div className="erp-row erp-wrap">
        <Button variant="quiet" isDisabled={form.step === 0} onPress={() => go(form.step - 1)}>{t('emp.hire.back')}</Button>
        {step !== 'review' && <Button variant="primary" onPress={next}>{t('emp.hire.next')}</Button>}
        {step === 'review' && <Button variant="primary" isPending={hire.isPending} isDisabled={!writable} onPress={submit}>{t('emp.hire.submit')}</Button>}
        <Button variant="quiet" onPress={() => { void save(); void navigate(EMPLOYEES_PATH); }}>{t('emp.hire.saveLeave')}</Button>
      </div>
    </div>
  );
}

/** The fields that have a text `emp.field.<name>`, and those whose text has another name. */
const FIELD_LABEL_KEYS: Record<string, string> = { companyId: 'company', orgUnitId: 'orgUnit', branchId: 'branch', bankId: 'bank', managerEmploymentId: 'manager' };
const FIELD_LABELS = new Set(['firstName', 'middleName', 'lastName', 'nameLocal', 'fatherOrSpouseName', 'gender', 'dateOfBirth', 'maritalStatus', 'idKind', 'idCountry', 'countryCode', 'idValue', 'idExpiry',
  'mobile', 'emailPersonal', 'employeeType', 'joiningDate', 'employeeNo', 'title', 'paymentMode', 'accountTitle', 'iban', 'accountNumber', ...Object.keys(FIELD_LABEL_KEYS)]);

/** Moves the keyboard to the field with this label in the step on show. */
function focusField(step: HTMLElement | null, label: string) {
  const found = Array.from(step?.querySelectorAll<HTMLElement>('.erp-label') ?? []).find((l) => l.textContent?.startsWith(label));
  found?.parentElement?.querySelector<HTMLElement>('input, textarea, button, [role="spinbutton"]')?.focus();
}

/** Which form fields belong to which step: the server's field errors send the person back to the right one. */
const STEP_FIELDS: Record<string, string[]> = {
  person: ['firstName', 'middleName', 'lastName', 'nameLocal', 'fatherOrSpouseName', 'gender', 'dateOfBirth', 'maritalStatus', 'duplicates'],
  identifiers: ['identifiers', 'kind', 'value', 'expiryDate', 'issueDate', 'countryCode'],
  contacts: ['contacts', 'addresses', 'address', 'mobile'],
  employment: ['companyId', 'employeeType', 'joiningDate', 'employeeNo', 'reasonCode', 'orgUnitId', 'branchId', 'title', 'managerEmploymentId', 'assignment', 'personId'],
};

function DuplicateMatches({ matches, onSame }: { matches: PersonMatch[]; onSame: (m: PersonMatch) => void }) {
  const { t } = useText();
  if (matches.length === 0) return null;
  return (
    <ul className="erp-emp-matches">
      {matches.map((m, i) => (
        <li key={`${m.personId ?? 'x'}-${i}`}>
          {m.inScope ? <span><bdi>{m.name}</bdi> <bdi>({m.personNo})</bdi></span> : <span>{t('emp.dup.hidden')}</span>}
          {m.inScope && m.personId && <Button variant="secondary" onPress={() => onSame(m)}>{t('emp.dup.same')}</Button>}
        </li>
      ))}
    </ul>
  );
}
