// The executive workspace (slice S1.69c; FR-HRM-WSP-27 to -33, FR-UX-A11Y-09): the server's tiles with their names and definitions from the server, small groups that say so instead of a number,
// the in-tile explanation, drill-downs (and "outside your scope"), the pay tile with its currency, the map tile only when offered and its purpose, the definitions page, the denied state, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { formatMoney, serverTextsReady } from '@erp/i18n';
import type { ExecDashboard, ExecDefinition, ExecTile } from '../../api/executive';
import CURRENCIES from '../../../../../../tests/WebAnswers/executive-pay-currencies.json';
import PAY from '../../../../../../tests/WebAnswers/executive-pay.json';
import NONE_PAID from '../../../../../../tests/WebAnswers/executive-pay-none.json';
import ExecutiveScreen, { individualHref } from './executive';
import { COMPANY, UNIT, json, sent, serve, shell, showAt } from './hr-test-support';

const PERMS = ['hrm.executive_dashboard.read'];
const def = (code: string, more: Partial<ExecDefinition> = {}): ExecDefinition => ({
  code, nameKey: `reports.exec.${code}.name`, definitionKey: `reports.exec.${code}.definition`, source: 'hr.employees', measure: 'headcount', unit: 'people', values: ['people'], rates: {},
  levels: ['department', 'location', 'region'], individualReport: null, fieldClass: null, period: false, requirement: 'FR-HRM-WSP-27', ...more,
});
const tile = (code: string, more: Partial<ExecTile> = {}): ExecTile => ({
  code, nameKey: `reports.exec.${code}.name`, unit: 'people', definition: def(code), asOf: '2026-12-16T06:00:00Z', from: null, to: null, levels: ['department', 'location', 'region'],
  individual: null, cacheable: true, available: true, people: 13, suppressed: false, values: { people: '13' }, rates: {}, ...more,
});
const DASHBOARD: ExecDashboard = {
  generatedAt: '2026-12-16T06:00:00Z', today: '2026-12-16', from: '2026-10-01', to: '2026-12-16', companyId: COMPANY, floor: 5,
  tiles: [
    tile('headcount'),
    tile('department_headcount', {
      breakdown: { level: 'department', groups: [
        { key: UNIT, name: { en: 'Operations', ur: 'آپریشنز' }, people: 6, suppressed: false, values: { people: '6' } },
        { key: 'u-small', name: { en: 'Legal' }, people: null, suppressed: true, values: null },
      ], rest: { people: 7, suppressed: false, values: { people: '7' }, truncated: 0 } },
    }),
    tile('absenteeism', {
      unit: 'days', from: '2026-10-01', to: '2026-12-16', values: { workingDays: '240', absentDays: '12', attendedDays: '220', lateDays: '11', halfDays: '0' }, rates: { absenceRate: '5.00', lateRate: '5.00' },
      definition: def('absenteeism', { values: ['workingDays', 'absentDays', 'attendedDays', 'lateDays', 'halfDays'], rates: { absenceRate: ['absentDays', 'workingDays'], lateRate: ['lateDays', 'attendedDays'] }, period: true }),
    }),
    tile('task_completion', { people: null, suppressed: true, values: null, rates: null }),
    tile('compensation', {
      unit: 'money', cacheable: false, values: { gross: '1300079.625', net: '1170000.8125', employerCost: '65000.0013' },
      definition: def('compensation', { values: ['gross', 'net', 'employerCost'], fieldClass: 'salary', requirement: 'FR-HRM-WSP-33' }), about: { currency: 'PKR', periods: [{ from: '2026-11-01', to: '2026-11-30' }], periodEnds: ['2026-11-30'], notYetPaid: [], smallNotYetPaid: 0 },
    }),
  ],
  map: { offered: false, reason: 'permission' },
};

const serveExec = (dashboard: ExecDashboard = DASHBOARD) => serve((_m, url) => {
  if (url.includes('/api/hrm/executive/dashboard')) {
    const code = new URL(url, 'http://test').searchParams.get('codes');
    return json({ ...dashboard, tiles: dashboard.tiles.filter((t) => !code || t.code === code) }); // the screen asks for each tile on its own
  }
  if (url.includes('/api/hrm/executive/indicators/department_headcount')) return json({ code: 'x', level: 'location' }, 404);
  if (url.includes('/api/hrm/executive/indicators/')) {
    return json({ code: 'headcount', level: 'department', generatedAt: '2026-12-16T06:00:00Z', cacheable: false, available: true, people: 13, floor: 5, groups: [
      { key: UNIT, name: { en: 'Operations' }, people: 6, suppressed: false, values: { people: '6' } },
      { key: 'u-b', name: { en: 'Legal' }, people: null, suppressed: true, values: null },
    ], rest: { people: 7, suppressed: false, values: { people: '7' }, truncated: 0 } });
  }
  if (url.includes('/api/hrm/executive/definitions')) return json({ definitions: dashboard.tiles.map((t) => t.definition) });
  if (url.includes('/api/hrm/executive/map')) {
    return json({ level: 'aggregated', generatedAt: '2026-12-16T06:00:00Z', floor: 5, summary: { companyId: COMPANY, date: '2026-12-16', sites: [{ siteId: 's1', code: 'LHR', name: { en: 'Lahore office' } }],
      bySite: [{ siteId: 's1', suppressed: false, punches: 9, people: 7, inside: 8, outside: 1, exceptions: 1, sentLater: 0 }, { siteId: 's2', suppressed: true }] } });
  }
  return json({});
});

