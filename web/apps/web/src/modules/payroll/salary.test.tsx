// The salary pages (slice S1.86; FR-HRM-PAY-02 to -07, GHR-06, FR-XM-32): what is sent (exact digits), what is shown as waiting, amounts and actions only as the server answers them, refusals in the
// server's words, nothing kept in the browser, and both languages complete.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import userEvent from '@testing-library/user-event';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/salary.en.json';
import ur from '@erp/i18n/messages/salary.ur.json';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import ComponentsScreen from './salary-components';
import StructuresScreen from './salary-structures';
import InputsScreen from './salary-inputs';
import SalaryPanel, { SalaryAfterHire } from './salary-tab';

/** The body as it was sent, digit by digit (a parsed number would hide a rounded one). */
const raw: string[] = [];
const VERSIONS = [
  { id: 'v1', componentId: 'basic', validFrom: '2026-01-01', validTo: null, method: 'fixed', formula: null, baseComponentIds: [], statutoryTableCode: null, proRataRule: 'calendar_days', proRataParams: null, statutoryFlags: { taxable: true }, taxTreatment: null },
  { id: 'v2', componentId: 'house', validFrom: '2026-01-01', validTo: null, method: 'percent_of', formula: null, baseComponentIds: ['basic'], statutoryTableCode: null, proRataRule: 'none', proRataParams: null, statutoryFlags: {}, taxTreatment: null },
  { id: 'v3', componentId: 'bonus', validFrom: '2026-01-01', validTo: null, method: 'manual', formula: null, baseComponentIds: [], statutoryTableCode: null, proRataRule: 'none', proRataParams: null, statutoryFlags: {}, taxTreatment: null },
  { id: 'v4', componentId: 'levy', validFrom: '2026-01-01', validTo: null, method: 'manual', formula: null, baseComponentIds: [], statutoryTableCode: null, proRataRule: 'none', proRataParams: null, statutoryFlags: { statutory: true }, taxTreatment: null },
];
const component = (id: string, change = {}) => ({ id, companyId: COMPANY, code: id.toUpperCase(), nameI18n: { en: id }, kind: 'earning', payslipOrder: 1, isRecurring: true, isOneTimeAllowed: false, isActive: true, source: 'tenant', rowVersion: 3, ...change });
const line = (id: string, change = {}) => ({ id: `l-${id}`, componentId: id, componentCode: id.toUpperCase(), kind: 'earning', evaluationOrder: 10, isMandatory: false, currencyCode: 'PKR', validFrom: '2026-01-01', validTo: null, defaultAmount: null, defaultPercent: null, ...change });
const STRUCTURE = {
  id: 's1', companyId: COMPANY, code: 'STAFF', nameI18n: { en: 'Staff' }, assignRule: { by: 'individual' }, isActive: true, rowVersion: 5, asOf: '2026-12-26', pending: 0,
  components: [line('basic', { isMandatory: true }), line('house', { evaluationOrder: 20, defaultPercent: 45 })], history: [line('basic', { isMandatory: true }), line('house', { evaluationOrder: 20, defaultPercent: 45 })],
};
const SALARY = {
  id: 'a1', structureId: 's1', eventId: 'e', currencyCode: 'PKR', validFrom: '2026-01-01', validTo: null, current: true, reasonCode: 'initial_pay', grossAmount: 55000.5,
  lines: [{ id: 'x1', componentId: 'basic', componentCode: 'BASIC', kind: 'earning', units: null, amount: 55000.5, percent: null }],
};
const answerOf = (change = {}) => ({ employmentId: 'emp1', asOf: '2026-12-26', current: null, history: [], pending: 0, mayChange: true, ...change });
const PERIOD = { id: 'p1', companyId: COMPANY, payGroupId: 'g1', payGroupCode: 'M', periodNo: 6, taxYear: 2026, startDate: '2020-01-01', endDate: '2099-12-31', cutOffDate: '2026-12-25', paymentDate: '2026-12-28', status: 'open', daysToCutOff: 1, daysToPayment: 1, rowVersion: 1 };
const INPUT = { id: 'i1', companyId: COMPANY, employmentId: 'emp1', payPeriodId: 'p1', componentId: 'bonus', amount: 1250.5, currencyCode: 'PKR', units: null, sourceType: 'manual', status: 'pending', createdAt: '2026-12-26T00:00:00Z' };

