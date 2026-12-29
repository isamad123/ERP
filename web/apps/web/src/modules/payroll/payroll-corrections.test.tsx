// Corrections in payroll on their pages (gap part G7), fed with the real answers of the server that the integration tests compare (R-3441): a year of periods that is in use (R-3763), a table version put
// right or taken away (R-3764), a salary replaced because it was wrong (R-3768) and the report of overridden rules (R-3766).
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/payrollExceptions.en.json';
import ur from '@erp/i18n/messages/payrollExceptions.ur.json';
import ALL_EXCEPTIONS from '../../../../../../tests/WebAnswers/exceptions.json';
import PAY_EXCEPTIONS from '../../../../../../tests/WebAnswers/pay-exceptions.json';
import IN_USE from '../../../../../../tests/WebAnswers/periods-in-use.json';
import CORRECTED from '../../../../../../tests/WebAnswers/salary-corrected.json';
import TABLES from '../../../../../../tests/WebAnswers/tax-tables.json';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import CalendarScreen from './calendar';
import { ExceptionsTab } from './payroll-exceptions';
import PayrollReportsPage from './payroll-reports';
import SalaryPanel from './salary-tab';
import TaxScreen from './tax';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-01 a year of periods made by mistake', () => {
  const GROUP = { id: 'g1', code: 'MONTHLY', nameI18n: { en: 'MONTHLY' }, frequency: 'monthly', isActive: true };
  const PERIOD = {
    id: 'p1', companyId: COMPANY, payGroupId: 'g1', payGroupCode: 'MONTHLY', periodNo: 1, taxYear: 2027, startDate: '2027-07-01', endDate: '2027-07-31', cutOffDate: '2027-07-28', paymentDate: '2027-08-05',
    status: 'future', daysToCutOff: 200, daysToPayment: 210, rowVersion: 1,
  };
  const answer = (removal: () => Response) => serve((m, u) => (m === 'POST' ? removal() : u.includes('/pay-groups') ? json({ items: [GROUP], next: null }) : u.includes('/pay-calendar') ? json({ items: [PERIOD], more: false }) : json({})));
  const open = async () => {
    show(<CalendarScreen />, shell(['hrm.pay_periods.read', 'hrm.pay_groups.read', 'hrm.pay_periods.generate']));
    await userEvent.click(await screen.findByRole('button', { name: 'Take away a year' }));
    return screen.findByRole('dialog', { name: 'Take away a year' });
  };

  it('G7 FR-HRM-PAY-01 names what uses the year when the server refuses, and leaves the dialog open', async () => {
    answer(() => json(IN_USE, 409));
    const dialog = await open();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /year/i }), '2027');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Take away the periods' }));
    expect(await within(dialog).findByText(/In use by: payroll runs\./)).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/pay-groups/g1/periods/remove', body: { taxYear: 2027 } });
  });

  it('G7 FR-HRM-PAY-01 asks for the year first, and is not offered to a reader', async () => {
    answer(() => json({}));
    const dialog = await open();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Take away the periods' }));
    expect(posts()).toHaveLength(0);
    cleanup();
    show(<CalendarScreen />, shell(['hrm.pay_periods.read', 'hrm.pay_groups.read']));
    await screen.findByRole('table', { name: 'Payroll calendar' });
    expect(screen.queryByRole('button', { name: 'Take away a year' })).toBeNull();
  });
});

describe('FR-HRM-PAY-21 a table version nothing was calculated with', () => {
  const [, NEWER] = TABLES.items;
  const open = async (after: () => Response = () => json({ status: 'pending', requestId: 'req-9' }, 202)) => {
    serve((m, u) => (m === 'POST' ? after() : u.includes('/api/hrm/pay/tax/tables') ? json(TABLES) : json({})));
    show(<TaxScreen />, shell(['hrm.statutory_tables.read', 'hrm.statutory_tables.create']));
    return screen.findByRole('table', { name: `Versions of ${NEWER!.code}` });
  };

  it('G7 FR-HRM-PAY-21 is offered only where the server says so, and sends the right rows with a reason and the version it was read with', async () => {
    const table = await open();
    expect(within(table).getAllByRole('button', { name: /^Correct / })).toHaveLength(1);
    await userEvent.click(within(table).getByRole('button', { name: /^Correct / }));
    const dialog = await screen.findByRole('dialog', { name: /^Correct / });
    const rate = within(dialog).getByRole('textbox', { name: 'Rate, row 2' }) as HTMLInputElement;
    expect(rate.value).toBe('0.3');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(posts()).toHaveLength(0);
    expect(within(dialog).getByText('Give the reason.')).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Row 2 mistyped');
    await userEvent.clear(rate);
    await userEvent.type(rate, '0.03');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `/api/hrm/pay/tax/tables/${NEWER!.id}/correct`, body: { reason: 'Row 2 mistyped', rowVersion: NEWER!.rowVersion, rows: [{ seq: 1 }, { seq: 2, lowerBound: 600000, rate: 0.03 }] } });
    expect(await screen.findByText(/applies once another payroll manager approves it \(request req-9\)/)).toBeTruthy();
  });

  it('G7 FR-HRM-PAY-21 takes a version away with a reason; without a clear answer it is not known, never "not done"', async () => {
    const table = await open(() => { throw new TypeError('network'); });
    await userEvent.click(within(table).getByRole('button', { name: /^Take away / }));
    const dialog = await screen.findByRole('dialog', { name: /^Take away / });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Not in force this year');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Take away' }));
    expect(await within(dialog).findByText(/not known/i)).toBeTruthy();
    expect(posts()[0]?.body).toEqual({ takeAway: true, reason: 'Not in force this year', rowVersion: NEWER!.rowVersion });
  });
});

