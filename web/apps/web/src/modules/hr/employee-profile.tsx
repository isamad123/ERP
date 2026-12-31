// The employee profile (slice S1.21a Build items 4 and 5; FR-HRM-EMP-01, -02, -05, -06, -09, -10, -15): a header (name in both scripts, number, title, unit, manager, status, company) and tabs: personal, contacts and
// addresses, family and emergency contacts, qualifications, identifiers (masked, "Show" with the permission), employment, contracts, probation, bank accounts, statutory registrations, additional fields and
// the history. A tab shows only to a person who may read its table; what is inside is whatever the server sent after its data scope and field security (a hidden field is not there, a masked one stays masked).
// The timeline, the as-of date, changes, transfers and the user link are part b (S1.21b); later slices add tabs through `registerProfileTab`.
import { useJobNames } from './employee-job-names';
import { sharesFromStored } from './employee-cost-model';
import { lazy, Suspense, useMemo, useState } from 'react';
import { useParams, useSearchParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CustomSection, HistoryPanel, customBody, customDefaults, customOf, customProblems, useCustomFields, useDocumentTitle, type FormValues, type TableMetadata } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, Skeleton, Tabs, useToast } from '@erp/ui';
import { IsoDateField, usePayGroups } from './employee-pickers';
import TimelineTab, { useToday } from './employee-timeline';
import { EmployeeUserLink } from './employee-userlink';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import personMeta from '@erp/generated/metadata/hrm.persons.json';
import { orgUnits as unitApi } from '@erp/generated/api/org';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { policiesApi } from '../../api/policies';
import { companyName, useShell } from '../../shell/context';
import ContractsTab, { ContractAfterHire } from './contracts-tab';
import BankPanel from './employee-bank';
import { PersonPhoto, PhotoManager } from './employee-photo';
import { personalSection, personSections, registrationSection, SectionPanel } from './employee-sections';
import GratuityTab from '../payroll/gratuity-tab';
import { nameOf } from './employee-pickers';
import './employee-changes-messages';
import { EMPLOYEES_PATH, EmploymentStatus, useRefusal } from './employees-common';
import { profileTabs } from './profile-tabs';
import './employee-card-tab';
import EmploymentOwnFields from './employee-own-fields';
const BuddyPanel = lazy(() => import('./onboarding-buddy'));
const LeaveTransferPanel = lazy(() => import('./leave-transfer-tab'));
const HeldAssets = lazy(() => import('../hrm/assets-held')); // S1.99
import './employees-messages';
import './employees.css';

// S1.36b (FR-HRM-PAY-22): previous-employer income, loaded with its tab (its texts are the tax screens' lazy catalogue).
const PreviousIncomePanel = lazy(() => import('../payroll/tax-previous'));
// S1.86 (FR-HRM-PAY-04, -06): the employee's salary, loaded with its tab.
const SalaryPanel = lazy(() => import('../payroll/salary-tab'));

export default function ProfileScreen() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const employment = useQuery({ queryKey: ['hrm', 'employment', id], queryFn: () => employeesApi.employment(id), retry: false });
  useDocumentTitle(t('emp.profile.title'));
  if (!can('hrm.employments.read')) return <div className="erp-page"><PageHeader title={t('emp.profile.title')} /><EmptyState title={t('emp.denied')} /></div>;
  if (employment.isPending) return <div className="erp-page"><PageHeader title={t('emp.profile.title')} /><Skeleton lines={6} /></div>;
  if (employment.data === undefined) { // a later reading that fails takes nothing off the page: a form may be open on it (S1.95, R-3000)
    const gone = employment.error instanceof ApiProblem && (employment.error.status === 404 || employment.error.status === 403);
    return <div className="erp-page"><PageHeader title={t('emp.profile.title')} breadcrumbs={[{ label: t('emp.title'), href: EMPLOYEES_PATH }]} />{gone ? <EmptyState title={t('emp.profile.gone')}>{t('emp.profile.gone.body')}</EmptyState> : <ErrorPanel title={t('emp.error.load')} message={refusal(employment.error)} />}</div>;
  }
  return <Profile employmentId={id} personId={employment.data.personId} companyId={employment.data.companyId} />;
}

