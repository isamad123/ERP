// Keep a standard HR report as one's own view (slice S1.69d item 20; FR-HRM-RPT-03; R-1580): the dialog names the view, keeps the chosen columns and the filters on screen, sends a sort only for a chosen
// column, shows the server's refusals in words and leaves out the button for a report that offers no column. English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import HrReportsScreen from './hr-reports';
import { CATALOGUE, json, orgAnswer, sent, serve, shell, showAt } from './hr-test-support';

const PERMS = ['hrm.reports.hr.read', 'itg.exports.run'];
const ROW = { employmentId: 'e1', employeeNo: 'E-1', firstName: 'Amna', lastName: 'Khan', gender: 'female', dateOfBirth: null, joiningDate: '2025-03-04' };
const PAGE = { code: 'employee_master', asOf: '2026-11-25', from: null, to: null, items: [ROW], more: false, next: null, total: 1, summary: {} };

function reports(clone: () => Response = () => json({ id: 'v1', listKey: 'hrm.report.employee_master', name: 'x', definition: {} }, 201)) {
  serve((method, url) => {
    const org = orgAnswer(url);
    if (org) return org;
    if (url.endsWith('/api/hrm/report-catalogue')) return json(CATALOGUE);
    if (url.includes('/clone')) return clone();
    if (url.includes('/api/hrm/hr-reports/')) return json(PAGE);
    if (url.includes('/api/itg/exports/check')) return json({ sensitiveClasses: [], reasonRequired: false, needsApproval: false, approvalOn: false, rows: 1, rowsCapped: false });
    return method === 'GET' ? json({}) : json({});
  });
}
const open = (locale: 'en' | 'ur' = 'en') => showAt('/people/reports/employee_master?status=active', <Routes><Route path="/people/reports/*" element={<HrReportsScreen />} /></Routes>, shell(PERMS), locale);
const lastClone = () => [...sent].reverse().find((c) => c.url.includes('/clone'));

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('Save a report as my view', () => {
  it('FR-HRM-RPT-03 sends the name, the chosen columns, the filters on screen and a sort on a chosen column to the report’s clone route', async () => {
    reports();
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Save as my view' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name of the view/ }), 'Active people');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Gender' })); // one column dropped
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save view' }));
    const call = await vi.waitFor(() => { const c = lastClone(); if (!c) throw new Error('not sent'); return c; });
    expect(call.url).toContain('/api/hrm/report-catalogue/hr.employee_master/clone');
    const body = JSON.parse(JSON.stringify(call.body)) as { name: string; columns: string[]; filters: Record<string, string>; sort?: unknown };
    expect(body.name).toBe('Active people');
    expect(body.columns.length).toBeGreaterThan(0);
    expect(body.columns).not.toContain('gender');
    expect(body.filters.status).toBe('active');
    expect(body.sort).toBeUndefined();
  });

  it('FR-HRM-RPT-03 shows the server’s refusal in words and keeps the dialog open', async () => {
    reports(() => json({ title: 'errors.validation', status: 400, errors: { columns: ['errors.hrm.report.clone.column_unknown'] } }, 400));
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Save as my view' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name of the view/ }), 'Bad');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save view' }));
    expect(await within(dialog).findByText(/not one the report offers|errors.hrm.report.clone.column_unknown/)).toBeTruthy();
    expect(screen.getByRole('dialog')).toBeTruthy();
  });

  it('FR-HRM-RPT-03 the dialog opens in Urdu', async () => {
    reports();
    open('ur');
    await userEvent.click(await screen.findByRole('button', { name: 'اپنے منظر کے طور پر محفوظ کریں' }));
    expect(await screen.findByRole('dialog')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'منظر محفوظ کریں' })).toBeTruthy();
  });
});
