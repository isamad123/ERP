// The salary pages (slice S1.86; FR-HRM-PAY-02 to -07, GHR-06, FR-XM-32): what is sent (exact digits), what is shown as waiting, amounts and actions only as the server answers them, refusals in the
// server's words, nothing kept in the browser, and both languages complete.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { createMemoryRouter, Route, RouterProvider, Routes } from 'react-router';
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
import SalaryPanel from './salary-tab';
import SalaryAfterHire from './salary-hire';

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
    if (url.includes('/pay-inputs/waiting')) return json({ requests: 0, mine: 0, ended: 0, own: [], cancelling: [] });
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
  it('G6 FR-HRM-PAY-02 offers the words of the tax rule, writes a plain no for a part not taxed on purpose, and names a word no rule knows', async () => {
    const words = { tax: [{ word: 'taxable', effect: 'added' }, { word: 'pre_tax', effect: 'taken_off' }], other: ['pensionable'], kinds: ['yearly_bonus'] };
    const version = { ...VERSIONS[0]!, statutoryFlags: { taxabel: true, pensionable: false } };
    api((m, u) => (m === 'POST' && u.endsWith('/versions') ? json({ ...component('basic'), incomplete: [], versions: [version] })
      : u.includes('/pay-components/basic/detail') ? json({ ...component('basic'), incomplete: [], currentVersionId: 'v1', versions: [version], words }) : null));
    open(<ComponentsScreen />, shell(ALL), '/basic');
    expect(await screen.findByText('taxabel, pensionable: no')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'New version' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/Not a word of your tax rule or contribution schemes: taxabel\./)).toBeTruthy();
    expect(within(dialog).getByText(/Your tax rule knows: yearly_bonus\./)).toBeTruthy();
    const taxed = () => within(dialog).getByRole('checkbox', { name: 'taxable: added to the taxable income' }) as HTMLInputElement;
    const never = () => within(dialog).getByRole('checkbox', { name: /^Not taxed, on purpose/ }) as HTMLInputElement;
    await userEvent.click(taxed());
    await userEvent.click(never());
    expect([taxed().checked, never().checked]).toEqual([false, true]); // one or the other
    await userEvent.clear(within(dialog).getByRole('textbox', { name: 'Other marks' }));
    expect(within(dialog).queryByText(/Not a word of/)).toBeNull();
    await typeDate(dialog, /Applies from/, '2027-01-01');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save the version' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/versions'))).toBe(true));
    expect((posts().find((c) => c.url.endsWith('/versions'))!.body as { statutoryFlags: unknown }).statutoryFlags).toEqual({ taxable: false, pensionable: false });
  });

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
    const usd = <T extends object>(c: T) => ({ ...c, currencyCode: 'USD' });
    api((m, u) => {
      if (m === 'PUT') { pending = 1; return json({ status: 'pending', requestId: 'r' }, 202); }
      return u.includes('/salary-structures/s1/detail') ? json({ ...STRUCTURE, pending, components: STRUCTURE.components.map(usd), history: STRUCTURE.history.map(usd) }) : null;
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

  it('review M4: starts from the newest list whatever day is on show, keeps a component that starts later, and offers nothing while a change waits', async () => {
    const later = line('bonus', { evaluationOrder: 30, validFrom: '2098-07-01' });
    const ending = line('house', { evaluationOrder: 20, defaultPercent: 45, validTo: '2099-01-01' });
    const list = { ...STRUCTURE, components: [STRUCTURE.components[0], ending], history: [STRUCTURE.history[0], ending, later, line('levy', { validTo: '2026-02-01' })] };
    api((m, u) => (m === 'PUT' ? json(list) : u.includes('/salary-structures/s1/detail') ? json(list) : null));
    open(<StructuresScreen />, shell(ALL), '/s1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change the components' }));
    const dialog = await screen.findByRole('dialog');
    const names = () => within(dialog).getAllByRole('group').map((g) => g.querySelector('legend')?.textContent).filter(Boolean);
    expect(names()).toEqual(['BASIC', 'HOUSE', 'BONUS']); // not the one that has ended
    expect(within(dialog).getByText(/Already ends on 1 January 2099/)).toBeTruthy();
    await typeDate(dialog, /Applies from/, '2099-09-01');
    expect(names()).toEqual(['BASIC', 'BONUS']); // it has ended by then
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect((sent.find((c) => c.method === 'PUT')!.body as { components: { items: { componentId: string }[] } }).components.items.map((i) => i.componentId)).toEqual(['basic', 'bonus']);
    cleanup();
    api((_m, u) => (u.includes('/salary-structures/s1/detail') ? json({ ...list, pending: 1 }) : null));
    open(<StructuresScreen />, shell(ALL), '/s1');
    expect(await screen.findByText(/waits for another person to approve it/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Change the components' })).toBeNull();
  });

  it('review L8: a component whose default changes on a later day is listed once, with the default that starts last', async () => {
    const [now, next] = [line('house', { evaluationOrder: 20, defaultPercent: 40, validTo: '2099-01-01' }), line('house', { evaluationOrder: 20, defaultPercent: 50, validFrom: '2099-01-01' })];
    const list = { ...STRUCTURE, components: [STRUCTURE.components[0], now], history: [STRUCTURE.history[0], now, next] };
    api((m, u) => (m === 'PUT' || u.includes('/salary-structures/s1/detail') ? json(list) : null));
    open(<StructuresScreen />, shell(ALL), '/s1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change the components' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getAllByRole('group', { name: 'HOUSE' })).toHaveLength(1);
    await typeDate(dialog, /Applies from/, '2099-02-01');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ components: { items: [{ componentId: 'basic' }, { componentId: 'house', defaultPercent: 50 }] } });
  });

  it('review M5: another day can be typed: the field stays, and the server is asked for whole years only', async () => {
    api();
    open(<StructuresScreen />, shell(ALL), '/s1');
    const group = await screen.findByRole('group', { name: /Show the list as of/ });
    const year = within(group).getAllByRole('spinbutton').find((x) => x.getAttribute('data-type') === 'year')!;
    year.focus();
    await userEvent.keyboard('2027');
    expect(year.isConnected).toBe(true);
    expect(year.textContent).toBe('2027');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('asOf=2027-12-26'))).toBe(true));
    expect(sent.filter((c) => /asOf=0/.test(c.url))).toEqual([]);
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

  it('review M1: the step after a hire has an address of its own, fills in the joining date, and "Later" leaves for the employee without a salary', async () => {
    api((_m, u) => (u.endsWith('/employments/emp1') ? json({ id: 'emp1', companyId: COMPANY, personId: 'p', joiningDate: '2026-12-15' }) : null));
    const router = createMemoryRouter([{ path: '/people/employees/new/salary/:id', element: <SalaryAfterHire /> }, { path: '/people/employees/:id', element: <p>the profile</p> }], { initialEntries: ['/people/employees/new/salary/emp1'] });
    render(
      <I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <ShellValueProvider value={shell(ALL)}><RouterProvider router={router} /></ShellValueProvider>
      </QueryClientProvider></ToastProvider></I18nRoot>,
    );
    await userEvent.click(await screen.findByRole('button', { name: 'Give a salary' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(within(dialog).getByRole('group', { name: /Applies from/ })).getAllByRole('spinbutton').map((x) => x.textContent).join('')).toMatch(/15/);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await userEvent.click(screen.getByRole('button', { name: 'Later' }));
    expect(await screen.findByText('the profile')).toBeTruthy();
    expect(posts()).toEqual([]);
  });

  it('review N3: who may not give this salary is taken to the employee instead of a step with nothing to do', async () => {
    api((_m, u) => (u.endsWith('/employments/emp1') ? json({ id: 'emp1', companyId: COMPANY, personId: 'p', joiningDate: '2026-12-15' }) : u.includes('/compensation') ? json(answerOf({ mayChange: false })) : null));
    show(<Routes><Route path="/people/employees/new/salary/:id" element={<SalaryAfterHire />} /><Route path="/people/employees/:id" element={<p>the profile</p>} /></Routes>, shell(ALL), '/people/employees/new/salary/emp1');
    expect(await screen.findByText('the profile')).toBeTruthy();
    expect(sent.filter((c) => c.url.includes('/compensation'))).toHaveLength(1); // one read, one entry in the access log
  });

  it('review M7: warns that a month payroll has locked without the employee will not be paid, for a first salary too', async () => {
    api((_m, u) => (u.includes('/compensation') ? json(answerOf({ lockedUntil: '2026-11-30' })) : null));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} startOn="2026-11-01" />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Give a salary' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/already locked the months until 30 November 2026 without this employee/)).toBeTruthy();
    await typeDate(dialog, /Applies from/, '2026-12-01');
    expect(within(dialog).queryByText(/already locked/)).toBeNull();
  });

  it('review L1, L2, L3 and N1: at least one value, no second change while one waits, every digit shown, and what the salary pays without a value', async () => {
    const all = [...STRUCTURE.components.map((c) => ({ ...c, isMandatory: false })), line('bonus', { evaluationOrder: 30 })];
    api((_m, u) => (u.includes('/salary-structures/s1/detail') ? json({ ...STRUCTURE, components: all, history: all }) : null));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} startOn="2026-12-01" />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Give a salary' }));
    const dialog = await screen.findByRole('dialog');
    await pick(dialog, /Salary structure/, /STAFF/);
    expect(await within(dialog).findByText(/without a value here: BONUS/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText(/Give at least one value/)).toBeTruthy();
    expect(posts()).toEqual([]);
    cleanup();
    api((_m, u) => (u.includes('/compensation') ? json(answerOf({ current: { ...SALARY, grossAmount: 1250.5075 }, history: [{ ...SALARY, grossAmount: 1250.5075 }], pending: 1 })) : null));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell(ALL));
    expect(await screen.findByText(/1,250\.5075/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /salary/i })).toBeNull();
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

  it('R-3415: an entry waits for a payroll manager, the page says how many wait without naming an amount, and its maker takes it back', async () => {
    const none = { requests: 0, mine: 0, ended: 0, own: [] as unknown[], cancelling: [] as string[] };
    let waiting = none;
    api((m, u) => {
      if (m === 'POST' && u.endsWith('/take-back')) { waiting = { ...none, requests: 1 }; return json({ requestId: 'r1', status: 'withdrawn' }); }
      if (u.includes('/pay-inputs/waiting')) return json(waiting);
      if (m === 'POST' && u.endsWith('/pay-inputs')) { waiting = { ...none, requests: 2, mine: 1, own: [{ requestId: 'r1', kind: 'entry', requestedAt: '2026-11-20T05:00:00Z', lines: 1, ended: false }] }; return json({ status: 'pending', requestIds: ['r1'] }, 202); }
      return null;
    });
    show(<InputsScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Add an input' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Employee/ }), 'Asha');
    await userEvent.click(await screen.findByRole('option', { name: /Asha Khan/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: /Component/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'BONUS' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Amount' }), '500');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/^Sent to a payroll manager to approve it/)).toBeTruthy();
    expect(screen.queryByText('The input is saved.')).toBeNull();
    expect(await screen.findByText(/^2 requests wait for a payroll manager\./)).toBeTruthy();
    const own = await screen.findByRole('list', { name: 'Your requests nobody has decided' });
    await userEvent.click(within(own).getByRole('button', { name: /^Take back: 1 input entered 20 November 2026/ }));
    await vi.waitFor(() => expect(posts().at(-1)?.url).toBe('/api/hrm/pay-inputs/waiting/r1/take-back'));
    expect(await screen.findByText(/^1 request waits for a payroll manager\. The run/)).toBeTruthy();
    expect(screen.queryByRole('list', { name: 'Your requests nobody has decided' })).toBeNull();
  });

  it('R-3612: a request that ended without a decision is named, and its maker takes it back', async () => {
    let waiting: unknown = { requests: 0, mine: 0, ended: 1, own: [{ requestId: 'r9', kind: 'entry', requestedAt: '2026-11-20T05:00:00Z', lines: 2, ended: true }], cancelling: [] };
    api((m, u) => {
      if (m === 'POST' && u.endsWith('/take-back')) { waiting = { requests: 0, mine: 0, ended: 0, own: [], cancelling: [] }; return json({ requestId: 'r9', status: 'withdrawn' }); }
      return u.includes('/pay-inputs/waiting') ? json(waiting) : null;
    });
    show(<InputsScreen />, shell(ALL));
    expect(await screen.findByText(/^1 request ended undecided\. .* is not locked before that\.$/)).toBeTruthy();
    expect(screen.queryByText(/waits? for a payroll manager/)).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: /^Take back: 2 inputs entered 20 November 2026.*, ended$/ }));
    await vi.waitFor(() => expect(posts().map((c) => c.url)).toEqual(['/api/hrm/pay-inputs/waiting/r9/take-back']));
    await vi.waitFor(() => expect(screen.queryByText(/ended undecided/)).toBeNull());
  });

  it('review L4 and L5: an amount or units, never both; groups of several companies are named with their company', async () => {
    const other = '00000000-0000-7000-8000-000000000002';
    api((_m, u) => (u.includes('/pay-groups') ? json({ items: [COMPANY, other].map((companyId, i) => ({ id: `g${i + 1}`, companyId, code: 'M', nameI18n: { en: 'Monthly' }, frequency: 'monthly', isActive: true })) }) : null));
    show(<InputsScreen />, shell(ALL));
    expect(await screen.findByRole('button', { name: /M · .*Pay group/ })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Add an input' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Amount' }), '10');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Units/ }), '2');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Give an amount or units, not both.')).toBeTruthy();
    expect(posts()).toEqual([]);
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

  it('R-3415: a cancellation that waits is said to wait, and is not asked for twice', async () => {
    let cancelling: string[] = [];
    api((m, u) => {
      if (u.includes('/pay-inputs/waiting')) return json({ requests: cancelling.length, mine: 0, ended: 0, own: [], cancelling });
      if (u.includes('/pay-inputs?')) return json({ items: [INPUT], next: null });
      if (m === 'POST' && u.endsWith('/cancel')) { cancelling = ['i1']; return json({ status: 'pending', requestIds: ['r2'] }, 202); }
      return null;
    });
    show(<InputsScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Cancel the input of E-1 Asha Khan' }));
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Cancel it' }));
    expect(await screen.findByText(/^Sent to a payroll manager to approve it/)).toBeTruthy();
    expect(await screen.findByText('Cancellation waits')).toBeTruthy();
    expect(screen.queryByText('The input is cancelled.')).toBeNull();
    expect(screen.queryByRole('button', { name: /Cancel the input/ })).toBeNull();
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