function Profile({ employmentId, personId, companyId }: { employmentId: string; personId: string; companyId: string }) {
  const { t } = useText();
  const { can, capabilities } = useShell();
  const [params] = useSearchParams();
  const [tab, setTab] = useState(params.get('tab') ?? 'personal');
  const [asOf, setAsOf] = useState('');
  const today = useToday();
  const sections = useMemo(() => personSections(personId), [personId]);
  const personal = useMemo(() => personalSection(personId), [personId]);
  const schemes = useQuery({ queryKey: ['hrm', 'employee', 'schemes', companyId], enabled: can('hrm.policies.read', companyId), staleTime: 60_000, queryFn: () => policiesApi.list(companyId) });
  const { locale } = useLocaleSettings();
  const schemeOptions = useMemo(() => (schemes.data ?? []).filter((p) => p.policyType === 'contribution_scheme' && p.isActive).map((p) => ({ id: p.code, label: `${p.code} ${nameOf(p.nameI18n, locale === 'ur' ? 'ur' : 'en', '')}`.trim() })), [schemes.data, locale]);
  const statutory = useMemo(() => registrationSection(employmentId, schemeOptions), [employmentId, schemeOptions]);
  const here = (code: string) => can(code, companyId);
  const write = (prefix: string) => here(`${prefix}.update`) || here(`${prefix}.create`);
  const entries = [
    { id: 'personal', permission: 'hrm.persons.read', title: t('emp.tab.personal'), content: <div className="erp-stack"><PhotoManager personId={personId} /><SectionPanel def={personal} ownerKey={personId} canWrite={here('hrm.persons.update')} /></div> },
    { id: 'contacts', permission: 'hrm.person_contacts.read', title: t('emp.tab.contacts'), content: (
      <div className="erp-stack">
        <SectionPanel def={sections.contacts} ownerKey={personId} canWrite={write('hrm.person_contacts')} />
        {here('hrm.person_addresses.read') && <SectionPanel def={sections.addresses} ownerKey={personId} canWrite={write('hrm.person_addresses')} />}
      </div>) },
    { id: 'family', permission: 'hrm.person_relations.read', title: t('emp.tab.family'), content: <SectionPanel def={sections.relations} ownerKey={personId} canWrite={write('hrm.person_relations')} /> },
    { id: 'qualifications', permission: 'hrm.person_qualifications.read', title: t('emp.tab.qualifications'), content: <SectionPanel def={sections.qualifications} ownerKey={personId} canWrite={write('hrm.person_qualifications')} /> },
    { id: 'identifiers', permission: 'hrm.person_identifiers.read', title: t('emp.tab.identifiers'), content: <SectionPanel def={sections.identifiers} ownerKey={personId} canWrite={here('hrm.person_identifiers.create')} /> },
    { id: 'employment', permission: 'hrm.employments.read', title: t('emp.tab.employment'), content: <EmploymentTab employmentId={employmentId} companyId={companyId} asOf={asOf} /> },
    { id: 'timeline', permission: 'hrm.employment_events.read', title: t('chg.timeline.title'), content: <TimelineTab employmentId={employmentId} companyId={companyId} /> },
    { id: 'contracts', permission: 'hrm.contracts.read', title: t('emp.tab.contracts'), content: <ContractsTab employmentId={employmentId} companyId={companyId} /> },
    { id: 'probation', permission: 'hrm.probation_records.read', title: t('emp.tab.probation'), content: <ProbationTab employmentId={employmentId} /> },
    { id: 'bank', permission: 'hrm.employee_bank_accounts.read', title: t('emp.tab.bank'), content: <BankPanel employmentId={employmentId} canWrite={here('hrm.employee_bank_accounts.create')} canChange={here('hrm.employee_bank_accounts.update')} /> },
    { id: 'salary', permission: 'hrm.pay.compensation.read', title: t('emp.tab.salary'), content: <Suspense fallback={<Skeleton lines={4} />}><SalaryPanel employmentId={employmentId} companyId={companyId} /></Suspense> },
    { id: 'previousIncome', permission: 'hrm.previous_employer_income.read', title: t('emp.tab.previousIncome'), content: <Suspense fallback={<Skeleton lines={4} />}><PreviousIncomePanel employmentId={employmentId} companyId={companyId} /></Suspense> },
    { id: 'statutory', permission: 'hrm.employment_statutory_registrations.read', title: t('emp.tab.statutory'), content: <SectionPanel def={statutory} ownerKey={employmentId} canWrite={write('hrm.employment_statutory_registrations')} /> },
    { id: 'gratuity', permission: 'hrm.pay.gratuity.read', title: t('emp.tab.gratuity'), content: <GratuityTab employmentId={employmentId} companyId={companyId} /> }, // S1.37b
    { id: 'buddy', permission: 'hrm.onboarding_buddies.read', title: t('emp.tab.buddy'), content: <Suspense fallback={<Skeleton lines={3} />}><BuddyPanel employmentId={employmentId} /></Suspense> }, // S1.96
    { id: 'leaveMove', permission: 'hrm.leave_ledger.read', title: t('emp.tab.leaveMove'), content: <Suspense fallback={<Skeleton lines={3} />}><LeaveTransferPanel employmentId={employmentId} /></Suspense> }, // S1.96
    // S1.99 (FR-HRM-AST-01): what they hold; either of the two rights of the register opens it, as on the server.
    ...(capabilities.features.includes('hrm.relations') ? [{ id: 'assets', permission: here('hrm.assets.issue') ? 'hrm.assets.issue' : 'hrm.assets.manage', title: t('emp.tab.assets'), content: <Suspense fallback={<Skeleton lines={3} />}><HeldAssets employmentId={employmentId} /></Suspense> }] : []),
    { id: 'custom', permission: 'hrm.persons.read', title: t('emp.tab.custom'), content: <CustomTab personId={personId} companyId={companyId} canWrite={here('hrm.persons.update')} /> },
    { id: 'history', permission: 'aud.history.view', title: t('emp.tab.history'), content: <HistoryPanel metadata={personMeta as TableMetadata} id={personId} /> },
    ...profileTabs().map((x) => ({ id: x.id, permission: x.permission, title: x.title(), content: x.render({ employmentId, personId, companyId }) })),
  ].filter((e) => here(e.permission));
  const selected = entries.some((e) => e.id === tab) ? tab : entries[0]?.id;
  const closed = tab === params.get('tab') && selected !== undefined && selected !== tab; // a notice led to a tab this person may not read (S1.95, R-3007)
  return (
    <div className="erp-page erp-emp-profile">
      <Header employmentId={employmentId} personId={personId} asOf={asOf} />
      {params.has('hired') && <ContractAfterHire employmentId={employmentId} companyId={companyId} />}
      {closed && <Banner tone="info">{t('emp.profile.tabClosed')}</Banner>}
      <AsOfBar asOf={asOf} today={today} onChange={setAsOf} />
      {entries.length === 0 ? <EmptyState title={t('emp.profile.nothing')} /> : (
        <Tabs label={t('emp.profile.tabs')} tabs={entries.map(({ id, title, content }) => ({ id, title, content }))} {...(selected ? { selectedKey: selected } : {})} onSelectionChange={setTab} />
      )}
    </div>
  );
}

