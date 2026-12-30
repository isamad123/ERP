// The hire form (slice S1.21a Build items 2 and 3; FR-HRM-EMP-02, -04, -07, -18, FR-ADM-UXA-05, GHR-02): six steps, a draft kept on the server every few seconds and when a step is left, so closing the browser
// loses nothing (the draft is the owner's alone and is deleted when the hire is done). A refused hire says why in the server's words: a duplicate identifier names the person only when the server
// allows it; a possible duplicate (same name and birth date) offers "same person" (hire as an existing person) or "different person" (hire and send the pair to HR's review queue).
import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useNavigate, useSearchParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, unclear } from '../../api/client';
import { useAnswerWords } from '../../app/answer';
import { employeesApi, type PersonMatch } from '../../api/employees';
import { useShell } from '../../shell/context';
import { emptyHire, firstProblemStep, fromDraft, stepProblems, STEPS, toBankBody, toHireBody, type HireForm, type Problems, type Step } from './employee-hire-model';
import { StepBody, useProblemText } from './employee-hire-steps';
import { useOwnFields } from '../organization/own-fields';
import { DRAFTS_KEY, EMPLOYEES_PATH } from './employees-common';
import './employees-messages';
import './employees.css';

// S1.86 (FR-HRM-PAY-04): after the hire is saved, a person who may give salaries goes to the salary step, an address of its own (it survives a reload and needs no draft, review M1).
const SALARY_RIGHTS = ['hrm.pay.compensation.read', 'hrm.compensation_assignments.create', 'hrm.compensation_lines.create', 'hrm.salary_structures.read'];

/** What an accepted offer brings to this form (G15, R-3529): its steps, its own parts of them and its own way to save. No unfinished hire is kept: the offer fills the form again. */
export interface OfferContext {
  id: string; steps: readonly Step[]; move: boolean; note: string;
  problems: (step: Step) => Problems;
  part: (step: Step, form: HireForm, error: (field: string) => string | null, set: (patch: Partial<HireForm>) => void) => ReactNode;
  review: [string, string][];
  hire: (form: HireForm) => Promise<Taken>;
  /** What stands when no clear answer came or somebody was faster (R-3575): the hire as it is recorded, or null while there is none. */
  check: () => Promise<Taken | null>;
  /** What can be done about a refusal, shown under it. */
  help: (problem: ApiProblem | null) => ReactNode;
}
export interface Taken { id: string; done: string; pay: string | null; failed: boolean }

const HireFromOffer = lazy(() => import('./employee-hire-offer'));

const AUTOSAVE_MS = 4000;
const POSSIBLE = 'errors.hrm.person.possible_duplicates';
const IDENTIFIER = 'errors.hrm.identifier.duplicate';

export default function HireScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [params] = useSearchParams();
  useDocumentTitle(t('emp.hire.title'));
  const draftId = params.get('draft');
  const offerId = params.get('offer');
  const employee = params.get('employee');
  const drafts = useQuery({ queryKey: DRAFTS_KEY, queryFn: ({ signal }) => employeesApi.drafts(signal), enabled: draftId !== null });
  if (!can('hrm.employments.create')) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><EmptyState title={t('emp.hire.denied')} /></div>;
  if (offerId !== null) return <Suspense fallback={<div className="erp-page"><Skeleton /></div>}><HireFromOffer key={`${offerId} ${employee}`} offerId={offerId} employee={employee} /></Suspense>;
  if (draftId !== null && drafts.isPending) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><Skeleton /></div>;
  if (draftId !== null && drafts.isError) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><ErrorPanel message={t('emp.error.load')} /></div>;
  const found = draftId !== null ? drafts.data?.find((d) => d.id === draftId) : undefined;
  if (draftId !== null && !found) return <div className="erp-page"><PageHeader title={t('emp.hire.title')} /><EmptyState title={t('emp.drafts.gone')}>{t('emp.drafts.gone.body')}</EmptyState></div>;
  return <HireWizard initial={found ? fromDraft(found.data) : emptyHire()} recordId={found?.recordId ?? null} draftRow={found?.id ?? null} writable={writable} />;
}

