// The HR dashboard (slice S1.51b; FR-HRM-RPT-01, RPT-04, FR-UX-A11Y-09): six tiles from one answer, every count the server's number and a link to the list behind it with the same filters, a
// table alternative for each tile, the age tile that says so when the role may not read dates of birth, the leave tile that is denied on its own, and the loading, empty, error and denied states,
// in English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/hrReports.en.json';
import ur from '@erp/i18n/messages/hrReports.ur.json';
import LEAVE from '../../../../../../tests/WebAnswers/hr-dashboard-leave.json';
import HrDashboardScreen from './hr-dashboard';
import { DASH, json, orgAnswer, sent, serve, shell, showAt } from './hr-test-support';

const PERMS = ['hrm.reports.hr.read'];
const dash = (answer: Response | (() => Response) = json(DASH)) => serve((_m, url) => {
  const org = orgAnswer(url);
  if (org) return org;
  if (url.includes('/api/hrm/hr-dashboard')) return typeof answer === 'function' ? answer() : answer.clone();
  return json({});
});
const open = (locale: 'en' | 'ur' = 'en') => showAt('/people/dashboard', <HrDashboardScreen />, shell(PERMS), locale);
const tile = (name: string) => screen.getByRole('region', { name });
const links = (el: HTMLElement) => within(el).getAllByRole('link');

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('HR dashboard', () => {
  it('FR-HRM-RPT-01 shows the six tiles with the server\'s numbers', async () => {
    dash();
    open();
    expect(await screen.findByRole('region', { name: 'Headcount' })).toBeTruthy();
    for (const name of ['Headcount', 'Joiners and leavers', 'Gender and age mix', 'Attrition', 'Leave liability', 'Contract and probation ends']) expect(tile(name)).toBeTruthy();
    const headcount = tile('Headcount');
    expect(within(headcount).getByRole('link', { name: /^42 Headcount/ })).toBeTruthy();
    expect(within(headcount).getByRole('link', { name: /^30 Operations/ })).toBeTruthy();
    expect(within(headcount).getByText('Not assigned')).toBeTruthy();
    expect(within(headcount).getByRole('link', { name: /^42 Grade one/ })).toBeTruthy();
    expect(screen.getByRole('status').textContent).toContain('As of');
    expect(sent.find((c) => c.url.includes('/api/hrm/hr-dashboard'))?.url).toContain('companyId=');
    expect(sent.find((c) => c.url.includes('/api/hrm/hr-dashboard'))?.url).toContain('days=60');
  });

  it('FR-HRM-RPT-04 joiners and leavers by month: two series, each a link with the month\'s filters, and the totals', async () => {
    dash();
    open();
    const movements = await screen.findByRole('region', { name: 'Joiners and leavers' });
    expect(within(movements).getByRole('link', { name: /^3 Joiners/ }).getAttribute('href')).toBe('/people/reports/movements?companyId=00000000-0000-7000-8000-000000000001&from=2026-10-01&to=2026-10-31&kind=joiner');
    expect(within(movements).getByRole('link', { name: /^1 Leavers/ }).getAttribute('href')).toContain('kind=exit');
    expect(within(movements).getAllByRole('img').length).toBeGreaterThanOrEqual(4);
    expect(within(movements).getByText('Oct 2026')).toBeTruthy();
  });

  it('FR-HRM-RPT-04 a count opens the list behind it with the same filters (drill links)', async () => {
    dash();
    open();
    const headcount = await screen.findByRole('region', { name: 'Headcount' });
    const total = within(headcount).getByRole('link', { name: /^42 Headcount/ });
    expect(total.getAttribute('href')).toBe('/people/reports/employee_master?companyId=00000000-0000-7000-8000-000000000001&asOf=2026-11-25');
    expect(within(headcount).getByRole('link', { name: /^30 Operations/ }).getAttribute('href')).toContain('unitId=00000000-0000-7000-8000-0000000000a1');
    const expiries = tile('Contract and probation ends');
    expect(within(expiries).getByRole('link', { name: /^7 Total/ }).getAttribute('href')).toContain('/people/reports/expiries?');
    expect(within(expiries).getByRole('link', { name: /^4 Contracts ending/ }).getAttribute('href')).toContain('kind=contract_end');
    // a group without a drill is a plain number, not a link
    expect(links(headcount).some((a) => /^12 /.test(a.getAttribute('aria-label') ?? ''))).toBe(false);
  });

  it('FR-HRM-RPT-01 attrition shows the rate with its formula and its parts, the rate through the decimal formatter', async () => {
    dash();
    open();
    const attrition = await screen.findByRole('region', { name: 'Attrition' });
    expect(within(attrition).getByText('15.38%')).toBeTruthy();
    expect(within(attrition).getByText('leavers / ((opening + closing) / 2)')).toBeTruthy();
    expect(within(attrition).getByRole('link', { name: /^6 Leavers in the period/ })).toBeTruthy();
    expect(within(attrition).getByRole('link', { name: /^36 Headcount at the start/ })).toBeTruthy();
    expect(within(attrition).getByRole('link', { name: /^42 Headcount at the end/ })).toBeTruthy();
    expect(within(attrition).getByText('39.0')).toBeTruthy();
  });

  it('FR-HRM-RPT-01 attrition without a headcount says the rate is not available', async () => {
    dash(json({ ...DASH, tiles: { ...DASH.tiles, attrition: { ...DASH.tiles.attrition, ratePercent: null, opening: 0, closing: 0, average: '0.0' } } }));
    open();
    const attrition = await screen.findByRole('region', { name: 'Attrition' });
    expect(within(attrition).getByText(/Not available: there is no headcount/)).toBeTruthy();
    expect(within(attrition).queryByText(/%/)).toBeNull();
  });

  it('FR-HRM-RPT-01 when the role may not read dates of birth the age chart is replaced by a message, never a partial chart', async () => {
    dash(json({ ...DASH, tiles: { ...DASH.tiles, demographics: { ...DASH.tiles.demographics, ageAvailable: false, ageBands: null, unknownAge: null } } }));
    open();
    const mix = await screen.findByRole('region', { name: 'Gender and age mix' });
    expect(within(mix).getByText(/Age is not available for your role/)).toBeTruthy();
    expect(within(mix).queryByRole('list', { name: 'People by age band' })).toBeNull();
    expect(within(mix).getByRole('list', { name: 'People by gender' })).toBeTruthy();
  });

  it('FR-HRM-RPT-01 the gender and age counts are the server\'s, with a link where the server names a list', async () => {
    dash();
    open();
    const mix = await screen.findByRole('region', { name: 'Gender and age mix' });
    expect(within(mix).getByRole('link', { name: /^25 Male/ }).getAttribute('href')).toContain('gender=male');
    expect(within(mix).getByText('Other')).toBeTruthy();
    expect(within(mix).getByRole('link', { name: /^20 30 to 39/ })).toBeTruthy();
    expect(within(mix).getByRole('link', { name: /^12 40 and over/ })).toBeTruthy();
    expect(within(mix).getByRole('link', { name: /^10 Up to 29/ })).toBeTruthy();
  });

  it('G33 the dashboard opens with leave types counted in half days, from the real answer', async () => {
    dash(json({ ...DASH, tiles: { ...DASH.tiles, leaveLiability: LEAVE } }));
    open();
    const leave = await screen.findByRole('region', { name: 'Leave liability' });
    for (const words of ['7 half days', '12.5 days', '40 hours']) expect(within(leave).getByText(words)).toBeTruthy();
  });

  it('FR-HRM-RPT-01 the leave tile is denied on its own when the caller may not read leave, and the other tiles still show', async () => {
    dash(json({ ...DASH, tiles: { ...DASH.tiles, leaveLiability: { available: false, reason: 'permission' } } }));
    open();
    const leave = await screen.findByRole('region', { name: 'Leave liability' });
    expect(within(leave).getByText('You may not see leave balances.')).toBeTruthy();
    expect(within(leave).queryByRole('switch')).toBeNull();
    expect(tile('Headcount')).toBeTruthy();
  });

  it('FR-HRM-RPT-01 R-571 the leave tile shows balances by type in units and leaves the value to the leave report, which works it out on request', async () => {
    dash();
    open();
    const leave = await screen.findByRole('region', { name: 'Leave liability' });
    expect(within(leave).getByText('412.5 days')).toBeTruthy();
    expect(within(leave).getByText('80 hours')).toBeTruthy();
    expect(within(leave).getByText('The value of unused leave is worked out when you ask for it, in the leave report.')).toBeTruthy();
    expect(within(leave).queryByText(/1,250,000/)).toBeNull();
    expect(within(leave).getByRole('link', { name: 'Open the leave report' }).getAttribute('href')).toBe('/time/leave-admin/reports');
  });

  it('R-3221 the leave tile names the leave year that runs, and both when companies or leave types begin theirs in different months', async () => {
    dash();
    const { unmount } = open();
    expect(within(await screen.findByRole('region', { name: 'Leave liability' })).getByText('Leave year 2026')).toBeTruthy();
    unmount();
    dash(json({ ...DASH, tiles: { ...DASH.tiles, leaveLiability: { ...DASH.tiles.leaveLiability, leaveYears: [2026, 2027] } } }));
    open();
    expect(within(await screen.findByRole('region', { name: 'Leave liability' })).getByText('Leave years 2026, 2027: the one running for each company and leave type')).toBeTruthy();
  });

  it('FR-UX-A11Y-09 every tile has a table alternative with the same numbers, reachable by keyboard', async () => {
    dash();
    open();
    await screen.findByRole('region', { name: 'Headcount' });
    for (const name of ['Headcount', 'Joiners and leavers', 'Gender and age mix', 'Attrition', 'Leave liability', 'Contract and probation ends']) {
      const el = tile(name);
      const toggle = within(el).getByRole('switch', { name: 'Show as table' });
      expect(within(el).queryAllByRole('table').length).toBe(name === 'Contract and probation ends' ? 1 : 0);
      toggle.focus();
      await userEvent.keyboard(' ');
      expect(within(el).getAllByRole('table').length).toBeGreaterThan(0);
    }
    const headcount = tile('Headcount');
    const byUnit = within(headcount).getByRole('table', { name: 'People by unit' });
    expect(within(byUnit).getByRole('link', { name: /^30 Operations/ })).toBeTruthy();
    expect(within(tile('Joiners and leavers')).getByRole('table', { name: 'Joiners and leavers by month' })).toBeTruthy();
    const next = within(tile('Contract and probation ends')).getByRole('table', { name: 'Next to end' });
    expect(within(next).getByText('E-7')).toBeTruthy();
    expect(within(next).getByText('Amna Khan')).toBeTruthy();
    expect(within(next).getByText('Contract end')).toBeTruthy();
  });

  it('FR-UX-A11Y-09 a bar is never told by colour alone: every bar has a name and its number printed, and the second series is named', async () => {
    dash();
    open();
    const movements = await screen.findByRole('region', { name: 'Joiners and leavers' });
    for (const img of within(movements).getAllByRole('img')) expect((img.getAttribute('aria-label') ?? '').length).toBeGreaterThan(0);
    expect(within(movements).getAllByText('Leavers').length).toBeGreaterThan(1);
  });

  it('FR-HRM-RPT-01 shows a loading state first and an error with a retry that asks again', async () => {
    let fail = true;
    dash(() => (fail ? json({ title: 'errors.generic', status: 500 }, 500) : json(DASH)));
    open();
    expect(screen.getByLabelText('Loading content')).toBeTruthy();
    expect(await screen.findByText('The HR dashboard could not be loaded.')).toBeTruthy();
    fail = false;
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByRole('region', { name: 'Headcount' })).toBeTruthy();
  });

  it('FR-HRM-RPT-01 says so when nobody is in scope', async () => {
    dash(json({ ...DASH, tiles: { ...DASH.tiles, headcount: { ...DASH.tiles.headcount, total: 0 }, movements: { months: [], joiners: 0, exits: 0 } } }));
    open();
    expect(await screen.findByText('Nobody to show')).toBeTruthy();
  });

  it('FR-HRM-RPT-04 a person without the permission is told so and nothing is asked; a 403 from the server is shown as denied', async () => {
    dash();
    showAt('/people/dashboard', <HrDashboardScreen />, shell([]));
    expect(screen.getByText('You may not see the HR dashboard.')).toBeTruthy();
    expect(sent.length).toBe(0);
    cleanup();
    dash(json({ title: 'errors.forbidden', status: 403 }, 403));
    open();
    expect(await screen.findByText('You may not see the HR dashboard.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Try again' })).toBeNull();
  });

  it('FR-HRM-RPT-04 a wrong period is shown in the server\'s words (a field error key)', async () => {
    dash(json({ title: 'errors.validation', status: 400, errors: { to: ['errors.hrm.report.range_order'] } }, 400));
    open();
    expect(await screen.findByText('The end date is before the start date.')).toBeTruthy();
  });

  it('FR-HRM-RPT-04 changing the unit or the expiry window asks the server again with that filter', async () => {
    dash();
    open();
    await screen.findByRole('region', { name: 'Headcount' });
    await userEvent.click(screen.getByRole('button', { name: /Unit/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Operations/ }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/hr-dashboard') && c.url.includes('unitId='))).toBe(true));
    const days = screen.getByRole('textbox', { name: /Expiry window/ });
    await userEvent.clear(days);
    await userEvent.type(days, '90');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/hr-dashboard') && c.url.includes('days=90'))).toBe(true));
  });

  it('FR-HRM-RPT-04 refreshes on demand and not by itself', async () => {
    dash();
    open();
    await screen.findByRole('region', { name: 'Headcount' });
    const calls = () => sent.filter((c) => c.url.includes('/api/hrm/hr-dashboard')).length;
    expect(calls()).toBe(1);
    await userEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    await vi.waitFor(() => expect(calls()).toBe(2));
  });

  it('FR-UX-A11Y-09 the dashboard reads in Urdu with its own texts (right to left through logical properties)', async () => {
    dash();
    open('ur');
    expect((await screen.findAllByRole('region', { name: ur['hrDash.headcount.title'] })).length).toBe(1);
    expect(screen.getByRole('heading', { name: ur['hrDash.title'] })).toBeTruthy();
    expect(screen.queryByText(en['hrDash.headcount.title'])).toBeNull();
    expect(screen.getAllByRole('switch', { name: ur['hrDash.tableView'] }).length).toBe(6);
  });

  it('FR-UX-A11Y-09 the Urdu catalogue has every key of the English one', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
  });
});