function Header({ employmentId, personId, asOf }: { employmentId: string; personId: string; asOf: string }) {
  const { t } = useText();
  const { me } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const view = useQuery({ queryKey: ['hrm', 'as-of', employmentId, asOf], queryFn: ({ signal }) => employeesApi.asOf(employmentId, asOf || undefined, signal) });
  const person = useQuery({ queryKey: ['hrm', 'person', personId], queryFn: () => employeesApi.person(personId), retry: false });
  const unitId = view.data?.assignment?.orgUnitId ?? null;
  const unit = useQuery({ queryKey: ['hrm', 'unit', unitId], enabled: unitId !== null, queryFn: () => unitApi.get(unitId ?? '') });
  const managerId = view.data?.assignment?.managerEmploymentId ?? null;
  const manager = useQuery({
    queryKey: ['hrm', 'manager-name', managerId], enabled: managerId !== null, retry: false,
    queryFn: async () => { const e = await employeesApi.employment(managerId ?? ''); const p = await employeesApi.person(e.personId); return [p.firstName, p.lastName].filter(Boolean).join(' '); },
  });
  const name = person.data ? [person.data.firstName, person.data.middleName, person.data.lastName].filter(Boolean).join(' ') : '';
  const local = person.data?.nameLocal ?? '';
  const company = me.companies.find((c) => c.id === view.data?.companyId) ?? null;
  const facts: [string, React.ReactNode][] = [
    [t('emp.col.number'), <bdi key="n">{view.data?.employeeNo ?? ''}</bdi>],
    [t('emp.col.title'), view.data?.assignment?.title ?? ''],
    [t('emp.col.unit'), unit.data ? nameOf(unit.data.nameI18n, lang, unit.data.code) : ''],
    [t('emp.col.manager'), manager.data ?? ''],
    [t('emp.col.company'), company ? companyName(company, lang) : ''],
  ];
  return (
    <>
      <PersonPhoto fileId={(person.data as { photoFileId?: string | null } | undefined)?.photoFileId} name={name} />
      <PageHeader title={name || (view.data?.employeeNo ?? t('emp.profile.title'))} breadcrumbs={[{ label: t('emp.title'), href: EMPLOYEES_PATH }, { label: name || t('emp.profile.title') }]}
        {...(view.data ? { actions: <EmploymentStatus status={view.data.status} /> } : {})} />
      {local && <p className="erp-emp-local erp-emp-local-title" lang="ur"><bdi>{local}</bdi></p>}
      {view.isPending ? <Skeleton lines={2} /> : view.isError ? <Banner tone="warning" title={t('emp.profile.headerError')}>{null}</Banner> : (
        <dl className="erp-emp-facts" aria-label={t('emp.profile.facts')}>
          {facts.map(([k, v]) => (<div key={k}><dt>{k}</dt><dd>{v}</dd></div>))}
        </dl>
      )}
    </>
  );
}

