// Gap part G2 (R-3255, R-3256): the forms that had a field nobody could fill, and the searches that replaced lists cut at the first page. Each case fails without its repair.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { type Option } from '@erp/ui';
import { COMPANY, json, sent, serve, shell } from './hrm/leave-test-kit';
import { showRouted } from './hrm/expense-test-kit';
import { BudgetsScreen } from './hr/positions';
import { EmployeePicker } from './hr/employee-pickers';
import { CategoriesScreen } from './hrm/expense-admin';
import RostersScreen from './hrm/rosters';
import LoanTypesScreen from './payroll/loan-types';
import PayGroupsScreen from './payroll/pay-groups';
import { RecordPicker } from './organization/org-record-picker';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const id = (n: number) => `00000000-0000-7000-8000-${String(n).padStart(12, '0')}`;
/** More than one page of departments: 250, served 200 at a time as the server does. */
const UNITS = Array.from({ length: 250 }, (_, i) => ({ id: id(1000 + i), companyId: COMPANY, code: `D${String(i).padStart(3, '0')}`, nameI18n: { en: `Department ${i}` }, isActive: true }));
const unitPage = (url: string) => {
  const from = Number(new URL(url, 'http://x').searchParams.get('after') ?? 0);
  return json({ items: UNITS.slice(from, from + 200), next: from + 200 < UNITS.length ? String(from + 200) : null });
};

function answer(extra: (url: string) => unknown) {
  serve((_m, url) => {
    const given = extra(url);
    if (given) return json(given);
    if (url.startsWith('/api/org/org-units')) return unitPage(url);
    return json({ items: [], next: null });
  });
}

/** Opens the list of a chooser by its label; before the repair the form showed text in its place. */
async function open(label: RegExp) {
  await userEvent.click(await screen.findByRole('button', { name: label }));
}
async function pick(label: RegExp, option: RegExp) {
  await open(label);
  await userEvent.click(await screen.findByRole('option', { name: option }));
}
/** A long list is searched: type and take the match. */
async function search(label: RegExp, text: string, option: RegExp) {
  const box = await screen.findByRole('combobox', { name: label });
  await waitFor(() => expect(box).toHaveProperty('disabled', false));
  await userEvent.type(box, text);
  await userEvent.click(await screen.findByRole('option', { name: option }));
}

describe('R-3256 FR-HRM-POS-01 a headcount budget names its unit', () => {
  it('offers every unit of the company, also beyond the first 200, and searches them', async () => {
    answer(() => null);
    showRouted('/hr/headcount/*', <BudgetsScreen />, shell(['hrm.headcount_budgets.create', 'org.org_units.read', 'hrm.grades.read']), '/hr/headcount/new');
    await search(/unit/i, 'Department 249', /Department 249/);
    expect(sent.some((c) => c.url.includes('/api/org/org-units') && c.url.includes('after=200'))).toBe(true);
  });
});

describe('R-3256 FR-HRM-ATT-08 a roster may be made for one unit', () => {
  it('offers the unit', async () => {
    answer(() => null);
    showRouted('/time/rosters/*', <RostersScreen />, shell(['hrm.rosters.create', 'org.org_units.read']), '/time/rosters/new');
    await search(/unit/i, 'Department 201', /Department 201/);
  });
});

describe('R-3256 FR-HRM-LON-01 a loan type names its pay component and its policy', () => {
  it('offers both by name from the choices of the form', async () => {
    answer((url) => (url.startsWith('/api/hrm/loan-types/choices') ? { components: [{ id: id(1), code: 'LOANREC', name: { en: 'Loan recovery' } }], policies: [{ id: id(2), code: 'loan_std', name: { en: 'Standard loans' } }] } : null));
    showRouted('/payroll/loan-types/*', <LoanTypesScreen />, shell(['hrm.loan_types.create']), '/payroll/loan-types/new');
    await pick(/component/i, /Loan recovery/);
    await pick(/polic/i, /Standard loans/);
  });
});

