// The company asset pages (slice S1.89 part b; FR-HRM-AST-01, -02, -06): which steps are offered for which state, what is sent, the serial number only from an answer that holds it, and one's own things.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { ShellValueProvider } from '../../shell/context';
import { COMPANY, json, posts, problem, sent, serve, shell } from './leave-test-kit';
import AssetsScreen from './assets';
import MyAssetsScreen from './assets-mine';

const HR = ['hrm.assets.manage', 'hrm.assets.issue', 'hrm.assets.read_value', 'hrm.employments.read'];
const type = { id: 't1', companyId: COMPANY, code: 'laptop', name: { en: 'Laptop' }, kind: 'asset', requiresAck: true, status: 'active' };
const asset = (o: Record<string, unknown> = {}) => ({ id: 'a1', companyId: COMPANY, assetTypeId: 't1', typeCode: 'laptop', tag: 'LT-7', description: 'Grey laptop', condition: 'good', status: 'in_stock', acquiredOn: null, serial: 'SN-99', recoveryValue: '123456789012.3400', ...o });
const issue = (o: Record<string, unknown> = {}) => ({ id: 'i1', employmentId: 'e1', employeeNo: 'E-1', issuedOn: '2026-12-01', expectedReturnOn: null, conditionOut: 'good', acknowledgedAt: null, status: 'issued', returnRequestedAt: null, returnRequestNote: null, returnedOn: null, conditionIn: null, returnNote: null, ...o });
const people = { items: [{ id: 'e1', employeeNo: 'E-1', status: 'active', person: { firstName: 'Sana', lastName: 'Khan' } }, { id: 'e2', employeeNo: 'E-2', status: 'separated', person: { firstName: 'Sana', lastName: 'Left' } }], next: null };

function open(path: string, permissions: string[], writable = true) {
  render(
    <MemoryRouter initialEntries={[path]}><I18nRoot locale="en"><ToastProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><ShellValueProvider value={shell(permissions, writable)}>
        <Routes><Route path="/assets/*" element={<AssetsScreen />} /><Route path="/me/assets" element={<MyAssetsScreen />} /></Routes>
      </ShellValueProvider></QueryClientProvider>
    </ToastProvider></I18nRoot></MemoryRouter>);
}
function register(a: Record<string, unknown> = {}, history: unknown[] = []) {
  serve((method, url) => {
    if (method !== 'GET') return json({ id: 'new', needsAck: true });
    if (url.includes('/types')) return json([type, { ...type, id: 't2', name: { en: 'Uniform' }, kind: 'consumable' }]);
    if (url.includes('employee-list')) return json(people);
    if (url.startsWith('/api/hrm/assets/a1')) return json({ asset: asset(a), history });
    return json({ total: 1, assets: [asset({ status: 'issued', ...a })], holders: [{ assetId: 'a1', employmentId: 'e1', employeeNo: 'E-1', issuedOn: '2026-12-01', expectedReturnOn: '2000-01-01', acknowledgedAt: null, returnRequestedAt: '2026-12-05T06:00:00Z' }] });
  });
}
const button = (name: string | RegExp) => screen.queryByRole('button', { name });
async function pick(label: RegExp, option: string) {
  await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: label }));
  await userEvent.click(await screen.findByRole('option', { name: option }));
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); document.title = ''; });