function EmploymentTab({ employmentId, companyId, asOf }: { employmentId: string; companyId: string; asOf: string }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const view = useQuery({ queryKey: ['hrm', 'as-of', employmentId, asOf], queryFn: ({ signal }) => employeesApi.asOf(employmentId, asOf || undefined, signal) });
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const groups = usePayGroups(companyId);
  const jobName = useJobNames(companyId);
  if (view.isPending) return <Skeleton />;
  if (view.isError) return <ErrorPanel title={t('emp.error.load')} message={refusal(view.error)} />;
  const e = view.data;
  // The answer leaves a field out that the role may not read; only an empty one means "no pay group" (R-2541).
  const group = e.assignment && groups.may && 'payGroupId' in e.assignment ? e.assignment.payGroupId ?? '' : null;
  const live = ['pre_joining', 'active', 'on_notice'].includes(e.status);
  const date = (d: string | null | undefined) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  // A field the role may not read is not in the answer; one that is empty is left out as well.
  const jobRows = (a: NonNullable<typeof e.assignment>): [string, string][] => {
    const named = (label: MessageKey, kind: 'grade' | 'position' | 'location', id: unknown): [string, string][] => (typeof id === 'string' && id ? [[t(label), jobName(kind, id) ?? t('emp.value.hidden')]] : []);
    const shares = sharesFromStored(a.costAllocation).map((s) => `${s.kind === 'department' ? jobName('unit', s.department) ?? t('emp.value.hidden') : s.centre} ${s.percent}%`);
    return [
      ...named('emp.field.position', 'position', a.positionId), ...named('emp.field.grade', 'grade', a.gradeId), ...named('emp.field.workPlace', 'location', a.locationId),
      ...(a.isActing ? [[t('emp.field.acting'), t('emp.value.yes')] as [string, string]] : []),
      ...(shares.length > 0 ? [[t('emp.cost.title'), shares.join(', ')] as [string, string]] : []),
    ];
  };
  const rows: [string, string][] = [
    [t('emp.field.employeeType'), nameOf(catalogue.data?.employeeTypes?.find((x) => x.code === e.employeeType)?.name, lang, e.employeeType)],
    [t('emp.field.joiningDate'), date(e.joiningDate)],
    ...(e.serviceStartDate ? [[t('emp.field.serviceStart'), date(e.serviceStartDate)] as [string, string]] : []),
    ...(e.expectedEndDate ? [[t('emp.field.expectedEndDate'), date(e.expectedEndDate)] as [string, string]] : []),
    ...(e.separationDate ? [[t('emp.field.separationDate'), date(e.separationDate)] as [string, string]] : []),
    [t('emp.field.asOf'), date(e.asOf)],
    ...(e.assignment ? [
      [t('emp.field.title'), String(e.assignment.title ?? '')] as [string, string],
      [t('emp.field.fte'), e.assignment.fte === null || e.assignment.fte === undefined ? '' : String(e.assignment.fte)] as [string, string],
    ] : []),
    ...(e.assignment ? jobRows(e.assignment) : []),
    ...(group === null ? [] : [[t('emp.field.payGroup'), group ? groups.nameOfGroup(group) : t('emp.payGroup.none')] as [string, string]]),
  ];
  return (
    <div className="erp-stack">
      <h2 className="erp-emp-h3">{t('emp.tab.employment')}</h2>
      {!e.assignment && <Banner tone="info" title={t('emp.employment.noAssignment')}>{null}</Banner>}
      {group === '' && live && <Banner tone="warning">{t('emp.payGroup.warning')}</Banner>}
      <dl className="erp-emp-review">{rows.map(([k, v]) => (<div key={k}><dt>{k}</dt><dd><bdi>{v}</bdi></dd></div>))}</dl>
      {asOf === '' && <EmploymentOwnFields employmentId={employmentId} companyId={companyId} />}
      {asOf === '' && <EmployeeUserLink employmentId={employmentId} companyId={companyId} />}
    </div>
  );
}