describe('R-3256 FR-HRM-EXP-05 an expense category names the pay component that pays it back', () => {
  it('offers the component by name', async () => {
    answer((url) => (url.startsWith('/api/hrm/expense-categories/choices') ? { components: [{ id: id(3), code: 'EXPREIMB', name: { en: 'Expense repayment' } }] } : null));
    showRouted('/payroll/expense-categories/*', <CategoriesScreen />, shell(['hrm.expense_categories.create']), '/payroll/expense-categories/new');
    await pick(/component/i, /Expense repayment/);
  });
});

describe('R-3256 FR-HRM-PAY-23 a pay group names the company account salaries leave from', () => {
  it('offers the accounts by bank, title and currency', async () => {
    answer((url) => (url.startsWith('/api/hrm/pay-groups/bank-accounts') ? { accounts: [{ id: id(4), bankCode: 'HBL', bankName: { en: 'Habib Bank' }, accountTitle: 'Salaries', currencyCode: 'PKR' }] } : null));
    showRouted('/payroll/pay-groups/*', <PayGroupsScreen />, shell(['hrm.pay_groups.create', 'hrm.pay_groups.update']), '/payroll/pay-groups/new');
    await pick(/bank account/i, /Habib Bank · Salaries · PKR/);
  });
});

describe('R-3255 FR-HRM-EMP-02 the one employee picker asks the server', () => {
  function Host() {
    const [value, setValue] = useState<Option | null>(null);
    return <><EmployeePicker label="Employee" mode="employment" value={value} onChange={setValue} companyId={COMPANY} /><output>{value?.id}</output></>;
  }

  it('finds somebody far down the list by what is typed, within the company, and keeps the choice', async () => {
    serve((_m, url) => json({ items: url.includes('search=Zara') ? [{ id: id(7), personId: id(8), employeeNo: 'E-900', companyId: COMPANY, person: { firstName: 'Zara', lastName: 'Ali' } }] : [], next: null }));
    showRouted('/x', <Host />, shell(['hrm.employments.read']), '/x');
    await userEvent.type(screen.getByRole('combobox', { name: 'Employee' }), 'Zara');
    await userEvent.click(await screen.findByRole('option', { name: /Zara Ali/ }));
    expect(await screen.findByText(id(7))).toBeTruthy();
    const asked = sent.filter((c) => c.url.includes('search=Zara'));
    expect(asked[0]?.url).toContain('/api/hrm/employee-list?');
    expect(asked[0]?.url).toContain(`companyId=${COMPANY}`);
    expect(asked[0]?.url).toContain('limit=25');
  });
});

describe('R-3255 a picker on a page that always offered a list', () => {
  it('offers the first people before anything is typed', async () => {
    serve((_m, url) => json({ items: url.includes('employee-list') ? [{ id: id(9), personId: id(10), employeeNo: 'E-001', companyId: COMPANY, person: { firstName: 'Bina', lastName: 'Shah' } }] : [], next: null }));
    showRouted('/x', <EmployeePicker label="Employee" mode="employment" listsOnOpen value={null} onChange={() => undefined} />, shell(['hrm.employments.read']), '/x');
    screen.getByRole('combobox', { name: 'Employee' }).focus();
    await userEvent.keyboard('{ArrowDown}');
    expect(await screen.findByRole('option', { name: /Bina Shah/ })).toBeTruthy();
    expect(sent.find((c) => c.url.includes('employee-list'))?.url).toContain('sort=employeeNo');
  });
});

describe('R-3256 FR-ADM-UXA-02 the long list of records by keyboard', () => {
  const options = Array.from({ length: 30 }, (_, i) => ({ id: `id${i}`, label: `Unit ${i}`, detail: `D${i}` }));
  function Host() {
    const [value, setValue] = useState('');
    return <><RecordPicker label="Unit" options={[...options]} value={value || null} onChange={setValue} /><output aria-label="chosen">{value}</output></>;
  }

  it('shows the chosen name in the box, not the letters typed to find it', async () => {
    showRouted('/x', <Host />, shell([]), '/x');
    const box = screen.getByRole('combobox', { name: 'Unit' });
    await userEvent.type(box, 't 27');
    await screen.findByRole('option', { name: /Unit 27/ });
    await userEvent.keyboard('{ArrowDown}{Enter}');
    await waitFor(() => expect(box).toHaveProperty('value', 'Unit 27'));
    expect(screen.getByRole('status', { name: 'chosen' }).textContent).toBe('id27');
  });
});