const open = async (path = '/people/executive', perms = PERMS, locale: 'en' | 'ur' = 'en') => {
  await serverTextsReady;
  return showAt(path, <Routes><Route path="/people/executive/*" element={<ExecutiveScreen />} /></Routes>, shell(perms), locale);
};
const region = async (name: string) => screen.findByRole('region', { name });

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('Executive dashboard', () => {
  it('FR-HRM-WSP-27 shows each tile under its server name with the server\'s figures and the time they were made', async () => {
    serveExec();
    await open();
    const headcount = await region('Total headcount');
    expect(within(headcount).getAllByText('13').length).toBe(2); // the people and the one value of the tile
    expect(screen.getByRole('status').textContent).toContain('Groups of fewer than 5 people show no number');
    const asked = sent.filter((c) => c.url.includes('/api/hrm/executive/dashboard'));
    expect(asked).toHaveLength(DASHBOARD.tiles.length); // one request per tile, in parallel
    expect(asked.every((c) => c.url.includes(`companyId=${COMPANY}`) && /codes=[a-z_]+/.test(c.url))).toBe(true);
    const absence = await region('Absenteeism and late arrivals');
    expect(within(absence).getAllByText('5.00%', { selector: 'bdi' })).toHaveLength(2); // the absence and the late rate, from the server's decimal text
    expect(within(absence).getByText('Absence rate')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'How every figure is calculated' }).getAttribute('href')).toBe('/people/executive/definitions');
  });

  it('FR-HRM-WSP-28 a group under the floor says so instead of showing a number, and so does a whole figure', async () => {
    serveExec();
    await open();
    const departments = await region('Departmental headcount');
    const rows = within(departments).getAllByRole('row');
    expect(rows.some((r) => r.textContent?.includes('Operations') && r.textContent.includes('6'))).toBe(true);
    expect(rows.some((r) => r.textContent?.includes('Legal') && r.textContent.includes('Fewer than 5'))).toBe(true);
    expect(rows.some((r) => r.textContent?.includes('Small groups combined') && r.textContent.includes('7'))).toBe(true); // the small groups only ever together (R-1399)
    expect(within(await region('Task completion and overdue tasks')).getByText('Fewer than 5 people: no figure is shown.')).toBeTruthy();
  });

  it('FR-HRM-WSP-31 "How is this calculated?" shows the server\'s definition of the figure and the figures it uses', async () => {
    serveExec();
    await open();
    const headcount = await region('Total headcount');
    await userEvent.click(within(headcount).getByRole('button', { name: 'How is this calculated?' }));
    expect(within(headcount).getByText(/Everyone employed today in your scope/)).toBeTruthy();
    expect(within(headcount).getByText('Figures used: People')).toBeTruthy();
    expect(within(headcount).getByRole('button', { name: 'Hide the calculation' }).getAttribute('aria-expanded')).toBe('true');
  });

  it('FR-HRM-WSP-28 a drill-down asks the server for the level and shows its groups; a place outside the scope says so', async () => {
    serveExec();
    await open();
    const headcount = await region('Total headcount');
    await userEvent.click(within(headcount).getByRole('button', { name: 'Department' }));
    expect(await within(headcount).findByRole('region', { name: 'Total headcount by Department' })).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/executive/indicators/headcount?') && c.url.includes('level=department'))).toBe(true);
    const departments = await region('Departmental headcount');
    await userEvent.click(within(departments).getByRole('button', { name: 'Location' }));
    expect(await within(departments).findByText('That level or place is outside your scope.')).toBeTruthy();
  });

  it('FR-HRM-WSP-33 FR-HRM-WSP-32 the pay tile shows exact amounts with the currency and says it is never kept offline', async () => {
    serveExec();
    await open();
    const pay = await region('Compensation totals');
    expect(within(pay).getByText(formatMoney('1300079.625', 'PKR', 'en'))).toBeTruthy(); // money in the locale's form (review L5)
    expect(within(pay).getByText('This figure needs a connection; it is never kept offline.')).toBeTruthy();
    expect(within(await region('Total headcount')).getByText('This figure may be kept on the phone for offline viewing.')).toBeTruthy();
  });

  const onlyPay = (tile: unknown) => serveExec({ ...DASHBOARD, tiles: [tile as ExecTile] });

  it('G33 (A42) the pay tile says which pay periods are added up and which pay groups have no finished payroll', async () => {
    onlyPay(PAY);
    await open();
    const pay = await region('Compensation totals');
    expect(within(pay).getByText(formatMoney(PAY.values.gross, 'PKR', 'en'))).toBeTruthy();
    const said = pay.textContent ?? '';
    expect(said).toMatch(/Different pay periods are added up here.*Oct.*2026.*; .*Nov.*2026/);
    expect(within(pay).getByText('Not in these figures, because no payroll is finished yet: Directors.')).toBeTruthy();
    cleanup();
    onlyPay({ ...PAY, about: { ...PAY.about, periods: PAY.about.periods.slice(1), notYetPaid: [], smallNotYetPaid: 2 } });
    await open();
    const one = await region('Compensation totals');
    expect(one.textContent).toMatch(/Pay period: .*Nov.*2026/);
    expect(within(one).getByText('2 small pay groups have no finished payroll yet and are not in these figures.')).toBeTruthy();
    expect(one.textContent).not.toMatch(/because no payroll is finished yet/);
  });

  it('R-3583 where nobody was paid yet the pay tile says so: no 0, no line about pay periods without one, and who is missing', async () => {
    onlyPay(NONE_PAID);
    await open();
    const pay = await region('Compensation totals');
    expect(within(pay).getByText('No payroll is finished yet for these people, so there is no amount to show.')).toBeTruthy();
    expect(within(pay).getByText('Not in these figures, because no payroll is finished yet: Plant.')).toBeTruthy();
    expect(pay.textContent).not.toMatch(/Gross|pay period|Pay period|: \./);
  });

  it('G33 (A42) different currencies are figures of their own, never a sum', async () => {
    onlyPay(CURRENCIES);
    await open();
    const pay = await region('Compensation totals');
    expect(within(pay).getByText('Pay in different currencies is never added up.')).toBeTruthy();
    for (const c of CURRENCIES.byCurrency) expect(within(within(pay).getByRole('group', { name: c.currency })).getByText(formatMoney(c.values.gross, c.currency, 'en'))).toBeTruthy();
    expect(within(pay).getByText(/Small groups \(fewer than 5 people\) are left out/)).toBeTruthy();
  });

  it('FR-HRM-WSP-30 the location summary is absent unless offered, and when offered asks why and shows counts per site', async () => {
    serveExec();
    await open();
    await region('Total headcount');
    expect(screen.queryByRole('region', { name: 'Location summary' })).toBeNull();
    cleanup();
    serveExec({ ...DASHBOARD, map: { offered: true, companies: [COMPANY], eventLevelCompanies: [] } });
    await open();
    const map = await region('Location summary');
    await userEvent.type(within(map).getByRole('textbox', { name: 'Why you are looking' }), 'Board review');
    await userEvent.click(within(map).getByRole('button', { name: 'Show the summary' }));
    expect(await within(map).findByText('Lahore office')).toBeTruthy();
    expect(within(map).getAllByRole('row').some((r) => r.textContent?.includes('s2') && r.textContent.includes('Fewer than 5'))).toBe(true); // a site under the floor shows no counts (review M1)
    expect(sent.find((c) => c.url.includes('/api/hrm/executive/map'))?.url).toContain('purpose=Board%20review');
    expect(within(map).queryByRole('link', { name: 'Open the attendance map' })).toBeNull();
  });

  it('FR-HRM-WSP-31 the definitions page lists every definition from the server', async () => {
    serveExec();
    await open('/people/executive/definitions');
    expect(await screen.findByRole('heading', { name: 'How the executive figures are calculated' })).toBeTruthy();
    expect(await screen.findByRole('region', { name: 'Total headcount' })).toBeTruthy();
    expect(within(screen.getByRole('region', { name: 'Compensation totals' })).getByText('Shown only to roles that may read pay.')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Back to the executive dashboard' }).getAttribute('href')).toBe('/people/executive');
  });

  it('is denied without the permission, and reads in Urdu', async () => {
    serveExec();
    await open('/people/executive', []);
    expect(screen.getByText('You do not have access to the executive dashboard.')).toBeTruthy();
    cleanup();
    serveExec();
    await open('/people/executive', PERMS, 'ur');
    expect(await screen.findByRole('heading', { name: 'ایگزیکٹو ڈیش بورڈ' })).toBeTruthy();
    expect(await screen.findByRole('region', { name: 'کل افرادی قوت' })).toBeTruthy();
  });

  it('FR-HRM-WSP-28 the list of people opens the report behind the figure with the same filters', () => {
    expect(individualHref({ report: 'hr.employee_master', query: { companyId: COMPANY, unitId: UNIT } })).toBe(`/people/reports/employee_master?companyId=${COMPANY}&unitId=${UNIT}`);
    expect(individualHref({ report: 'attendance.dashboard', query: {} })).toBe('/time/dashboard');
    expect(individualHref({ report: 'leave.balance_summary', query: {} })).toBe('/time/leave-admin/reports');
    expect(individualHref({ report: 'tasks.overdue', query: {} })).toBe('/tasks/reports');
  });
});
