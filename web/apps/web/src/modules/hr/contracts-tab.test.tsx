// Entering and renewing a contract (slice S1.95 item 2; FR-HRM-EMP-09, FR-XM-05; R-2903, R-2904, R-3000, R-3001, R-3003, R-3004): what is offered, what is sent, the server's refusals at their field, terms that may not be seen, the word after a hire, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { loadLocale } from '@erp/i18n';
import { setWriteConfirmation } from '../../api/client';
import { COMPANY, json, lost, posts, problem, serve, shell, show } from '../hrm/expense-test-kit';
import ContractsTab, { ContractAfterHire } from './contracts-tab';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const RIGHTS = ['hrm.contracts.read', 'hrm.contracts.create'];
const contract = (id: string, extra: Record<string, unknown> = {}) => ({ id, companyId: COMPANY, employmentId: 'e1', contractNo: `CON-${id}`, startDate: '2026-01-01', endDate: '2026-12-31', renewalNoticeDays: 45, terms: { 'Working hours': '40 a week' }, renewsContractId: null, status: 'active', rowVersion: 4, ...extra });
const answer = (rows: unknown[], post?: () => Response) => serve((method, url) => (method === 'POST' ? post?.() ?? json({ id: 'n', contractNo: 'CON-9' }, 201) : json(url.startsWith('/api/hrm/contracts') ? { items: rows, next: null } : { id: 'e1', companyId: COMPANY, personId: 'p1', joiningDate: '2026-02-15', status: 'active' })));
const open = (rights = RIGHTS, writable = true, locale: 'en' | 'ur' = 'en') => show(<ContractsTab employmentId="e1" companyId={COMPANY} />, shell(rights, writable), '/', locale);
async function accessible() {
  const found = (await axe.run(document.querySelector('[role="dialog"]') ?? document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false }, 'html-has-lang': { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => `${v.id}: ${v.nodes[0]?.html ?? ''}`)).toEqual([]);
}
const setDate = async (user: ReturnType<typeof userEvent.setup>, label: RegExp, day: string, month: string, year: string) => {
  const parts = within(screen.getByRole('group', { name: label })).getAllByRole('spinbutton');
  for (const part of parts) {
    const what = part.getAttribute('aria-label') ?? '';
    await user.click(part);
    await user.keyboard(what.startsWith('day') ? day : what.startsWith('month') ? month : year);
  }
};

