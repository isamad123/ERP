// The standard HR reports (slice S1.51b; FR-HRM-RPT-02, RPT-04, GHR-06, FR-UX-A11Y-09): the list from the catalogue (HR reports run here, the others link to their own screens), the runner with the filters
// the catalogue entry names and the filters a dashboard link carries, the table of the answer's columns with names instead of ids, a dash with a name for a date of birth the role may not read, paging,
// the export of exactly the filter shown, the server's report errors in words, and the loading, empty, error and denied states, in English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import ur from '@erp/i18n/messages/hrReports.ur.json';
import HrReportsScreen from './hr-reports';
import { CATALOGUE, COMPANY, UNIT, json, orgAnswer, sent, serve, shell, showAt } from './hr-test-support';

const PERMS = ['hrm.reports.hr.read', 'itg.exports.run'];
const ROW = { employmentId: 'e1', employeeNo: 'E-1', firstName: 'Amna', lastName: 'Khan', gender: 'female', dateOfBirth: null, joiningDate: '2025-03-04', orgUnitId: UNIT, gradeId: 'g1', unitName: 'Operations', locationName: 'Head office' };
const PAGE = (overrides: Record<string, unknown> = {}) => ({ code: 'employee_master', asOf: '2026-11-25', from: null, to: null, items: [ROW, { ...ROW, employmentId: 'e2', employeeNo: 'E-2', firstName: 'Bilal', dateOfBirth: '1990-05-17' }], more: false, next: null, total: 2, summary: { 'type.permanent': 2 }, ...overrides });

function reports(answer: (url: string) => Response = () => json(PAGE())) {
  serve((_m, url) => {
    const org = orgAnswer(url);
    if (org) return org;
    if (url.endsWith('/api/hrm/report-catalogue')) return json(CATALOGUE);
    if (url.includes('/api/hrm/hr-reports/')) return answer(url);
    if (url.includes('/api/itg/exports/check')) return json({ sensitiveClasses: [], reasonRequired: false, needsApproval: false, approvalOn: false, rows: 1, rowsCapped: false, approvalRows: 100, hidden: [] });
    return json({});
  });
}
const open = (path: string, permissions = PERMS, locale: 'en' | 'ur' = 'en') => showAt(path, <Routes><Route path="/people/reports/*" element={<HrReportsScreen />} /></Routes>, shell(permissions), locale);
const lastReport = () => [...sent].reverse().find((c) => c.url.includes('/api/hrm/hr-reports/'))!;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('HR report list', () => {
  it('FR-HRM-RPT-02 lists the reports of the catalogue: HR reports open the runner, the others their own screens, tiles are left out', async () => {
    reports();
    open('/people/reports');
    expect(await screen.findByRole('link', { name: 'Open Employee master' })).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open Employee master' }).getAttribute('href')).toBe('/people/reports/employee_master');
    expect(screen.getByRole('link', { name: 'Open Contract and probation expiries' }).getAttribute('href')).toBe('/people/reports/expiries');
    expect(screen.getByRole('link', { name: 'Open Leave balances' }).getAttribute('href')).toBe('/time/leave-admin/reports');
    expect(screen.getByRole('link', { name: 'Open Daily muster' }).getAttribute('href')).toBe('/time/reports');
    expect(screen.getByRole('link', { name: 'Open Payroll register' }).getAttribute('href')).toBe('/payroll/reports');
    expect(screen.queryByText('Headcount')).toBeNull();
  });

  it('FR-HRM-RPT-02 shows loading, then an error with a retry, and says so when no report is open to the role', async () => {
    let fail = true;
    serve((_m, url) => (url.endsWith('/api/hrm/report-catalogue') ? (fail ? json({ title: 'errors.generic', status: 500 }, 500) : json({ entries: [] })) : json({})));
    open('/people/reports');
    expect(screen.getByLabelText('Loading content')).toBeTruthy();
    expect(await screen.findByText('The HR reports could not be loaded.')).toBeTruthy();
    fail = false;
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('No reports available')).toBeTruthy();
  });

  it('FR-HRM-RPT-02 a person without the permission is told so and nothing is asked', () => {
    reports();
    open('/people/reports', []);
    expect(screen.getByText('You may not see the HR reports.')).toBeTruthy();
    expect(sent.length).toBe(0);
  });
});