function ProbationTab({ employmentId }: { employmentId: string }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const list = useQuery({ queryKey: ['hrm', 'probation', employmentId], queryFn: () => employeesApi.probation(employmentId) });
  const date = (d: string | null) => (d ? <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi> : '');
  if (list.isPending) return <Skeleton />;
  if (list.isError) return <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} />;
  return (
    <div className="erp-stack">
      <h2 className="erp-emp-h3">{t('emp.tab.probation')}</h2>
      {list.data.items.length === 0 ? <EmptyState title={t('emp.probation.empty')} /> : (
        <ScrollRegion label={t('emp.tab.probation')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.tab.probation')}>
            <thead><tr><th scope="col">{t('emp.field.startDate')}</th><th scope="col">{t('emp.field.endDate')}</th><th scope="col">{t('emp.field.extendedTo')}</th><th scope="col">{t('emp.field.decisionDate')}</th><th scope="col">{t('emp.col.status')}</th></tr></thead>
            <tbody>{list.data.items.map((p) => (<tr key={p.id}><td>{date(p.startDate)}</td><td>{date(p.endDate)}</td><td>{date(p.extendedTo)}</td><td>{date(p.decisionDate)}</td><td>{t(`emp.probation.${p.status}` as MessageKey)}</td></tr>))}</tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}

/** The person's additional fields (S1.15b), as the customer defined them; saved through the person's own change. */
function CustomTab({ personId, companyId, canWrite }: { personId: string; companyId: string; canWrite: boolean }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const fields = useCustomFields('hrm.persons', companyId, true);
  const person = useQuery({ queryKey: ['hrm', 'person', personId], queryFn: () => employeesApi.person(personId), retry: false });
  const [values, setValues] = useState<Record<string, unknown> | null>(null);
  const [problems, setProblems] = useState<Record<string, string>>({});
  const stored = customOf(person.data as unknown as FormValues);
  const current = values ?? { ...customDefaults(fields.data ?? []), ...stored };
  const save = useMutation({
    mutationFn: () => employeesApi.updatePerson(personId, { rowVersion: person.data?.rowVersion, custom: customBody(fields.data ?? [], current) }),
    onSuccess: async () => { toast.success(t('emp.section.saved')); setValues(null); await queryClient.invalidateQueries({ queryKey: ['hrm', 'person', personId] }); },
    onError: (e) => {
      if (e instanceof ApiProblem && Object.keys(e.fieldErrors).length > 0) setProblems(Object.fromEntries(Object.entries(e.fieldErrors).map(([k, v]) => [k.replace(/^custom\./, ''), v[0] ?? ''])));
      else toast.error(e instanceof ApiProblem ? server(e.key) ?? refusal(e) : refusal(e));
    },
  });
  if (fields.isPending || person.isPending) return <Skeleton />;
  if (!fields.data || fields.data.length === 0) return <EmptyState title={t('emp.custom.empty')} />;
  const defined = fields.data;
  const submit = () => { const own = customProblems(defined, current); setProblems(own); if (Object.keys(own).length === 0) save.mutate(); };
  return (
    <div className="erp-stack">
      <CustomSection fields={fields.data} values={current} stored={stored} problems={problems} editable={canWrite && writable} onChange={(k, v) => setValues({ ...current, [k]: v })} />
      {canWrite && <div className="erp-row"><Button variant="primary" isPending={save.isPending} isDisabled={!writable} onPress={submit}>{t('emp.section.save')}</Button></div>}
    </div>
  );
}

/** "As of" (slice S1.21b Build item 6, ruling Q6): any date, past or future; the header and the employment tab are drawn as the employment was (or will be) on it, and the screen says which day it shows. */
function AsOfBar({ asOf, today, onChange }: { asOf: string; today: string; onChange: (iso: string) => void }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (
    <section className="erp-stack" aria-label={t('chg.asOf.title')}>
      <div className="erp-row erp-wrap">
        <IsoDateField label={t('chg.asOf.label')} value={asOf} onChange={onChange} />
        {asOf !== '' && <Button variant="quiet" onPress={() => onChange('')}>{t('chg.asOf.today')}</Button>}
      </div>
      {asOf !== '' && <Banner tone={asOf > today ? 'info' : 'warning'} title={t(asOf > today ? 'chg.asOf.future' : 'chg.asOf.past', { date: formatDate(`${asOf}T12:00:00Z`, lang, timeZone, numbers) })}>{t('chg.asOf.note')}</Banner>}
    </section>
  );
}