export function HireWizard({ initial, recordId, draftRow, writable, offer }: { initial: HireForm; recordId: string | null; draftRow: string | null; writable: boolean; offer?: OfferContext }) {
  const { t, server } = useText();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, capabilities } = useShell();
  const [form, setForm] = useState<HireForm>(initial);
  const [own, setOwn] = useState<Record<string, string>>({});
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [unsure, setUnsure] = useState<string | null>(null);
  const words = useAnswerWords(t('emp.error.generic'));
  const [saved, setSaved] = useState<'idle' | 'saving' | 'saved' | 'failed'>('idle');
  const key = useRef(recordId ?? crypto.randomUUID());
  const draftId = useRef<string | null>(draftRow);
  const dirty = useRef(false);
  const chain = useRef<Promise<unknown>>(Promise.resolve());
  const formRef = useRef(form);
  formRef.current = form;

  const save = useCallback((): Promise<unknown> => {
    if (!dirty.current || offer) return chain.current;
    dirty.current = false;
    setSaved('saving');
    const next = chain.current.then(() => employeesApi.saveDraft(formRef.current as unknown as Record<string, unknown>, key.current))
      .then((d) => { draftId.current = d.id; setSaved('saved'); })
      .catch(() => { dirty.current = true; setSaved('failed'); });
    chain.current = next;
    return next;
  }, [offer]);

  const set = useCallback((patch: Partial<HireForm>) => { dirty.current = true; setOwn({}); setForm((f) => ({ ...f, ...patch })); }, []);
  useEffect(() => {
    if (!dirty.current) return undefined;
    const timer = window.setTimeout(() => { void save(); }, AUTOSAVE_MS);
    return () => window.clearTimeout(timer);
  }, [form, save]);

  // The customer's own fields of the new person and the new employment (gap part G16); a move makes neither, and an existing person keeps theirs.
  const personFields = useOwnFields('hrm.persons', null, { anyCompany: true, enabled: !offer?.move && !form.personId, held: form.personCustom, hold: (personCustom) => set({ personCustom }) });
  const jobFields = useOwnFields('hrm.employments', form.companyId, { enabled: !offer?.move, held: form.custom, hold: (custom) => set({ custom }) });
  const ownOf = (s: Step) => (s === 'person' && !form.personId ? personFields : s === 'employment' && !offer?.move ? jobFields : null);
  const steps: readonly Step[] = offer?.steps ?? STEPS;
  const problemsOf = (s: Step): Problems => ({ ...stepProblems(form, s, offer?.move), ...offer?.problems(s) });
  const firstBad = () => firstProblemStep(form, steps, offer?.problems, offer?.move);
  const step = steps[form.step] ?? 'review';
  const stepRef = useRef<HTMLElement>(null);
  const { numbers, locale } = useLocaleSettings();
  // S1.79b: the summary at the top names each field as the form does (the server may answer a path such as "person.firstName").
  const fieldLabel = (field: string) => {
    const custom = field.startsWith('custom.') ? [...jobFields.defined, ...personFields.defined].find((d) => d.fieldKey === field.slice('custom.'.length)) : undefined;
    if (custom) return custom.label[locale] ?? custom.label.en ?? custom.fieldKey;
    const name = field.replace(/\[\d+\]/g, '').split('.').pop() ?? field;
    return FIELD_LABELS.has(name) ? t(`emp.field.${FIELD_LABEL_KEYS[name] ?? name}` as MessageKey) : field;
  };
  const problems = useProblemText(own, problem?.fieldErrors ?? {});

  const go = (to: number) => { dirty.current = true; setForm((f) => ({ ...f, step: to })); void save(); };
  const next = () => {
    const found = problemsOf(step);
    const filled = ownOf(step)?.check() ?? true;
    if (Object.keys(found).length || !filled) { setOwn(found); return; }
    setOwn({});
    go(Math.min(form.step + 1, steps.length - 1));
  };

  /** The form with the own fields as they are sent: only the editable ones with a value, defaults included. */
  const toSend = (): HireForm => ({ ...form, custom: jobFields.body ?? {}, personCustom: form.personId ? {} : personFields.body ?? {} });

  const hire = useMutation({
    mutationFn: async () => {
      let taken: Taken | null = null;
      let mine = true;
      if (offer) {
        // After an answer that did not come the offer is read before anything is sent again (R-2810, R-3575).
        if (unsure) taken = await offer.check();
        try { taken ??= await offer.hire(toSend()); } catch (e) {
          if (!unclear(e) && !(e instanceof ApiProblem && e.status === 409)) throw e;
          taken = await offer.check().catch(() => null);
          if (!taken) throw e;
          mine = unclear(e); // a clear "no" and yet carried out: somebody else was faster, and what was typed here is not added to theirs
        }
      }
      const result = taken ? null : await employeesApi.hire(toHireBody(toSend()));
      const id = taken?.id ?? result?.employment?.id ?? result?.id ?? '';
      const bank = toBankBody(form);
      let bankSaid: MessageKey | null = bank && !mine ? 'emp.hire.bankNotSent' : null;
      if (bank && id && mine) { try { await employeesApi.changeBank(id, bank); } catch (e) { bankSaid = unclear(e) ? 'emp.hire.bankUnsure' : 'emp.hire.bankFailed'; } }
      await chain.current;
      if (draftId.current) await employeesApi.deleteDraft(draftId.current).catch(() => undefined);
      return { id, bankSaid, taken };
    },
    onSuccess: async ({ id, bankSaid, taken }) => {
      dirty.current = false;
      toast.success(taken?.done ?? t('emp.hire.done'));
      if (taken?.pay) { if (taken.failed) toast.error(taken.pay); else toast.info(taken.pay); }
      if (bankSaid) toast.error(t(bankSaid));
      const payroll = !taken && id !== '' && capabilities.features.includes('hrm.payroll');
      const salary = payroll && SALARY_RIGHTS.every((p) => can(p, form.companyId));
      if (payroll && !salary) toast.info(t('emp.hire.salaryLater'));
      // Away from the form first: the draft is gone, and the form of a draft that is gone says so.
      await navigate(salary ? `${EMPLOYEES_PATH}/new/salary/${id}` : id ? `${EMPLOYEES_PATH}/${id}?hired` : EMPLOYEES_PATH, { replace: true });
      void queryClient.invalidateQueries({ queryKey: ['hrm', 'employees'] });
      void queryClient.invalidateQueries({ queryKey: DRAFTS_KEY });
      if (taken) void queryClient.invalidateQueries({ queryKey: ['hrm', 'recruitment'] });
    },
    onError: (e) => {
      const refused = e instanceof ApiProblem ? e : null;
      if (unclear(e)) { setProblem(null); setUnsure(words(e)); return; }
      setUnsure(null);
      setProblem(refused);
      if (refused) { personFields.refused(refused); jobFields.refused(refused); }
      const own = firstBad();
      if (refused && Object.keys(refused.fieldErrors).length > 0) {
        const fields = Object.keys(refused.fieldErrors);
        const byStep = steps.findIndex((s) => s !== 'review' && fields.some((f) => STEP_FIELDS[s]?.includes(f.replace(/\[\d+\]/g, '').split('.').pop() ?? '')));
        const custom = fields.find((f) => f.startsWith('custom.'))?.slice('custom.'.length);
        const ofOwn = custom ? steps.indexOf(personFields.defined.some((d) => d.fieldKey === custom) ? 'person' : 'employment') : -1;
        go(byStep >= 0 ? byStep : ofOwn >= 0 ? ofOwn : Math.max(own, 0));
      }
    },
  });

  // Sent once however often it is pressed.
  const running = useRef(false);
  const send = () => {
    if (running.current) return;
    running.current = true;
    hire.mutate(undefined, { onSettled: () => { running.current = false; } });
  };
  const submit = () => {
    const bad = firstBad();
    if (bad >= 0) { setOwn(problemsOf(steps[bad] ?? 'person')); go(bad); return; }
    // A compulsory own field left empty (a draft opened at the last step): back to the step that holds it.
    const empty = (['person', 'employment'] as const).find((s) => ownOf(s)?.check() === false);
    if (empty) { go(steps.indexOf(empty)); return; }
    setProblem(null);
    send();
  };

  const matches = ((problem?.extensions.matches ?? []) as PersonMatch[]);
  const chooseSame = (m: PersonMatch) => { if (m.personId) { set({ personId: m.personId, personLabel: m.name ?? m.personNo ?? '', duplicates: '' }); setProblem(null); } };
  const chooseDifferent = () => { set({ duplicates: 'review' }); setProblem(null); window.setTimeout(send, 0); };

  const general = problem && problem.key !== POSSIBLE && problem.key !== IDENTIFIER && Object.keys(problem.fieldErrors).length === 0 ? (server(problem.key) ?? t('emp.error.generic')) : null;
  const savedText = useMemo(() => t(`emp.draft.${saved}` as MessageKey), [saved, t]);

  return (
    <div className="erp-page">
      <PageHeader title={t(offer ? 'emp.offer.title' : 'emp.hire.title')} description={offer ? offer.note : t('emp.hire.description')}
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
        {steps.map((s, i) => (
          <li key={s} {...(i === form.step ? { 'aria-current': 'step' as const } : {})} data-done={i < form.step}>{t(`emp.step.${s}` as MessageKey)}</li>
        ))}
      </ol>
      <p className="erp-emp-saved" role="status" aria-live="polite">{offer ? t('emp.offer.notKept') : savedText}</p>
      {unsure && <Banner tone="warning" title={unsure}>{t(offer ? 'emp.offer.unsure' : 'emp.hire.unsure')}</Banner>}
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {offer?.help(problem)}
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
        <StepBody step={step} props={{ form, set, error: problems, fixed: offer ? (offer.move ? 'move' : 'hire') : undefined, more: offer?.review }} />
        {offer?.part(step, form, problems, set)}
        {ownOf(step)?.section(writable)}
      </section>
      <div className="erp-row erp-wrap">
        <Button variant="quiet" isDisabled={form.step === 0} onPress={() => go(form.step - 1)}>{t('emp.hire.back')}</Button>
        {step !== 'review' && <Button variant="primary" onPress={next}>{t('emp.hire.next')}</Button>}
        {step === 'review' && <Button variant="primary" isPending={hire.isPending} isDisabled={!writable || !personFields.ready || !jobFields.ready} onPress={submit}>{t(offer?.move ? 'emp.offer.move.submit' : 'emp.hire.submit')}</Button>}
        <Button variant="quiet" onPress={() => { void save(); void navigate(offer ? `/recruitment?offer=${offer.id}` : EMPLOYEES_PATH); }}>{t(offer ? 'emp.offer.leave' : 'emp.hire.saveLeave')}</Button>
      </div>
    </div>
  );
}