type Over = (method: string, url: string) => Response | null;
function api(over: Over = () => null) {
  serve((method, url) => over(method, url) ?? (() => {
    if (url.includes('/pay-component-versions')) return json({ items: VERSIONS, next: null });
    if (url.includes('/pay-input-names')) return json({ items: [{ name: 'paid_days', formula: '$paid_days', labelKey: 'hrm.pay.input.paid_days' }] });
    if (url.includes('/pay-components/basic/detail')) return json({ ...component('basic'), incomplete: [], currentVersionId: 'v1', versions: [VERSIONS[0]] });
    if (url.endsWith('/pay-components/basic')) return json(component('basic'));
    if (url.includes('/pay-components')) return json({ items: [component('basic'), component('house'), component('bonus', { isOneTimeAllowed: true }), component('levy', { isOneTimeAllowed: true })], next: null });
    if (url.includes('/salary-structures/s1/detail')) return json(STRUCTURE);
    if (url.endsWith('/salary-structures/s1')) return json(STRUCTURE);
    if (url.includes('/salary-structures')) return json({ items: [{ id: 's1', companyId: COMPANY, code: 'STAFF', nameI18n: { en: 'Staff' }, isActive: true }], next: null });
    if (url.includes('/employment-catalogue')) return json({ employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }], kinds: [{ code: 'salary_revision', name: { en: 'x' }, reasons: [{ code: 'initial_pay', name: { en: 'First pay arrangement' } }, { code: 'increment', name: { en: 'Increment' } }] }] });
    if (url.includes('/compensation')) return json(answerOf());
    if (url.includes('/pay-groups')) return json({ items: [{ id: 'g1', companyId: COMPANY, code: 'M', nameI18n: { en: 'Monthly' }, frequency: 'monthly', isActive: true }] });
    if (url.includes('/pay-calendar')) return json({ items: [PERIOD], more: false });
    if (url.includes('/employee-list')) return json({ items: [{ id: 'emp1', employeeNo: 'E-1', person: { firstName: 'Asha', lastName: 'Khan' } }], next: null });
    if (url.includes('/pay-inputs')) return json({ items: [INPUT], next: null });
    return json({ items: [], next: null });
  })());
  const inner = globalThis.fetch;
  vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => { if (typeof init?.body === 'string') raw.push(init.body); return inner(url, init); }));
}

const ALL = ['hrm.pay_components.read', 'hrm.pay_components.update', 'hrm.salary_structures.read', 'hrm.salary_structures.update', 'hrm.salary_structure_components.update', 'hrm.pay.compensation.read',
  'hrm.pay_inputs.read', 'hrm.pay_inputs.create', 'hrm.pay_inputs.cancel', 'hrm.employments.read'];
