// The what-if screen (slice S1.75a item 1; FR-HRM-PAY-36, GHR-06): a calculated run is chosen, changes are added and checked before they are sent, the answer shows the totals before and
// after with exact money, how it was worked out (each change in words and the server's notes), the biggest movers with their lines and steps, a refusal in the server's words, the denied
// state and the texts in both languages. Every number is FICTIONAL test data (AS-4).
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/whatif.en.json';
import ur from '@erp/i18n/messages/whatif.ur.json';
import { COMPANY, json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import WhatIfScreen from './whatif';

const RUNS = { items: [{ id: 'r1', runNo: 'PR-TEST-001', status: 'calculated', currencyCode: 'PKR', companyId: COMPANY }, { id: 'r0', runNo: 'PR-TEST-000', status: 'created', currencyCode: 'PKR', companyId: COMPANY }] };
const RESULTS = { items: [{ id: 'x1', employmentId: 'e1', employeeNo: 'E-1', correctsResultId: null }, { id: 'x2', employmentId: 'e2', employeeNo: 'E-2', correctsResultId: null }] };
const totals = (n: string) => ({ gross: n, reimbursements: '0.00', deductions: '1000.00', net: n, employerCost: '0.00' });
const ANSWER = {
  runId: 'r1', runNo: 'PR-TEST-001', kind: 'regular', currencyCode: 'PKR', periodStart: '2027-04-01', periodEnd: '2027-04-30', engineVersion: 'S1.54b.1',
  explanation: { changes: [{ index: 0, kind: 'raise', percent: '10', from: '2027-04-01', components: null }], notes: ['hrm.pay.whatif.note.same_snapshot', 'hrm.pay.whatif.note.nothing_written'] },
  summary: { employees: 2, changed: 2, incomplete: 0, hypothetical: 0, removed: 0, before: totals('178000.00'), after: totals('196000.00'), difference: totals('18000.00') },
  components: [{ componentId: 'c1', code: 'BASIC', kind: 'earning', statutory: false, before: '180000.00', after: '198000.00', difference: '18000.00' }],
  people: [{
    employmentId: 'e1', employeeNo: 'E-1', hypothetical: false, removed: false, changed: true, comparable: true, before: totals('99000.00'), after: totals('109000.00'), netDifference: '10000.00',
    lines: [{ componentId: 'c1', code: 'BASIC', kind: 'earning', statutory: false, before: '100000.00', after: '110000.00', difference: '10000.00' }], problems: [],
    steps: [{ component: 'BASIC', step: 'fixed', text: 'fixed amount 110000 by calendar days' }],
  }],
  truncated: false,
};

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const company = { id: COMPANY, code: 'C1', name: { en: 'First company' } };
const page = (permissions: string[], handler: (url: string, method: string) => Response | undefined) => {
  serve((method, url) => handler(url, method) ?? json({}));
  show(<Routes><Route path="/payroll/what-if" element={<WhatIfScreen />} /></Routes>, { ...shell(permissions), activeCompany: company }, '/payroll/what-if');
};
const choose = async () => {
  await userEvent.click(await screen.findByRole('button', { name: /Pay run/ }));
  expect(screen.queryByRole('option', { name: 'PR-TEST-000' })).toBeNull(); // not calculated yet
  await userEvent.click(await screen.findByRole('option', { name: 'PR-TEST-001' }));
};
const base = (url: string) => (url.startsWith('/api/hrm/pay-runs?') ? json(RUNS) : url.startsWith('/api/hrm/pay-runs/r1/results') ? json(RESULTS) : undefined);

describe('FR_HRM_PAY_36 what-if payroll', () => {
  it('FR_HRM_PAY_36 asks for a calculated run, checks a raise before sending it, then shows the totals, the reasons and the people with their steps', async () => {
    page(['hrm.pay.simulate'], (url, method) => (method === 'POST' && url === '/api/hrm/pay/whatif' ? json(ANSWER) : base(url)));
    expect(await screen.findByText('Choose a calculated pay run to start.')).toBeTruthy();
    expect(screen.getByText(/Nothing here changes a pay run or saves a result/)).toBeTruthy();
    await choose();
    await userEvent.click(await screen.findByRole('button', { name: 'Add a pay raise' }));
    const go = screen.getByRole('button', { name: 'Work it out' }) as HTMLButtonElement;
    expect(go.disabled).toBe(true);
    expect(screen.getByText('Enter the percentage as a number, for example 10 or -2.5.')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Raise in percent/ }), '10');
    expect((screen.getByRole('button', { name: 'Work it out' }) as HTMLButtonElement).disabled).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Work it out' }));

    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/pay/whatif')?.body).toEqual({ runId: 'r1', changes: [{ kind: 'raise', percent: 10 }] });
    const table = await screen.findByRole('table', { name: 'Totals before and after' });
    const net = within(table).getByRole('row', { name: /Net pay/ });
    expect(within(net).getByText(/178,000\.00/)).toBeTruthy();
    expect(within(net).getByText(/196,000\.00/)).toBeTruthy();
    expect(within(net).getByText(/18,000\.00/)).toBeTruthy();
    expect(screen.getByText('2 people, 2 with a different result, 0 that could not be worked out.')).toBeTruthy();

    // How it was worked out: the change in words and the server's notes.
    expect(screen.getByText('Every amount of the earning components rises by 10 percent from 2027-04-01.')).toBeTruthy();
    expect(screen.getByText(/Both sides are worked out from the same stored facts of the run/)).toBeTruthy();
    expect(screen.getByText(/Nothing is saved and nothing reaches a pay run/)).toBeTruthy();

    // The people, with the lines and the steps of one.
    const people = screen.getByRole('table', { name: 'People with the biggest differences' });
    const row = within(people).getByRole('row', { name: /E-1/ });
    expect(within(row).getByText(/10,000\.00.*\(more\)/)).toBeTruthy();
    await userEvent.click(within(row).getByRole('button', { name: 'Show' }));
    expect(await screen.findByRole('table', { name: 'Pay of employee E-1' })).toBeTruthy();
    expect(screen.getByText('BASIC: fixed amount 110000 by calendar days')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Hide' }).getAttribute('aria-expanded')).toBe('true');
  });

  it('FR_HRM_PAY_36 sends people who leave and people who join like an existing employee', async () => {
    page(['hrm.pay.simulate'], (url, method) => (method === 'POST' && url === '/api/hrm/pay/whatif' ? json({ ...ANSWER, explanation: { changes: [{ index: 0, kind: 'headcount', remove: 1, add: 2, template: 'E-1' }], notes: [] } }) : base(url)));
    await choose();
    await userEvent.click(await screen.findByRole('button', { name: 'Add people leaving or joining' }));
    await userEvent.click(await screen.findByRole('checkbox', { name: 'E-2' }));
    await userEvent.type(screen.getByRole('textbox', { name: /People who join/ }), '2');
    expect(screen.getByText('Choose the employee the new people are like.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Join like this employee/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'E-1' }));
    await userEvent.click(screen.getByRole('button', { name: 'Work it out' }));
    expect(await screen.findByText('1 people leave and 2 people like E-1 join.')).toBeTruthy();
    expect(sent.find((c) => c.method === 'POST' && c.url === '/api/hrm/pay/whatif')?.body).toEqual({ runId: 'r1', changes: [{ kind: 'headcount', remove: ['e2'], templateEmploymentId: 'e1', count: 2 }] });
  });

  it('FR_HRM_PAY_36 says a person could not be worked out and why, never a zero, and leaves them out of the comparison', async () => {
    const broken = {
      ...ANSWER,
      summary: { ...ANSWER.summary, incomplete: 1 },
      people: [{ ...ANSWER.people[0]!, comparable: false, changed: false, problems: [{ key: 'errors.hrm.pay.whatif.nothing_to_change', subject: 'BASIC' }], lines: [], steps: [] }],
    };
    page(['hrm.pay.simulate'], (url, method) => (method === 'POST' && url === '/api/hrm/pay/whatif' ? json(broken) : base(url)));
    await choose();
    await userEvent.click(await screen.findByRole('button', { name: 'Add a pay raise' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Raise in percent/ }), '5');
    await userEvent.click(screen.getByRole('button', { name: 'Work it out' }));
    expect(await screen.findByText(/1 people could not be worked out on one side/)).toBeTruthy();
    const row = within(screen.getByRole('table', { name: 'People with the biggest differences' })).getByRole('row', { name: /E-1/ });
    expect(within(row).getByText('Could not be worked out')).toBeTruthy();
    await userEvent.click(within(row).getByRole('button', { name: 'Show' }));
    expect(await screen.findByText(/The change does not touch this person's pay\. \(BASIC\)/)).toBeTruthy();
  });

  it('GHR_06 shows the server\'s words for a refusal and the denied state without the right', async () => {
    page(['hrm.pay.simulate'], (url, method) => (method === 'POST' && url === '/api/hrm/pay/whatif' ? problem('x', 403, ['errors.hrm.pay.whatif.salary_class_required']) : base(url)));
    await choose();
    await userEvent.click(await screen.findByRole('button', { name: 'Add a pay raise' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Raise in percent/ }), '5');
    await userEvent.click(screen.getByRole('button', { name: 'Work it out' }));
    expect(await screen.findByText('You need access to salary figures to run a simulation.')).toBeTruthy();
    cleanup();
    page([], () => undefined);
    expect(await screen.findByText('You do not have access to the what-if payroll.')).toBeTruthy();
    expect(sent.filter((c) => c.url === '/api/hrm/pay/whatif')).toHaveLength(0); // the screen without the right asks nothing
  });

  it('FR_HRM_PAY_36 has every text in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => /\p{Script=Arabic}/u.test(v) || /^[\d\s{}.,:;()·-]*$/.test(v))).toBe(true);
  });
});