describe('FR-HRM-PAY-06 a salary that was wrong from its first day', () => {
  const RIGHTS = ['hrm.pay.compensation.read', 'hrm.salary_structures.read'];

  it('G7 FR-HRM-PAY-06 the wrong salary stays in the history and is marked as replaced; the right one counts', async () => {
    serve((_m, u) => (u.includes('/compensation') ? json(CORRECTED) : json({ items: [], next: null })));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell(RIGHTS));
    const cards = await screen.findAllByRole('heading', { level: 3 });
    const wrong = cards.filter((h) => within(h).queryByText('Replaced: was wrong'));
    expect(wrong).toHaveLength(CORRECTED.history.filter((h) => h.replaced).length);
    expect(wrong).toHaveLength(1);
    expect(within(wrong[0]!.closest('section')!).getAllByText(/500,000/).length).toBeGreaterThan(0);
  });

  it('G7 FR-HRM-PAY-06 the correction starts on the first day of the wrong salary', async () => {
    serve((_m, u) => (u.includes('/compensation') ? json({ ...CORRECTED, pending: 0, mayChange: true }) : u.includes('/detail') ? json({ components: [] }) : json({ items: [], kinds: [], next: null })));
    show(<SalaryPanel employmentId="emp1" companyId={COMPANY} />, shell(RIGHTS));
    await userEvent.click(await screen.findByRole('button', { name: 'Correct the newest salary' }));
    const dialog = await screen.findByRole('dialog', { name: 'Correct the newest salary' });
    const [year, month, day] = CORRECTED.history.find((h) => h.current)!.validFrom.split('-').map(Number);
    const shownParts = within(dialog).getAllByRole('spinbutton').map((p) => Number(p.getAttribute('aria-valuenow'))).sort((a, b) => a - b);
    expect(shownParts).toEqual([year, month, day].map(Number).sort((a, b) => a - b));
  });
});

describe('FR-HRM-PAY-29 FR-KRN-AUD-04 the report of overridden rules', () => {
  const ROW = PAY_EXCEPTIONS.items[0]!;

  it('G7 FR-HRM-PAY-29 the payroll reports show who decided, who asked and why, for a chosen time', async () => {
    serve((_m, u) => (u.startsWith('/api/hrm/pay/exceptions') ? json(PAY_EXCEPTIONS) : json({ items: [], reports: [], next: null })));
    show(<PayrollReportsPage />, shell(['hrm.pay_reports.read']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Overridden rules' }));
    const table = await screen.findByRole('table', { name: 'Overridden rules' });
    const row = within(table).getAllByRole('row')[1]!;
    expect(within(row).getByText('Payslip taken back')).toBeTruthy();
    for (const text of [ROW.about.join(' · '), ROW.decidedByName, ROW.requestedByName, ROW.reason]) expect(within(row).getByText(text)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Show' }));
    expect(sent.filter((c) => c.url.startsWith('/api/hrm/pay/exceptions')).length).toBeGreaterThan(0);
    expect(sent.some((c) => c.url.startsWith('/api/aud/exceptions'))).toBe(false);
  });

  it('G7 FR-KRN-AUD-04 the audit page reads every decision, offers the export only with its right, and tells a refusal apart from an empty list', async () => {
    serve(() => json(ALL_EXCEPTIONS));
    show(<ExceptionsTab />, shell(['aud.security_events.view', 'itg.exports.run']));
    expect(await screen.findByRole('table', { name: 'Overridden rules' })).toBeTruthy();
    expect(screen.getByRole('button', { name: /Export/ })).toBeTruthy();
    cleanup();
    serve(() => json({ items: [], next: null }));
    show(<ExceptionsTab />, shell(['aud.security_events.view']));
    expect(await screen.findByText('No rule was overridden in this period')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Export/ })).toBeNull();
    cleanup();
    serve(() => problem('errors.access.forbidden', 403));
    show(<ExceptionsTab />, shell([]));
    expect(await screen.findByText('You may not see this report.')).toBeTruthy();
  });

  it('every text exists in English and Urdu', () => expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort()));
});