/** A screen with the engine's form, which asks before leaving with unsaved changes and so needs a data router. */
function open(element: React.ReactNode, value: ShellValue, path: string) {
  const router = createMemoryRouter([{ path: '/area/*', element }], { initialEntries: [`/area${path}`] });
  render(
    <I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={value}><RouterProvider router={router} /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot>,
  );
}
const pick = async (scope: HTMLElement, field: RegExp, option: string | RegExp) => {
  await userEvent.click(within(scope).getByRole('button', { name: field }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
};
const typeDate = async (scope: HTMLElement, field: RegExp, day: string) => {
  const parts = within(within(scope).getByRole('group', { name: field })).getAllByRole('spinbutton');
  for (const part of parts) {
    const kind = part.getAttribute('data-type');
    const [y, m, d] = day.split('-');
    part.focus();
    await userEvent.keyboard(kind === 'year' ? y! : kind === 'month' ? m! : d!);
  }
};

beforeEach(() => { raw.length = 0; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); localStorage.clear(); sessionStorage.clear(); });

describe('FR-HRM-PAY-02 FR-HRM-PAY-03 FR-HRM-PAY-05 pay components', () => {
  it('shows the versions and sends a new one from its date, with a formula checked in the words of the server', async () => {
    api((m, u) => (u.endsWith('/pay-formulas/check') ? json({ valid: false, components: [], inputs: [], problems: [{ error: 'errors.hrm.pay.formula_name_unknown', name: 'BASICC' }] })
      : m === 'POST' && u.endsWith('/versions') ? problem('errors.data.validation', 400, { validFrom: ['errors.hrm.pay.version_not_later'] }) : null));
    open(<ComponentsScreen />, shell(ALL), '/basic');
    await userEvent.click(await screen.findByRole('button', { name: 'New version' }));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /^Calculation|Calculation/, 'Formula');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Formula/ }), 'BASICC * 2');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Check the formula' }));
    expect(await within(dialog).findByText(/BASICC\)/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save the version' }));
    expect(within(dialog).getByText('Choose a date.')).toBeTruthy();
    await typeDate(dialog, /Applies from/, '2027-01-01');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save the version' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/versions'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/versions'))!.body).toEqual({ validFrom: '2027-01-01', method: 'formula', formula: 'BASICC * 2', proRataRule: 'calendar_days', statutoryFlags: { taxable: true } });
    expect((await within(dialog).findAllByRole('alert')).map((a) => a.textContent).join(' ')).toMatch(/later than/i);
  });

  it('offers no new version without the right to change components', async () => {
    api();
    open(<ComponentsScreen />, shell(['hrm.pay_components.read']), '/basic');
    expect(await screen.findByRole('heading', { name: 'How it is calculated' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New version' })).toBeNull();
  });
});

describe('FR-HRM-PAY-04 FR-XM-32 salary structures', () => {
  it('says that a change waits, sends the whole list with exact defaults and keeps the currency of the list', async () => {
    let pending = 0;
    api((m, u) => {
      if (m === 'PUT') { pending = 1; return json({ status: 'pending', requestId: 'r' }, 202); }
      return u.includes('/salary-structures/s1/detail') ? json({ ...STRUCTURE, pending, components: STRUCTURE.components.map((c) => ({ ...c, currencyCode: 'USD' })) }) : null;
    });
    open(<StructuresScreen />, shell(ALL), '/s1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change the components' }));
    const dialog = await screen.findByRole('dialog');
    await typeDate(dialog, /Applies from/, '2027-01-01');
    await userEvent.type(await within(within(dialog).getByRole('group', { name: 'BASIC' })).findByRole('textbox', { name: 'Default amount' }), '40,000.5075');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(raw.at(-1)).toContain('"defaultAmount":40000.5075');
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ rowVersion: 5, components: { validFrom: '2027-01-01', items: [
      { componentId: 'basic', evaluationOrder: 10, isMandatory: true, currencyCode: 'USD' }, { componentId: 'house', evaluationOrder: 20, defaultAmount: null, defaultPercent: 45, currencyCode: 'USD' }] } });
    expect(await screen.findByText(/waits for another person to approve it/)).toBeTruthy();
  });

  it('never turns a default percentage into an amount when the calculation of the component changes', async () => {
    api((m, u) => (m === 'PUT' ? json(STRUCTURE) : u.includes('/pay-component-versions') ? json({ items: VERSIONS.map((v) => ({ ...v, method: 'fixed' })), next: null }) : null));
    open(<StructuresScreen />, shell(ALL), '/s1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change the components' }));
    const dialog = await screen.findByRole('dialog');
    await typeDate(dialog, /Applies from/, '2027-01-01');
    const value = await within(within(dialog).getByRole('group', { name: 'HOUSE' })).findByRole('textbox', { name: 'Default amount' });
    expect((value as HTMLInputElement).value).toBe('');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ components: { items: [{ componentId: 'basic' }, { componentId: 'house', defaultAmount: null, defaultPercent: null }] } });
  });

  it('GHR-06 hides defaults the server did not send, and sends nothing for them', async () => {
    const bare = Object.fromEntries(Object.entries(STRUCTURE.components[0]!).filter(([key]) => key !== 'defaultAmount' && key !== 'defaultPercent'));
    api((m, u) => (m === 'PUT' ? json(STRUCTURE) : u.includes('/salary-structures/s1/detail') ? json({ ...STRUCTURE, components: [bare], history: [bare] }) : null));
    open(<StructuresScreen />, shell(ALL), '/s1');
    expect(await screen.findByText('Not shown to you')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Change the components' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('textbox', { name: /Default amount/ })).toBeNull();
  });
});

