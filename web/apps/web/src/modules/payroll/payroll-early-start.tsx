// The terms of an early salary run in the start dialog (slice S1.82b; CR-201, FR-HRM-PAY-15): release date, a share of the projected net or a fixed cap, the reason, the two components and
// who is paid (named employees, units or a rule). Nothing has a default and no amount is worked out here: the server checks everything again and says in its words what it refuses.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { Button, CheckboxField, DateField, SelectField, TextAreaField, TextField, type Option } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { ComponentOption, EarlySalaryTerms } from '../../api/offcycle';
import type { PolicyType } from '../../api/policies';
import { EmployeePicker, useCompanyOptions } from '../hr/employee-pickers';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { toInputs, type DraftCondition } from '../hr/policies-model';

const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];
type Who = 'employees' | 'units' | 'rule';

/** The exact decimal typed, with Eastern Arabic digits and the Arabic decimal mark brought to plain ones; null when it is not a positive number. */
export function decimalTyped(text: string): string | null {
  const plain = text.trim().replace(/[٠-٩۰-۹]/g, (d) => String(d.charCodeAt(0) % 16)).replace('٫', '.');
  return /^\d+(\.\d+)?$/.test(plain) && /[1-9]/.test(plain) ? plain : null;
}

export function useEarlyStart(companyId: string | null) {
  const [date, setDate] = useState('');
  const [basis, setBasis] = useState<'share' | 'cap'>('share');
  const [value, setValue] = useState('');
  const [reason, setReason] = useState('');
  const [payment, setPayment] = useState<string | null>(null);
  const [recovery, setRecovery] = useState<string | null>(null);
  const [who, setWho] = useState<Who>('employees');
  const [people, setPeople] = useState<Option[]>([]);
  const [units, setUnits] = useState<string[]>([]);
  const [conditions, setConditions] = useState<DraftCondition[]>([]);
  const company = companyId ?? '';
  const amount = decimalTyped(value);
  const chosen = who === 'employees' ? people.length > 0 : who === 'units' ? units.length > 0 : conditions.length > 0;
  const ready = date !== '' && amount !== null && reason.trim() !== '' && payment !== null && recovery !== null && chosen;
  return {
    companyId: company, date, setDate, basis, setBasis, value, setValue, amount, reason, setReason, payment, setPayment, recovery, setRecovery, who, setWho, people, setPeople, units, setUnits,
    conditions, setConditions, ready,
    /** Another company: the people and components picked belong to the last one. */
    reset: () => { setPayment(null); setRecovery(null); setPeople([]); setUnits([]); setConditions([]); },
    body: (): { employmentIds?: string[]; earlySalary: EarlySalaryTerms } => ({
      ...(who === 'employees' ? { employmentIds: people.map((p) => p.id) } : {}),
      earlySalary: {
        releaseDate: date, reason: reason.trim(), paymentComponentId: payment ?? '', recoveryComponentId: recovery ?? '', ...(basis === 'share' ? { sharePercent: amount ?? '' } : { capAmount: amount ?? '' }),
        ...(who === 'units' ? { unitIds: units } : {}), ...(who === 'rule' ? { rule: { conditions: toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions }])[0]?.rule.conditions ?? [] } } : {}),
      },
    }),
    /** The server's words, with the people's numbers when it names people. */
    refused: (error: unknown, text: string): string => {
      const ids = error instanceof ApiProblem && Array.isArray(error.extensions.employmentIds) ? (error.extensions.employmentIds as string[]) : [];
      const named = people.filter((p) => ids.includes(p.id)).map((p) => p.label);
      return named.length > 0 ? `${text} (${named.join(', ')})` : text;
    },
  };
}

export function EarlyStartFields({ state: s, components }: { state: ReturnType<typeof useEarlyStart>; components: ComponentOption[] }) {
  const { t } = useText();
  const units = useCompanyOptions('units', s.companyId);
  const types = useTypes();
  const options = (...kinds: string[]) => components.filter((c) => c.isActive !== false && kinds.includes(c.kind)).map((c) => ({ id: c.id, label: c.code }));
  let day = null;
  try { day = s.date ? parseDate(s.date) : null; } catch { day = null; }
  return (
    <>
      <DateField label={t('early.date')} help={t('early.date.help')} value={day} onChange={(v) => s.setDate(v ? v.toString() : '')} isRequired />
      <SelectField label={t('early.basis')} value={s.basis} onChange={(v) => { s.setBasis(v as 'share' | 'cap'); s.setValue(''); }} options={[{ id: 'share', label: t('early.basis.share') }, { id: 'cap', label: t('early.basis.cap') }]} />
      <TextField label={t(s.basis === 'share' ? 'early.share' : 'early.cap')} value={s.value} onChange={s.setValue} isRequired error={s.value.trim() !== '' && s.amount === null ? t('early.number') : null} />
      <SelectField label={t('early.payment')} help={t('early.payment.help')} options={options('earning', 'reimbursement')} value={s.payment} onChange={s.setPayment} isRequired />
      <SelectField label={t('early.recovery')} help={t('early.recovery.help')} options={options('deduction')} value={s.recovery} onChange={s.setRecovery} isRequired />
      <SelectField label={t('early.who')} value={s.who} onChange={(v) => s.setWho(v as Who)} options={(['employees', 'units', 'rule'] as const).map((w) => ({ id: w, label: t(`early.who.${w}`) }))} />
      {s.who === 'employees' && (
        <>
          <EmployeePicker label={t('early.person')} mode="employment" value={null} onChange={(o) => { if (o && !s.people.some((p) => p.id === o.id)) s.setPeople([...s.people, o]); }} isRequired={s.people.length === 0} />
          {s.people.length > 0 && (
            <ul className="erp-row erp-wrap" aria-label={t('early.who.employees')}>
              {s.people.map((p) => <li key={p.id}><Button variant="secondary" aria-label={t('early.person.remove', { name: p.label })} onPress={() => s.setPeople(s.people.filter((x) => x.id !== p.id))}><bdi>{p.label}</bdi> ×</Button></li>)}
            </ul>
          )}
        </>
      )}
      {s.who === 'units' && (
        <fieldset className="erp-fieldset">
          <legend className="erp-label">{t('early.units')}</legend>
          {units.options.map((o) => <CheckboxField key={o.id} label={o.label} isSelected={s.units.includes(o.id)} onChange={(on) => s.setUnits(on ? [...s.units, o.id] : s.units.filter((u) => u !== o.id))} />)}
        </fieldset>
      )}
      {s.who === 'rule' && <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={s.companyId} names={{ records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] }}
        conditions={s.conditions} error={s.conditions.length === 0 ? t('early.rule.need') : null} onChange={s.setConditions} />}
      <TextAreaField label={t('early.reason')} value={s.reason} onChange={s.setReason} maxLength={500} isRequired />
    </>
  );
}
