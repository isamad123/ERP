// The six steps of the hire form (slice S1.21a Build item 2; FR-HRM-EMP-02, -04, -07): person (or an existing person for a rehire), identifiers, contacts and address, employment and first
// assignment, bank account (optional), review. Each step shows the screen's own problems and the server's, next to the field.
import { useQuery } from '@tanstack/react-query';
import { Banner, CheckboxField, SelectField, TextField, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { employeesApi } from '../../api/employees';
import { companyName, useShell } from '../../shell/context';
import { hasBank } from './employee-accounts-model';
import { CatalogueSelect, EmployeePicker, IsoDateField, nameOf, PayGroupField, useBankOptions, useCompanyOptions, usePayGroups } from './employee-pickers';
import type { HireForm, Problems, Step } from './employee-hire-model';
import './employees-messages';
import { RecordPicker } from '../organization/org-record-picker';
import { useJobNames } from './employee-job-names';
import { CostSplitFields, GradeField, PlaceField, PositionField } from './employee-job-fields';

export interface StepProps {
  form: HireForm;
  set: (patch: Partial<HireForm>) => void;
  /** The error text of a field: the screen's own check first, then the server's. */
  error: (field: string) => string | null;
  /** A hire from an offer (G15): the company, department, date and title are the offer's; a move also keeps the employee's type and number. */
  fixed?: 'hire' | 'move' | undefined;
  /** Lines the review adds at its end. */
  more?: [string, string][] | undefined;
}

const GENDERS = ['male', 'female', 'other', 'unspecified'] as const;
const PAYMENT_MODES = ['bank_transfer', 'cheque', 'cash', 'mobile_wallet'] as const;

export function useProblemText(own: Problems, server: Readonly<Record<string, readonly string[]>>): (field: string) => string | null {
  const { t, server: serverText } = useText();
  return (field) => {
    if (own[field]) return t(own[field] as MessageKey);
    const key = Object.keys(server).find((k) => k === field || k.replace(/\[\d+\]/g, '').split('.').pop() === field);
    const first = key ? server[key]?.[0] : undefined;
    return first ? serverText(first) ?? first : null;
  };
}

export function StepBody({ step, props }: { step: Step; props: StepProps }) {
  switch (step) {
    case 'person': return <PersonStep {...props} />;
    case 'identifiers': return <IdentifierStep {...props} />;
    case 'contacts': return <ContactStep {...props} />;
    case 'employment': return <EmploymentStep {...props} />;
    case 'bank': return <BankStep {...props} />;
    case 'pay': return null;
    default: return <ReviewStep {...props} />;
  }
}

function PersonStep({ form, set, error }: StepProps) {
  const { t } = useText();
  const catalogue = useQuery({ queryKey: ['hrm', 'person-catalogue'], queryFn: ({ signal }) => employeesApi.personCatalogue(signal), staleTime: 300_000 });
  return (
    <div className="erp-stack">
      <EmployeePicker label={t('emp.hire.existing')} mode="person" help={t('emp.hire.existing.help')} value={form.personId ? { id: form.personId, label: form.personLabel } : null}
        onChange={(o) => set({ personId: o?.id ?? '', personLabel: o?.label ?? '' })} />
      {form.personId ? <Banner tone="info" title={t('emp.hire.existing.chosen', { name: form.personLabel })}>{t('emp.hire.existing.chosen.body')}</Banner> : (
        <div className="erp-emp-grid">
          <TextField label={t('emp.field.firstName')} isRequired value={form.firstName} onChange={(v) => set({ firstName: v })} error={error('firstName')} maxLength={100} />
          <TextField label={t('emp.field.middleName')} value={form.middleName} onChange={(v) => set({ middleName: v })} error={error('middleName')} maxLength={100} />
          <TextField label={t('emp.field.lastName')} value={form.lastName} onChange={(v) => set({ lastName: v })} error={error('lastName')} maxLength={100} />
          <TextField label={t('emp.field.nameLocal')} value={form.nameLocal} onChange={(v) => set({ nameLocal: v })} error={error('nameLocal')} maxLength={100} help={t('emp.field.nameLocal.help')} />
          <TextField label={t('emp.field.fatherOrSpouseName')} value={form.fatherOrSpouseName} onChange={(v) => set({ fatherOrSpouseName: v })} error={error('fatherOrSpouseName')} maxLength={100} />
          <SelectField label={t('emp.field.gender')} isRequired options={GENDERS.map((g) => ({ id: g, label: t(`emp.choice.${g}` as MessageKey) }))} value={form.gender} onChange={(v) => set({ gender: v })} error={error('gender')} />
          <IsoDateField label={t('emp.field.dateOfBirth')} isRequired value={form.dateOfBirth} onChange={(v) => set({ dateOfBirth: v })} error={error('dateOfBirth')} />
          <CatalogueSelect label={t('emp.field.maritalStatus')} items={catalogue.data?.maritalStatuses ?? []} value={form.maritalStatus} onChange={(v) => set({ maritalStatus: v })} error={error('maritalStatus')} />
          <TextField label={t('emp.field.nationalityCode')} help={t('emp.field.nationalityCode.help')} value={form.nationalityCode} onChange={(v) => set({ nationalityCode: v })} error={error('nationalityCode')} maxLength={2} isCode />
        </div>
      )}
    </div>
  );
}

function IdentifierStep({ form, set, error }: StepProps) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const catalogue = useQuery({ queryKey: ['hrm', 'person-catalogue'], queryFn: ({ signal }) => employeesApi.personCatalogue(signal), staleTime: 300_000 });
  const kinds = catalogue.data?.identifierKinds ?? [];
  const kind = kinds.find((k) => k.code === form.idKind);
  if (form.personId) return <Banner tone="info" title={t('emp.hire.skipExisting')}>{t('emp.hire.skipExisting.body')}</Banner>;
  return (
    <div className="erp-stack">
      <p>{t('emp.hire.identifiers.intro')}</p>
      <div className="erp-emp-grid">
        <SelectField label={t('emp.field.idKind')} options={kinds.map((k) => ({ id: k.code, label: nameOf(k.name, locale === 'ur' ? 'ur' : 'en', k.code) }))} value={form.idKind} onChange={(v) => set({ idKind: v, idCountry: kinds.find((k) => k.code === v)?.country === '*' ? '' : (kinds.find((k) => k.code === v)?.country ?? '') })} error={error('idKind') ?? error('kind')} />
        {kind?.country === '*' && <TextField label={t('emp.field.idCountry')} isRequired value={form.idCountry} onChange={(v) => set({ idCountry: v })} error={error('idCountry') ?? error('countryCode')} maxLength={2} />}
        <TextField label={t('emp.field.idValue')} value={form.idValue} onChange={(v) => set({ idValue: v })} error={error('idValue') ?? error('value')} isCode autoComplete="off"
          {...(kind ? { help: t('emp.field.idValue.example', { example: kind.example }) } : {})} />
        {kind?.hasExpiry && <IsoDateField label={t('emp.field.idExpiry')} value={form.idExpiry} onChange={(v) => set({ idExpiry: v })} error={error('idExpiry') ?? error('expiryDate')} />}
      </div>
    </div>
  );
}