/** The fields that have a text `emp.field.<name>`, and those whose text has another name. */
const FIELD_LABEL_KEYS: Record<string, string> = { companyId: 'company', orgUnitId: 'orgUnit', branchId: 'branch', bankId: 'bank', managerEmploymentId: 'manager', payGroupId: 'payGroup', structureId: 'structure', moveKind: 'moveKind', moveReason: 'moveReason', payFrom: 'payFrom', positionId: 'position', gradeId: 'grade', locationId: 'workPlace', expectedEndDate: 'expectedEndDate', costAllocation: 'cost' };
const FIELD_LABELS = new Set(['firstName', 'middleName', 'lastName', 'nameLocal', 'fatherOrSpouseName', 'gender', 'dateOfBirth', 'maritalStatus', 'idKind', 'idCountry', 'countryCode', 'idValue', 'idExpiry', 'nationalityCode',
  'mobile', 'emailPersonal', 'employeeType', 'joiningDate', 'employeeNo', 'title', 'paymentMode', 'accountTitle', 'iban', 'accountNumber', ...Object.keys(FIELD_LABEL_KEYS)]);

/** Moves the keyboard to the field with this label in the step on show. */
function focusField(step: HTMLElement | null, label: string) {
  const found = Array.from(step?.querySelectorAll<HTMLElement>('.erp-label') ?? []).find((l) => l.textContent?.startsWith(label));
  found?.parentElement?.querySelector<HTMLElement>('input, textarea, button, [role="spinbutton"]')?.focus();
}

/** Which form fields belong to which step: the server's field errors send the person back to the right one. */
const STEP_FIELDS: Record<string, string[]> = {
  person: ['firstName', 'middleName', 'lastName', 'nameLocal', 'fatherOrSpouseName', 'gender', 'dateOfBirth', 'maritalStatus', 'nationalityCode', 'duplicates'],
  identifiers: ['identifiers', 'kind', 'value', 'expiryDate', 'issueDate', 'countryCode'],
  contacts: ['contacts', 'addresses', 'address', 'mobile'],
  pay: ['structureId', 'payFrom'],
  employment: ['kind', 'companyId', 'employeeType', 'joiningDate', 'employeeNo', 'reasonCode', 'orgUnitId', 'branchId', 'title', 'managerEmploymentId', 'positionId', 'gradeId', 'locationId', 'assignment', 'personId', 'expectedEndDate', 'costAllocation'],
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