describe('FR-HRM-PAY-06 GHR-06 the salary of an employee', () => {
  it('gives a first salary: the exact amount, the reason proposed, and says that it waits', async () => {
    let pending = 0;
    api((m, u) => (!u.includes('/compensation') ? null : m === 'POST' ? ((pending = 1), json({ status: 'pending', requestId: 'r' }, 202)) : json(answerOf({ pending }))));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Give a salary' }));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /Salary structure/, /STAFF/);
    await typeDate(dialog, /Applies from/, '2026-12-01');
    const basic = await within(dialog).findByRole('textbox', { name: /BASIC: amount/ });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('This component must have a value.')).toBeTruthy();
    expect(posts()).toEqual([]);
    expect(within(dialog).getByText("Empty: the structure's default, 45%")).toBeTruthy();
    await userEvent.type(basic, '999999999999999.9999');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts()).toHaveLength(1));
    expect(raw.at(-1)).toContain('"amount":999999999999999.9999'); // not a digit is lost
    expect(posts()[0]!.body).toMatchObject({ structureId: 's1', validFrom: '2026-12-01', reasonCode: 'initial_pay', lines: [{ componentId: 'basic' }] });
    expect(await screen.findByText(/Until then nothing changes/)).toBeTruthy();
    expect(JSON.stringify({ ...localStorage, ...sessionStorage })).not.toContain('999999');
  });

  it('shows the salary and its history, and offers the change only when the server says so', async () => {
    api((_m, u) => (u.includes('/compensation') ? json(answerOf({ current: SALARY, history: [SALARY], mayChange: false })) : null));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell([...ALL, 'hrm.compensation_assignments.create']));
    expect((await screen.findAllByText(/55,000\.50/)).length).toBeGreaterThan(0);
    expect(screen.queryByRole('button', { name: /salary/i })).toBeNull();
  });

  it('shows no amount the server left out', async () => {
    const rest = Object.fromEntries(Object.entries(SALARY).filter(([key]) => key !== 'grossAmount'));
    api((_m, u) => (u.includes('/compensation') ? json(answerOf({ current: rest, mayChange: false, history: [{ ...rest, lines: [{ id: 'x1', componentId: 'basic', componentCode: 'BASIC', kind: 'earning', units: null }] }] })) : null));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell(ALL));
    expect(await screen.findAllByText('Not shown to you')).toHaveLength(2);
  });

  it('after a hire the joining date is filled in, and "Later" leaves without a salary', async () => {
    const done = vi.fn();
    api();
    show(<SalaryAfterHire employmentId="emp1" companyId={COMPANY} joiningDate="2026-12-15" onDone={done} />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Give a salary' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(within(dialog).getByRole('group', { name: /Applies from/ })).getAllByRole('spinbutton').map((x) => x.textContent).join('')).toMatch(/15/);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await userEvent.click(screen.getByRole('button', { name: 'Later' }));
    expect(done).toHaveBeenCalledOnce();
    expect(posts()).toEqual([]);
  });
});

describe('FR-HRM-PAY-07 FR-XM-32 one-time pay inputs', () => {
  it('lists names and amounts, adds one with exact digits and shows a refusal in words; a component worked out by law is not offered', async () => {
    api((m, u) => (m === 'POST' && u.endsWith('/pay-inputs') ? problem('errors.data.validation', 400, { 'items[0].employmentId': ['errors.hrm.pay.input.own_pay'] }) : null));
    show(<InputsScreen />, shell(ALL));
    expect(await screen.findByRole('rowheader', { name: 'E-1 Asha Khan' })).toBeTruthy();
    expect(screen.getByText(/1,250\.50/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Add an input' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Employee/ }), 'Asha');
    await userEvent.click(await screen.findByRole('option', { name: /Asha Khan/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: /Component/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['BONUS']);
    await userEvent.click(screen.getByRole('option', { name: 'BONUS' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Give an amount or units.')).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Amount' }), '1,50,000.1234');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts()).toHaveLength(1));
    expect(raw.at(-1)).toBe('{"items":[{"employmentId":"emp1","payPeriodId":"p1","componentId":"bonus","sourceType":"manual","amount":150000.1234}]}');
    expect((await within(dialog).findByRole('alert')).textContent).toMatch(/your own pay/i);
  });

  it('cancels only after asking, and only an input no run has used', async () => {
    api((_m, u) => (u.includes('/pay-inputs?') ? json({ items: [INPUT, { ...INPUT, id: 'i2', status: 'consumed' }], next: null }) : null));
    show(<InputsScreen />, shell(ALL));
    const buttons = await screen.findAllByRole('button', { name: 'Cancel the input of E-1 Asha Khan' });
    expect(buttons).toHaveLength(1);
    await userEvent.click(buttons[0]!);
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Cancel it' }));
    await vi.waitFor(() => expect(posts().map((c) => c.url)).toEqual(['/api/hrm/pay-inputs/i1/cancel']));
  });

  it('a reader is offered neither adding nor cancelling, and a denied list says so', async () => {
    api();
    show(<InputsScreen />, shell(['hrm.pay_inputs.read']));
    expect(await screen.findByRole('table')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Add|Cancel/ })).toBeNull();
    cleanup();
    api((_m, u) => (u.includes('/pay-inputs?') ? problem('errors.access.denied', 403) : null));
    show(<InputsScreen />, shell(['hrm.pay_inputs.read']));
    expect(await screen.findByText('You may not see this.')).toBeTruthy();
  });
});

describe('FR-KRN-LOC-01 both languages', () => {
  it('has every text in English and Urdu', () => expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort()));
});
