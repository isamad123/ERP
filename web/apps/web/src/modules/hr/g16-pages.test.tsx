// Gap part G16: the reorganisation page with several steps typed in fields and its effect in lists (B13), own fields of an employment (B84), and the saved views of an HR report (B64),
// each fed with the server's recorded answers (tests/WebAnswers, R-3441).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import IMPACT from '../../../../../../tests/WebAnswers/restructure-impact.json';
import STEPS from '../../../../../../tests/WebAnswers/restructure-steps.json';
import OWN from '../../../../../../tests/WebAnswers/own-fields-employment.json';
import VIEWS from '../../../../../../tests/WebAnswers/report-views.json';
import Restructures from './positions-restructure';
import EmploymentOwnFields from './employee-own-fields';
import HrReportsScreen from '../hrm/hr-reports';
import { CATALOGUE, COMPANY, json, orgAnswer, sent, serve, shell, showAt } from '../hrm/hr-test-support';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const position = (code: string) => ({ id: `id-${code}`, companyId: COMPANY, positionCode: code, title: `Title ${code}`, orgUnitId: 'u1', gradeId: null, reportsToPositionId: null, locationId: null, budgetedFte: '2', status: 'open', validFrom: '2026-01-01', validTo: null, rowVersion: 1 });
const plan = { id: 'r1', companyId: COMPANY, name: 'Office reorganisation', effectiveDate: '2027-01-09', reasonCode: 'business_need', status: 'draft', rowVersion: 2 };

function reorganisation() {
  serve((method, url) => {
    if (method !== 'GET') return json({ id: 'r1', steps: 3 });
    if (url.startsWith('/api/hrm/restructure-steps')) return json({ ...STEPS, more: false, next: null });
    if (url.startsWith('/api/hrm/restructures/r1/impact')) return json(IMPACT);
    if (url.startsWith('/api/hrm/restructures')) return json({ items: [plan], total: 1, more: false, next: null });
    if (url.startsWith('/api/hrm/positions')) return json({ items: ['ARCHIVIST', 'CLERK', 'DRIVER', 'TYPIST'].map(position), total: 4, more: false, next: null });
    if (url.startsWith('/api/org/org-units')) return json({ items: [], more: false, next: null });
    if (url.startsWith('/api/hrm/employment-catalogue')) return json({ employeeTypes: [], kinds: [{ code: 'transfer', name: { en: 'Transfer' }, reasons: [{ code: 'business_need', name: { en: 'Business need' } }] }] });
    return json({});
  });
  return showAt('/positions-tools', <Restructures />, shell(['hrm.restructures.create', 'hrm.restructures.publish']));
}

describe('FR-HRM-POS-05 the reorganisation page', () => {
  it('shows every step in words and the effect as lists, with no program text', async () => {
    reorganisation();
    await userEvent.click(await screen.findByRole('button', { name: 'Open Office reorganisation' }));
    const steps = await screen.findByRole('list', { name: 'Steps' });
    expect(within(steps).getAllByRole('listitem')).toHaveLength(2);
    expect(await within(steps).findByText(/Merge TYPIST Title TYPIST into CLERK Title CLERK/)).toBeTruthy();
    expect(within(steps).getByText(/Split DRIVER Title DRIVER/)).toBeTruthy();
    const table = await screen.findByRole('table', { name: 'Positions before and after' });
    expect(within(table).getByText('ARCHIVIST Archivist')).toBeTruthy();
    expect(within(table).getByText('New')).toBeTruthy();
    expect(screen.getByText('Nothing stops this plan.')).toBeTruthy();
    expect(document.querySelector('pre')).toBeNull();
    expect(document.body.textContent).not.toContain('JSON');
  });

  it('adds a move from fields and sends every step, in order', async () => {
    reorganisation();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Open Office reorganisation' }));
    await user.click(await screen.findByRole('button', { name: 'Add a step' }));
    const dialog = await screen.findByRole('dialog');
    const save = within(dialog).getByRole('button', { name: 'Save step' });
    expect((save as HTMLButtonElement).disabled).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: /Position/ }));
    await user.click(await screen.findByRole('option', { name: /CLERK/ }));
    await user.click(within(dialog).getByRole('checkbox', { name: 'Reports to no position' }));
    await user.click(save);
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toBeTruthy());
    const put = sent.find((c) => c.method === 'PUT')!;
    expect(put.url).toBe('/api/hrm/restructures/r1/steps');
    const body = put.body as { steps: { kind: string; plan: unknown }[] };
    expect(body.steps.map((s) => s.kind)).toEqual(['merge', 'split', 'move']);
    expect(body.steps[2]?.plan).toEqual({ position: 'CLERK', clearReportsTo: true, moveHolders: true });
    expect(body.steps[0]?.plan).toEqual(STEPS.items[0]?.plan);
  });

  it('removes a step by sending the others', async () => {
    reorganisation();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Open Office reorganisation' }));
    await user.click(await screen.findByRole('button', { name: 'Remove step 1' }));
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toBeTruthy());
    expect((sent.find((c) => c.method === 'PUT')!.body as { steps: { kind: string }[] }).steps.map((s) => s.kind)).toEqual(['split']);
  });
});