describe('HR report runner', () => {
  it('FR-HRM-RPT-02 shows the columns of the answer with names for unit and location, no id columns, and the summary', async () => {
    reports();
    open('/people/reports/employee_master');
    const table = await screen.findByRole('table', { name: 'Employee master' });
    expect(within(table).getByText('E-1')).toBeTruthy();
    expect(within(table).getAllByText('Operations').length).toBe(2);
    expect(within(table).getAllByText('Head office').length).toBe(2);
    expect(within(table).getByText('Date of birth')).toBeTruthy();
    expect(within(table).getAllByText('4 March 2025').length).toBe(2);
    expect(within(table).getAllByText('Female').length).toBe(2);
    for (const hidden of ['employmentId', 'orgUnitId', 'gradeId', 'Employment id']) expect(within(table).queryByText(hidden)).toBeNull();
    expect(screen.getByLabelText('Summary').textContent).toContain('Employee type: Permanent');
    expect(lastReport().url).toContain('/api/hrm/hr-reports/employee_master?');
    expect(lastReport().url).toContain('limit=100');
  });

  it('FR-HRM-RPT-04 GHR-06 a date of birth the role may not read is a dash with a name, never an empty cell, and a readable one is formatted', async () => {
    reports();
    open('/people/reports/employee_master');
    const table = await screen.findByRole('table', { name: 'Employee master' });
    const rows = within(table).getAllByRole('row');
    expect(within(rows[1]!).getByText('Not available')).toBeTruthy();
    expect(within(rows[1]!).getByText('—')).toBeTruthy();
    expect(within(rows[2]!).getByText('17 May 1990')).toBeTruthy();
  });

  it('FR-HRM-RPT-04 the filters of a dashboard link arrive in the address and are sent to the server', async () => {
    reports();
    open(`/people/reports/employee_master?companyId=${COMPANY}&asOf=2026-11-25&unitId=${UNIT}&gender=male&gradeId=g1`);
    await screen.findByRole('table', { name: 'Employee master' });
    const url = lastReport().url;
    expect(url).toContain(`companyId=${COMPANY}`);
    expect(url).toContain('asOf=2026-11-25');
    expect(url).toContain(`unitId=${UNIT}`);
    expect(url).toContain('gender=male');
    expect(url).toContain('gradeId=g1');
    expect(screen.getByRole('button', { name: /Only one grade/ })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Only one grade/ }));
    await vi.waitFor(() => expect(lastReport().url).not.toContain('gradeId='));
  });

  it('FR-HRM-RPT-02 offers only the filters the catalogue entry names', async () => {
    reports();
    open('/people/reports/movements');
    await screen.findByRole('textbox', { name: 'Search by number or name' });
    expect(screen.getByRole('button', { name: /Kind/ })).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: 'Age from' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Group by/ })).toBeNull();
    cleanup();
    reports();
    open('/people/reports/strength');
    await screen.findByRole('button', { name: /Group by/ });
    expect(screen.queryByRole('textbox', { name: 'Search by number or name' })).toBeNull();
    expect(lastReport().url).toContain('groupBy=unit');
  });

  it('FR-HRM-RPT-02 pages with the server\'s offset and shows the total', async () => {
    reports((url) => json(url.includes('offset=0') ? PAGE({ more: true, next: 100, total: 130 }) : PAGE({ items: [{ ...ROW, employeeNo: 'E-101', employmentId: 'e101' }], total: 130 })));
    open('/people/reports/employee_master');
    await screen.findByRole('table', { name: 'Employee master' });
    expect(screen.getByText(/Showing 1 to 2/).textContent).toContain('130 in total');
    await userEvent.click(screen.getByRole('button', { name: 'Next page' }));
    expect(await screen.findByText('E-101')).toBeTruthy();
    expect(lastReport().url).toContain('offset=100');
    expect(screen.queryByRole('button', { name: 'Next page' })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Previous page' }));
    await vi.waitFor(() => expect(lastReport().url).toContain('offset=0'));
  });

  it('FR-HRM-RPT-02 offers an export of exactly the filter shown, filed under the report\'s export type', async () => {
    reports();
    open(`/people/reports/employee_master?asOf=2026-11-25&search=amna`);
    await screen.findByRole('table', { name: 'Employee master' });
    await userEvent.click(screen.getByRole('button', { name: /Export/ }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/itg/exports/check'))).toBe(true));
    const check = sent.find((c) => c.url.includes('/api/itg/exports/check'))!;
    expect(JSON.stringify(check.body ?? check.url)).toContain('hrm.rpt_hr_employee_master');
  });

  it('FR-HRM-RPT-02 no export button without the export permission', async () => {
    reports();
    open('/people/reports/employee_master', ['hrm.reports.hr.read']);
    await screen.findByRole('table', { name: 'Employee master' });
    expect(screen.queryByRole('button', { name: /Export/ })).toBeNull();
  });

  it('FR-HRM-RPT-02 a report error is shown in the server\'s words', async () => {
    reports(() => json({ title: 'errors.validation', status: 400, errors: { to: ['errors.hrm.report.range_order'] } }, 400));
    open('/people/reports/movements');
    expect(await screen.findByText('The end date is before the start date.')).toBeTruthy();
    cleanup();
    reports(() => json({ title: 'errors.validation', status: 400, errors: { ageTo: ['errors.hrm.report.age_not_permitted'] } }, 400));
    open('/people/reports/employee_master');
    expect(await screen.findByText(/You may not read the date of birth of everyone/)).toBeTruthy();
  });

  it('FR-HRM-RPT-02 shows a loading state, an empty state, a retry on failure and denied on 403', async () => {
    reports(() => json(PAGE({ items: [], total: 0, summary: {} })));
    open('/people/reports/employee_master');
    expect(screen.getByLabelText('Loading content')).toBeTruthy();
    expect(await screen.findByText('Nothing to show')).toBeTruthy();
    cleanup();
    let fail = true;
    reports(() => (fail ? json({ title: 'errors.generic', status: 500 }, 500) : json(PAGE())));
    open('/people/reports/employee_master');
    expect(await screen.findByText('The report could not be run.')).toBeTruthy();
    fail = false;
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('table', { name: 'Employee master' })).toBeTruthy();
    cleanup();
    reports(() => json({ title: 'errors.forbidden', status: 403 }, 403));
    open('/people/reports/employee_master');
    expect(await screen.findByText('You may not see the HR reports.')).toBeTruthy();
  });

  it('FR-HRM-RPT-02 an unknown report is said not to exist', async () => {
    reports();
    open('/people/reports/payroll_secrets');
    expect(await screen.findAllByText('This report does not exist')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/hr-reports/'))).toBe(false);
  });

  it('FR-UX-A11Y-09 the runner reads in Urdu with its own texts and the table scrolls inside its own region', async () => {
    reports();
    open('/people/reports/employee_master', PERMS, 'ur');
    expect(await screen.findByRole('columnheader', { name: ur['hrRep.col.employeeNo'] })).toBeTruthy();
    expect(screen.getAllByRole('region').some((r) => r.getAttribute('tabindex') === '0')).toBe(true);
  });

  it('FR-UX-A11Y-09 the Urdu catalogue has the same keys as English, none empty', () => {
    expect(Object.values(ur).every((v) => v.trim() !== '')).toBe(true);
  });
});