describe('FR-HRM-EMP-09 contracts of an employee', () => {
  it('offers the first contract from the joining date and sends dates, reminder and terms', async () => {
    answer([]);
    open();
    const user = userEvent.setup();
    expect(await screen.findByText('No contracts')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Enter a contract' }));
    const dialog = screen.getByRole('dialog', { name: 'Enter a contract' });
    await waitFor(() => expect(within(dialog).getByRole('group', { name: /^First day/ }).textContent).toMatch(/15.*2026/));
    await setDate(user, /^Last day/, '14', '02', '2027');
    await user.type(within(dialog).getByRole('textbox', { name: /^Remind this many days/ }), '3x');
    await user.click(within(dialog).getByRole('button', { name: 'Add a point' }));
    await user.type(within(dialog).getByRole('textbox', { name: 'What was agreed' }), '40 a week');
    await accessible();
    await user.click(within(dialog).getByRole('button', { name: 'Save the contract' }));
    expect(within(dialog).getByText('Write a whole number of days.')).toBeTruthy();
    expect(within(dialog).getByText('Name this point.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.clear(within(dialog).getByRole('textbox', { name: /^Remind this many days/ }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Remind this many days/ }), '30');
    await user.type(within(dialog).getByRole('textbox', { name: 'Point' }), 'Working hours');
    await user.click(within(dialog).getByRole('button', { name: 'Save the contract' }));
    expect(await screen.findByText(/Contract .CON-9. was saved\. Add the signed paper on the Documents tab\./)).toBeTruthy();
    expect(posts()).toEqual([expect.objectContaining({ url: '/api/hrm/employments/e1/contracts', body: { startDate: '2026-02-15', endDate: '2027-02-14', renewalNoticeDays: 30, terms: { 'Working hours': '40 a week' } } })]);
  });

  it('renews from the day after the end with the old terms and reminder, and names the version it read', async () => {
    answer([contract('1')]);
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Renew the contract .CON-1/ }));
    const dialog = screen.getByRole('dialog', { name: /Renew the contract .CON-1/ });
    expect(within(dialog).getByRole('group', { name: /^First day/ }).textContent).toMatch(/1.*2027/);
    expect((within(dialog).getByRole('textbox', { name: 'What was agreed' }) as HTMLInputElement).value).toBe('40 a week');
    await user.click(within(dialog).getByRole('button', { name: 'Save the contract' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/contracts/1/renew', body: { startDate: '2027-01-01', renewalNoticeDays: 45, terms: { 'Working hours': '40 a week' }, rowVersion: 4 } });
  });

  it('puts a refusal of the server at its field and another above the form, and keeps what was typed', async () => {
    const refusals = [problem('errors.data.invalid_request', 400, { startDate: ['errors.hrm.contract.overlaps'] }), problem('errors.hrm.contract.after_end', 409)];
    answer([contract('1')], () => refusals.shift()!);
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Renew the contract/ }));
    await user.click(screen.getByRole('button', { name: 'Save the contract' }));
    expect(await screen.findByText('Another contract of this employment covers these dates.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Save the contract' }));
    expect((await screen.findByRole('alert')).textContent).toMatch(/The employment ends before this contract would/);
    expect((screen.getByRole('textbox', { name: 'What was agreed' }) as HTMLInputElement).value).toBe('40 a week');
  });

  it('R-3000 R-3001 R-3011 keeps the form when the connection fails for the contract and for the list, and says when the contract is in the list after all', async () => {
    let state: 'up' | 'down' | 'saved' = 'up';
    for (const [after, found, element] of [['down', false, <ContractsTab key="t" employmentId="e1" companyId={COMPANY} />], ['saved', true, <ContractsTab key="t" employmentId="e1" companyId={COMPANY} />], ['saved', true, <ContractAfterHire key="h" employmentId="e1" companyId={COMPANY} />]] as const) {
      state = 'up';
      serve((method, url) => {
        if (method === 'POST') { state = after; return lost(); }
        if (state === 'down') return lost();
        return json(url.startsWith('/api/hrm/contracts') ? { items: state === 'saved' ? [contract('7', { startDate: '2026-02-15' })] : [], next: null } : { id: 'e1', companyId: COMPANY, personId: 'p1', joiningDate: '2026-02-15', status: 'active' });
      });
      show(element, shell(RIGHTS));
      const user = userEvent.setup();
      await user.click(await screen.findByRole('button', { name: /^Enter (a|the) contract$/ }));
      const dialog = screen.getByRole('dialog', { name: 'Enter a contract' });
      await waitFor(() => expect(within(dialog).getByRole('group', { name: /^First day/ }).textContent).toMatch(/15.*2026/));
      await user.click(within(dialog).getByRole('button', { name: 'Add a point' }));
      await user.type(within(dialog).getByRole('textbox', { name: 'Point' }), 'Hours');
      await user.click(within(dialog).getByRole('button', { name: 'Save the contract' }));
      await waitFor(() => expect(within(screen.getByRole('dialog')).getByRole('alert').textContent).toMatch(found ? /contract .CON-7. with this first day is in the list now/ : /not known whether the contract was saved/));
      expect((within(screen.getByRole('dialog')).getByRole('textbox', { name: 'Point' }) as HTMLInputElement).value).toBe('Hours');
      expect(within(screen.getByRole('dialog')).getByRole('group', { name: /^First day/ }).textContent, 'R-3011: the proposed first day stays').toMatch(/15.*2026/);
      cleanup();
    }
  });

  it('R-3004 says what an emptied reminder means for a renewal, and R-3003 that nothing was saved when the person said no', async () => {
    answer([contract('1')]);
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Renew the contract/ }));
    expect(screen.getByText('Leave it empty to keep the 45 days of the old contract.')).toBeTruthy();
    setWriteConfirmation(() => Promise.resolve(false));
    try {
      await user.click(screen.getByRole('button', { name: 'Save the contract' }));
      expect((await screen.findByRole('alert')).textContent).toMatch(/you chose not to change production/);
    } finally {
      setWriteConfirmation(null);
    }
  });

  it('R-2903 keeps terms a role may not see: they are neither shown as empty nor sent', async () => {
    const hidden = contract('1') as Record<string, unknown>;
    delete hidden.terms;
    answer([hidden]);
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Renew the contract/ }));
    expect(screen.getByText(/The terms of the old contract are kept/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add a point' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save the contract' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).not.toHaveProperty('terms');
  });

  it('offers a renewal only of a contract in force or expired that has a last day, and nothing without the right', async () => {
    answer([contract('1', { endDate: null }), contract('2', { status: 'renewed' }), contract('3', { status: 'expired' })]);
    open();
    expect((await screen.findAllByRole('button', { name: /Renew the contract/ })).map((b) => b.getAttribute('aria-label'))).toEqual([expect.stringMatching(/CON-3/)]);
    expect(screen.getByText('No end')).toBeTruthy();
    cleanup();
    open(['hrm.contracts.read']);
    await screen.findByRole('table');
    expect(screen.queryByRole('button')).toBeNull();
    cleanup();
    open(RIGHTS, false);
    expect((await screen.findByRole('button', { name: 'Enter a contract' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('R-2904 says after a hire that no contract is entered and opens the form; is silent when there is one or the person may not', async () => {
    answer([]);
    show(<ContractAfterHire employmentId="e1" companyId={COMPANY} />, shell(RIGHTS));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Enter the contract' }));
    expect(screen.getByRole('dialog', { name: 'Enter a contract' })).toBeTruthy();
    for (const [rows, rights] of [[[contract('1')], RIGHTS], [[], ['hrm.contracts.read']]] as const) {
      cleanup();
      answer([...rows]);
      show(<><ContractAfterHire employmentId="e1" companyId={COMPANY} /><p>here</p></>, shell([...rights]));
      await screen.findByText('here');
      await new Promise((r) => setTimeout(r, 20));
      expect(screen.queryByRole('button')).toBeNull();
    }
  });

  it('reads in Urdu', async () => {
    await loadLocale('ur');
    answer([contract('1')]);
    open(RIGHTS, true, 'ur');
    expect(await screen.findByRole('button', { name: 'معاہدہ درج کریں' })).toBeTruthy();
  });
});