describe('FR-KRN-MET-02 own fields of an employment', () => {
  function employment(permissions: string[]) {
    serve((method, url) => {
      if (method === 'PUT') return json({ id: 'e1', rowVersion: 4 });
      if (url.startsWith('/api/kernel/custom-fields/hrm.employments')) return json(OWN);
      if (url.startsWith('/api/hrm/employments/e1')) return json({ id: 'e1', companyId: COMPANY, rowVersion: 3, custom: {} });
      return json({});
    });
    return showAt('/e', <EmploymentOwnFields employmentId="e1" companyId={COMPANY} />, shell(permissions));
  }

  it('demands a compulsory field before it sends, then sends what was typed with the row version', async () => {
    employment(['hrm.employments.create']);
    const user = userEvent.setup();
    const save = await screen.findByRole('button', { name: 'Save' });
    await user.click(save);
    expect(sent.some((c) => c.method === 'PUT')).toBe(false);
    await user.type(screen.getByLabelText(/Badge/), 'B-7');
    await user.click(save);
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toBeTruthy());
    expect(sent.find((c) => c.method === 'PUT')!.body).toEqual({ custom: { badge: 'B-7' }, rowVersion: 3 });
  });

  it('offers no change without the right', async () => {
    employment([]);
    expect(await screen.findByText('Badge')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });
});

describe('FR-HRM-RPT-03 saved views of an HR report', () => {
  const ROW = (employeeNo: string, title: string) => ({ employmentId: employeeNo, employeeNo, title, firstName: 'A' });
  function reports() {
    serve((method, url) => {
      if (method !== 'GET') return json(VIEWS[0]);
      const org = orgAnswer(url);
      if (org) return org;
      if (url.endsWith('/api/hrm/report-catalogue')) {
        return json({ entries: CATALOGUE.entries.map((e) => (e.code === 'hr.employee_master' ? { ...e, columns: ['employmentId', 'employeeNo', 'firstName', 'title'] } : e)) });
      }
      if (url.startsWith('/api/cfg/saved-views?list=hrm.report.employee_master')) return json(VIEWS);
      if (url.startsWith('/api/cfg/saved-views')) return json([]);
      if (url.includes('/api/hrm/hr-reports/')) return json({ code: 'employee_master', asOf: '2026-12-30', items: [ROW('E-1', 'Archivist'), ROW('E-2', 'Zoologist')], more: false, next: null, total: 2, summary: {} });
      return json({});
    });
  }
  const open = (path: string) => showAt(path, <Routes><Route path="/people/reports/*" element={<HrReportsScreen />} /></Routes>, shell(['hrm.reports.hr.read']));

  it('lists them on the list of reports, each leading to its report', async () => {
    reports();
    open('/people/reports');
    expect((await screen.findByRole('link', { name: 'Names and titles' })).getAttribute('href')).toBe(`/people/reports/employee_master?view=${VIEWS[0]?.id}`);
  });

  it('opens a view: its filters are asked, its columns shown, its order applied', async () => {
    reports();
    open(`/people/reports/employee_master?view=${VIEWS[0]?.id}`);
    await waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/hr-reports/') && c.url.includes('status=active'))).toBe(true));
    const table = await screen.findByRole('table', { name: 'Employee master' });
    await waitFor(() => expect(within(table).queryByText('First name')).toBeNull());
    const rows = within(table).getAllByRole('row').slice(1).map((r) => r.textContent);
    expect(rows).toEqual(['E-2Zoologist', 'E-1Archivist']);
  });

  it('changes and removes one’s own view', async () => {
    reports();
    open(`/people/reports/employee_master?view=${VIEWS[0]?.id}`);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change view' }));
    const dialog = await screen.findByRole('dialog');
    await user.clear(within(dialog).getByLabelText(/Name of the view|Name/));
    await user.type(within(dialog).getByLabelText(/Name of the view|Name/), 'Renamed');
    await user.click(within(dialog).getByRole('button', { name: /Save/ }));
    await waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toBeTruthy());
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ listKey: 'hrm.report.employee_master', name: 'Renamed', rowVersion: 1 });
    await user.click(await screen.findByRole('button', { name: 'Remove view' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Remove view' }));
    await waitFor(() => expect(sent.find((c) => c.method === 'DELETE')).toBeTruthy());
    expect(sent.find((c) => c.method === 'DELETE')!.url).toBe(`/api/cfg/saved-views/${VIEWS[0]?.id}?rowVersion=1`);
  });
});