function ContactStep({ form, set, error }: StepProps) {
  const { t } = useText();
  if (form.personId) return <Banner tone="info" title={t('emp.hire.skipExisting')}>{t('emp.hire.skipExisting.body')}</Banner>;
  return (
    <div className="erp-emp-grid">
      <TextField label={t('emp.field.mobile')} value={form.mobile} onChange={(v) => set({ mobile: v })} error={error('mobile')} inputMode="tel" autoComplete="off" />
      <TextField label={t('emp.field.emailPersonal')} value={form.emailPersonal} onChange={(v) => set({ emailPersonal: v })} error={error('emailPersonal')} inputMode="email" autoComplete="off" />
      <TextField label={t('emp.field.addressLine')} value={form.addressLine} onChange={(v) => set({ addressLine: v })} error={error('address')} />
      <TextField label={t('emp.field.addressCity')} value={form.addressCity} onChange={(v) => set({ addressCity: v })} />
    </div>
  );
}

function EmploymentStep({ form, set, error, fixed }: StepProps) {
  const { t } = useText();
  const { me, can } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const companies = me.companies.filter((c) => can('hrm.employments.create', c.id));
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000 });
  const units = useCompanyOptions('units', form.companyId);
  const branches = useCompanyOptions('branches', form.companyId);
  const reasons = catalogue.data?.kinds.find((k) => k.code === 'hire')?.reasons ?? [];
  const company: Option[] = companies.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }));
  return (
    <div className="erp-emp-grid">
      {fixed && (
        <dl className="erp-emp-review">
          {[[t('emp.field.company'), company.find((c) => c.id === form.companyId)?.label ?? ''], [t('emp.field.orgUnit'), units.options.find((u) => u.id === form.orgUnitId)?.label ?? ''], [t('emp.field.title'), form.title],
            [t(fixed === 'move' ? 'emp.offer.move.from' : 'emp.field.joiningDate'), formatDate(`${form.joiningDate}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)]].map(([k, v]) => <div key={k}><dt>{k}</dt><dd><bdi>{v}</bdi></dd></div>)}
        </dl>
      )}
      {!fixed && <SelectField label={t('emp.field.company')} isRequired options={company} value={form.companyId} onChange={(v) => set({ companyId: v, orgUnitId: '', branchId: '', managerId: '', managerLabel: '', payGroupId: '', locationId: '', positionId: '', gradeId: '', shares: [] })} error={error('companyId')} />}
      {fixed !== 'move' && <CatalogueSelect label={t('emp.field.employeeType')} isRequired items={catalogue.data?.employeeTypes ?? []} value={form.employeeType} onChange={(v) => set({ employeeType: v })} error={error('employeeType')} />}
      {!fixed && <IsoDateField label={t('emp.field.joiningDate')} isRequired value={form.joiningDate} onChange={(v) => set({ joiningDate: v })} error={error('joiningDate')} />}
      {fixed !== 'move' && can('hrm.employments.number_override') && <TextField label={t('emp.field.employeeNo')} help={t('emp.field.employeeNo.help')} value={form.employeeNo} onChange={(v) => set({ employeeNo: v })} error={error('employeeNo')} isCode />}
      {fixed !== 'move' && <CatalogueSelect label={t('emp.field.reason')} items={reasons} value={form.reasonCode} onChange={(v) => set({ reasonCode: v })} error={error('reasonCode')} />}
      {!fixed && <RecordPicker label={t('emp.field.orgUnit')} isRequired isDisabled={form.companyId === ''} options={units.options} value={form.orgUnitId} onChange={(v) => set({ orgUnitId: v })} error={error('orgUnitId')} />}
      <RecordPicker label={t('emp.field.branch')} isRequired isDisabled={form.companyId === ''} options={branches.options} value={form.branchId} onChange={(v) => set({ branchId: v })} error={error('branchId')} />
      {!fixed && <TextField label={t('emp.field.title')} value={form.title} onChange={(v) => set({ title: v })} error={error('title')} maxLength={150} />}
      <EmployeePicker label={t('emp.field.manager')} mode="employment" help={t('emp.field.manager.help')} value={form.managerId ? { id: form.managerId, label: form.managerLabel } : null}
        onChange={(o) => set({ managerId: o?.id ?? '', managerLabel: o?.label ?? '' })} error={error('managerEmploymentId')} />
      <PayGroupField fresh companyId={form.companyId} value={form.payGroupId} onChange={(v) => set({ payGroupId: v })} error={error('payGroupId')} />
      {fixed !== 'move' && <IsoDateField label={t('emp.field.expectedEndDate')} help={t('emp.field.expectedEndDate.help')} value={form.expectedEndDate} onChange={(v) => set({ expectedEndDate: v })} error={error('expectedEndDate')} />}
      {!fixed && <PositionField companyId={form.companyId} asOf={form.joiningDate} value={form.positionId} onChange={(v) => set({ positionId: v })} />}
      {!fixed && <GradeField companyId={form.companyId} value={form.gradeId} onChange={(v) => set({ gradeId: v })} error={error('gradeId')} />}
      {!fixed && <PlaceField companyId={form.companyId} value={form.locationId} onChange={(v) => set({ locationId: v })} error={error('locationId')} />}
      {fixed !== 'move' && <CostSplitFields companyId={form.companyId} shares={form.shares} onChange={(shares) => set({ shares })} error={error('costAllocation')} help="emp.cost.help.new" />}
    </div>
  );
}

function BankStep({ form, set, error }: StepProps) {
  const { t } = useText();
  const banks = useBankOptions();
  return (
    <div className="erp-stack">
      <p>{t('emp.hire.bank.intro')}</p>
      <CheckboxField label={t('emp.hire.bank.use')} isSelected={form.bankUse} onChange={(v) => set({ bankUse: v })} />
      {form.bankUse && (
        <div className="erp-emp-grid">
          <SelectField label={t('emp.field.paymentMode')} options={PAYMENT_MODES.map((m) => ({ id: m, label: t(`emp.payment.${m}` as MessageKey) }))} value={form.paymentMode} onChange={(v) => set({ paymentMode: v })} error={error('paymentMode')} />
          {hasBank(form.paymentMode) && <RecordPicker label={t('emp.field.bank')} isRequired options={banks} value={form.bankId} onChange={(v) => set({ bankId: v })} error={error('bankId')} />}
          <TextField label={t('emp.field.accountTitle')} isRequired value={form.accountTitle} onChange={(v) => set({ accountTitle: v })} error={error('accountTitle')} />
          <TextField label={t('emp.field.iban')} value={form.iban} onChange={(v) => set({ iban: v })} error={error('iban')} isCode autoComplete="off" />
          <TextField label={t('emp.field.accountNumber')} value={form.accountNumber} onChange={(v) => set({ accountNumber: v })} error={error('accountNumber')} isCode autoComplete="off" />
        </div>
      )}
    </div>
  );
}

/** What will be sent, in words; identifiers and bank numbers are shown only by their last four characters. */
function ReviewStep({ form, fixed, more }: StepProps) {
  const { t } = useText();
  const { me } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const last4 = (v: string) => { const plain = v.replace(/[^0-9A-Za-z]/g, ''); return plain.length > 4 ? `*****${plain.slice(-4)}` : plain; };
  const date = (d: string) => (d ? formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers) : '');
  const company = me.companies.find((c) => c.id === form.companyId);
  const groups = usePayGroups(form.companyId);
  const jobName = useJobNames(form.companyId);
  const units = useCompanyOptions('units', form.companyId);
  const rows: [string, string][] = [
    [t('emp.review.person'), form.personId ? `${form.personLabel} (${t('emp.review.existing')})` : [form.firstName, form.middleName, form.lastName].filter((x) => x.trim()).join(' ')],
    ...(form.nameLocal ? [[t('emp.field.nameLocal'), form.nameLocal] as [string, string]] : []),
    ...(form.idValue ? [[t('emp.field.idValue'), `${form.idKind} ${last4(form.idValue)}`] as [string, string]] : []),
    [t('emp.field.company'), company ? companyName(company, locale) : ''],
    ...(fixed === 'move' ? [] : [[t('emp.field.employeeType'), form.employeeType] as [string, string]]),
    [t(fixed === 'move' ? 'emp.offer.move.from' : 'emp.field.joiningDate'), date(form.joiningDate)],
    ...(form.title ? [[t('emp.field.title'), form.title] as [string, string]] : []),
    ...(form.managerLabel ? [[t('emp.field.manager'), form.managerLabel] as [string, string]] : []),
    ...(groups.may ? [[t('emp.field.payGroup'), form.payGroupId ? groups.nameOfGroup(form.payGroupId) : t('emp.payGroup.warning')] as [string, string]] : []),
    ...(form.expectedEndDate ? [[t('emp.field.expectedEndDate'), date(form.expectedEndDate)] as [string, string]] : []),
    ...(form.positionId ? [[t('emp.field.position'), jobName('position', form.positionId) ?? t('emp.value.hidden')] as [string, string]] : []),
    ...(form.gradeId ? [[t('emp.field.grade'), jobName('grade', form.gradeId) ?? t('emp.value.hidden')] as [string, string]] : []),
    ...(form.locationId ? [[t('emp.field.workPlace'), jobName('location', form.locationId) ?? t('emp.value.hidden')] as [string, string]] : []),
    ...(form.shares.length > 0 ? [[t('emp.cost.title'), form.shares.map((s) => `${s.kind === 'department' ? units.options.find((u) => u.id === s.department)?.label ?? '' : s.centre} ${s.percent}%`).join(', ')] as [string, string]] : []),
    ...(form.bankUse ? [[t('emp.review.bank'), last4(form.iban || form.accountNumber)] as [string, string]] : []),
    ...(more ?? []),
  ];
  return (
    <dl className="erp-emp-review">
      {rows.map(([k, v]) => (<div key={k}><dt>{k}</dt><dd><bdi>{v}</bdi></dd></div>))}
    </dl>
  );
}