describe('FR-HRM-AST-01 S189b the register', () => {
  it('shows who has an asset and what waits for somebody', async () => {
    register();
    open('/assets', HR);
    const row = (await screen.findByRole('link', { name: 'LT-7' })).closest('tr') as HTMLElement;
    await waitFor(() => expect(row.textContent).toContain('Sana Khan · E-1'));
    for (const text of ['Laptop', 'SN-99', 'With an employee', 'Wants to give it back', 'Receipt not confirmed', /Expected back on/]) expect(within(row).getByText(text)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Waits for/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Not back in time' }));
    await waitFor(() => expect(sent.some((c) => c.url.includes('waiting=overdue'))).toBe(true));
  });

  it('asks nobody for a name it may not read, and offers no registering without the right', async () => {
    register();
    open('/assets', ['hrm.assets.issue']);
    await screen.findByRole('link', { name: 'LT-7' });
    expect(sent.some((c) => c.url.includes('employee-list'))).toBe(false);
    expect(screen.queryByRole('columnheader', { name: 'Serial number' })).toBeNull();
    expect(button('Register an asset')).toBeNull();
  });

  it('registers an asset with the value as the digits typed, and refuses a value that is no number before it is sent', async () => {
    register();
    open('/assets', HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Register an asset' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Asset tag/ }), 'LT-8');
    const value = screen.getByRole('textbox', { name: /Recovery value/ });
    await userEvent.type(value, '12x');
    expect(screen.getByText(/Write a number/)).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.clear(value);
    await userEvent.type(value, '999999999999.1234');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    const raw = vi.mocked(fetch).mock.calls.find(([, i]) => i?.method === 'POST')?.[1]?.body as string;
    expect(raw).toContain('"recoveryValue":999999999999.1234');
    expect(JSON.parse(raw)).toMatchObject({ companyId: COMPANY, assetTypeId: 't1', tag: 'LT-8', condition: 'new' });
  });

  it('says in the server’s words why it could not be read, and shows no register to a person without the right', async () => {
    serve((_m, url) => (url.includes('/types') ? json([]) : problem('errors.data.concurrency', 409)));
    open('/assets', HR);
    expect(await screen.findByRole('alert')).toBeTruthy();
    cleanup();
    open('/assets', []);
    expect(screen.getByText('Your role does not include the asset register.')).toBeTruthy();
  });
});

describe('FR-HRM-AST-01 S189b one asset', () => {
  it('is given only to somebody who works here now, and never offers a step the state does not allow', async () => {
    register();
    open('/assets/a1', HR);
    expect(await screen.findByRole('heading', { level: 1, name: 'LT-7' })).toBeTruthy();
    for (const name of ['Take back', 'Mark as lost']) expect(button(name)).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Give to an employee' }));
    await userEvent.type(screen.getByRole('combobox', { name: /Employee/ }), 'Sana');
    const options = await screen.findAllByRole('option', { name: /Sana/ }, { timeout: 3000 });
    expect(options).toHaveLength(1); // the person who has left is not offered
    await userEvent.click(options[0] as HTMLElement);
    await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Give to an employee' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: '/api/hrm/assets/a1/issue', body: { employmentId: 'e1', condition: 'good' } }));
  });

  it('is taken back with its condition and a note, and shows what the employee wrote', async () => {
    register({ status: 'issued' }, [issue({ returnRequestedAt: '2026-12-05T06:00:00Z', returnRequestNote: 'I have two' }), issue({ id: 'i0', status: 'returned', returnedOn: '2026-11-01', conditionIn: 'fair', returnNote: 'scratched' })]);
    open('/assets/a1', HR);
    expect(await screen.findByText('I have two')).toBeTruthy();
    expect(screen.getByText('scratched')).toBeTruthy();
    for (const name of ['Give to an employee', 'Retire']) expect(button(name)).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Take back' }));
    const send = within(screen.getByRole('dialog')).getByRole('button', { name: 'Take back' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true); // the condition has no default: somebody looks at it
    await pick(/Condition when it came back/, 'Poor');
    await userEvent.type(screen.getByRole('textbox', { name: /Note/ }), 'Lid broken');
    await userEvent.click(send);
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: '/api/hrm/assets/issues/i1/return', body: { condition: 'poor', note: 'Lid broken' } }));
  });

  it('sends only what was changed, offers nothing for a retired one, and nothing while the licence is read-only', async () => {
    register();
    open('/assets/a1', HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    expect((screen.getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    const what = screen.getByRole('textbox', { name: /What it is/ });
    await userEvent.clear(what);
    await userEvent.type(what, 'Black laptop');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toMatchObject({ url: '/api/hrm/assets/a1', body: { description: 'Black laptop' } }));
    expect(Object.keys(sent.find((c) => c.method === 'PUT')?.body ?? {})).toEqual(['description']);
    cleanup();
    register({ status: 'retired' });
    open('/assets/a1', HR);
    await screen.findByText('Retired');
    for (const name of ['Give to an employee', 'Change', 'Retire']) expect(button(name)).toBeNull();
    cleanup();
    register();
    open('/assets/a1', HR, false);
    expect((await screen.findByRole('button', { name: 'Give to an employee' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('R-2814 says that a value and a day of purchase can be changed but not emptied, and saves nothing then', async () => {
    register({ recoveryValue: '85000.0000', acquiredOn: null });
    open('/assets/a1', HR);
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    await userEvent.type(screen.getByRole('textbox', { name: /What it is/ }), ' black');
    const value = screen.getByRole('textbox', { name: /Recovery value/ });
    await userEvent.clear(value);
    expect(screen.getByText('This can be changed, but not emptied.')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(value, '90000');
    expect(screen.queryByText('This can be changed, but not emptied.')).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toMatchObject({ recoveryValue: 90000 }));
  });

  it('R-2815 reads the asset again after every failure, and never says that nothing was saved when the answer was lost', async () => {
    for (const lost of [() => problem('errors.unexpected', 500), () => { throw new TypeError('connection lost'); }]) {
      let taken = false;
      serve((method, url) => {
        if (method === 'POST') { taken = true; return lost(); }
        if (url.includes('/types')) return json([type]);
        if (url.includes('employee-list')) return json(people);
        return json(taken ? { asset: asset({ status: 'issued' }), history: [issue()] } : { asset: asset(), history: [] });
      });
      open('/assets/a1', HR);
      await userEvent.click(await screen.findByRole('button', { name: 'Retire' }));
      await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Retire' }));
      expect(await screen.findByText(/not known whether this was saved/)).toBeTruthy();
      expect(screen.queryByText(/Nothing was saved/)).toBeNull();
      await userEvent.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
      expect(await screen.findByRole('button', { name: 'Take back' })).toBeTruthy();
      expect(button('Give to an employee')).toBeNull();
      cleanup();
    }
  });

  it('puts no serial number and no person into the title, and answers an unknown one plainly', async () => {
    register({ status: 'issued' }, [issue()]);
    open('/assets/a1', HR);
    await screen.findByText('SN-99');
    expect(document.title).not.toMatch(/SN-99|Sana|LT-7/);
    expect(window.localStorage.length + window.sessionStorage.length).toBe(0);
    cleanup();
    serve(() => problem('errors.data.not_found', 404));
    open('/assets/zz', HR);
    expect(await screen.findByText('This is not there, or you may not see it.')).toBeTruthy();
    expect(button('Try again')).toBeNull();
  });
});

describe('FR-HRM-AST-06 S189b company things I have', () => {
  const mine = (o: Record<string, unknown> = {}) => ({ id: 'i1', tag: 'LT-7', typeCode: 'laptop', typeName: { en: 'Laptop' }, issuedOn: '2026-12-01', expectedReturnOn: null, returnedOn: null, status: 'issued', acknowledgedAt: null, returnRequestedAt: null, ...o });
  it('confirms receipt and asks once to give it back', async () => {
    serve((method) => (method === 'GET' ? json([mine()]) : json({ id: 'i1' })));
    open('/me/assets', ['hrm.assets.read_own']);
    await userEvent.click(await screen.findByRole('button', { name: 'I have received this: Laptop LT-7' }));
    await waitFor(() => expect(posts()[0]?.url).toBe('/api/hrm/assets/my/i1/acknowledge'));
    await userEvent.click(screen.getByRole('button', { name: /I want to give this back/ }));
    await userEvent.type(screen.getByRole('textbox', { name: /A note/ }), 'I have two');
    await userEvent.click(screen.getByRole('button', { name: 'Tell HR' }));
    await waitFor(() => expect(posts()[1]).toMatchObject({ url: '/api/hrm/assets/my/i1/return-request', body: { note: 'I have two' } }));
  });
  it('offers nothing for what was confirmed and asked, or given back', async () => {
    serve(() => json([mine({ acknowledgedAt: '2026-12-02T06:00:00Z', returnRequestedAt: '2026-12-03T06:00:00Z' }), mine({ id: 'i2', tag: 'LT-1', status: 'returned', returnedOn: '2026-11-01' })]));
    open('/me/assets', ['hrm.assets.read_own']);
    expect(await screen.findByText(/HR will arrange it/)).toBeTruthy();
    expect(screen.queryAllByRole('button')).toHaveLength(0);
  });
});
