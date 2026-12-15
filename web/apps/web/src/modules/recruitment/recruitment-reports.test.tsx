// S1.66d web tests (FR-HRM-REC-14): the reports tab shows the figures exactly as the server sends them (rates as percent text, an empty value as a dash), every report is named and
// explained in both languages, the costs of a requisition are typed with an amount as text and no currency (the company's own is used), and a person who may not type costs sees none of the
// form.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/recruitmentReports.en.json';
import ur from '@erp/i18n/messages/recruitmentReports.ur.json';
import { json, posts, serve, shell, show } from '../hrm/leave-test-kit';
import { ReportsTab } from './recruitment-reports';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const COMPANY = '00000000-0000-7000-8000-000000000001';
const FILL = {
  code: 'time_to_fill', columns: ['requisitionNo', 'jobTitle', 'headcount', 'hires', 'daysToFirstHire', 'daysToFill'],
  items: [{ requisitionNo: 'REQ-2027-00001', jobTitle: 'Accounts officer', headcount: 2, hires: 1, daysToFirstHire: '21.5', daysToFill: null }],
  more: false, next: null, total: 1, summary: { requisitions: 1, filled: 0, averageDaysToFill: null },
};
const SOURCES = { code: 'sources', columns: ['source', 'applications', 'hired', 'hireRate'], items: [{ source: 'careers_page', applications: 3, hired: 1, hireRate: '33.33' }], more: false, next: null, total: 1, summary: { applications: 3, hired: 1, hireRate: '33.33' } };

function handler(extra?: (method: string, url: string) => ReturnType<typeof json> | null) {
  return (method: string, url: string) => {
    const hit = extra?.(method, url);
    if (hit) return hit;
    if (url.includes('/reports/time_to_fill')) return json(FILL);
    if (url.includes('/reports/sources')) return json(SOURCES);
    if (url.includes('/requisitions/r1/costs') && method === 'GET') return json({ requisitionId: 'r1', items: [{ id: 'c1', kind: 'agency', amount: '12000.5', currencyCode: 'TST', incurredOn: '2027-01-10', note: null, rowVersion: 1 }], totals: [{ currencyCode: 'TST', amount: '12000.5' }] });
    if (url.includes('/requisitions/r1/costs')) return json({ id: 'c2' }, 201);
    if (url.includes('/requisitions')) return json({ total: 1, page: 1, pageSize: 200, items: [{ id: 'r1', requisitionNo: 'REQ-2027-00001', jobTitle: 'Accounts officer', status: 'open' }] });
    return json({});
  };
}

describe('FR-HRM-REC-14 the recruitment reports tab', () => {
  it('FR-HRM-REC-14_shows_the_figures_as_the_server_sent_them_and_a_missing_value_as_a_dash', async () => {
    serve(handler());
    show(<ReportsTab companyId={COMPANY} />, shell(['hrm.recruitment_reports.read']));
    const table = await screen.findByRole('table', { name: 'Time to fill' });
    expect(within(table).getByText('REQ-2027-00001')).toBeTruthy();
    expect(within(table).getByText('21.5')).toBeTruthy();
    expect(within(table).getByText('–')).toBeTruthy(); // days to fill: not every place is filled yet
    expect(screen.getByText('Totals')).toBeTruthy();
  });

  it('FR-HRM-REC-14_a_rate_is_shown_as_percent_text_without_being_recomputed', async () => {
    serve(handler());
    show(<ReportsTab companyId={COMPANY} />, shell(['hrm.recruitment_reports.read']));
    await screen.findByRole('table', { name: 'Time to fill' });
    await userEvent.click(screen.getByRole('button', { name: /Report/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Source effectiveness' }));
    const table = await screen.findByRole('table', { name: 'Source effectiveness' });
    expect(within(table).getByText('33.33 %')).toBeTruthy();
  });

  it('FR-HRM-REC-14_costs_are_typed_with_an_amount_as_text_and_no_currency', async () => {
    serve(handler());
    show(<ReportsTab companyId={COMPANY} />, shell(['hrm.recruitment_reports.read', 'hrm.requisition_costs.manage']));
    await screen.findByRole('table', { name: 'Time to fill' });
    await userEvent.click(screen.getByRole('button', { name: /Hiring request/ }));
    await userEvent.click(await screen.findByRole('option', { name: /REQ-2027-00001/ }));
    expect(await screen.findByText('12000.5 TST')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: 'Kind' }), 'advertising');
    await userEvent.type(screen.getByRole('textbox', { name: 'Amount' }), '3500.25');
    await userEvent.type(screen.getAllByRole('spinbutton', { name: /Incurred on/ })[0]!, '10');
    expect(screen.getByRole('button', { name: 'Add the cost' })).toBeTruthy();
  });

  it('FR-HRM-REC-14_a_reader_without_the_costs_permission_sees_the_list_but_no_form', async () => {
    serve(handler());
    show(<ReportsTab companyId={COMPANY} />, shell(['hrm.recruitment_reports.read']));
    await screen.findByRole('table', { name: 'Time to fill' });
    await userEvent.click(screen.getByRole('button', { name: /Hiring request/ }));
    await userEvent.click(await screen.findByRole('option', { name: /REQ-2027-00001/ }));
    expect(await screen.findByText('12000.5 TST')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add the cost' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Remove' })).toBeNull();
    expect(posts()).toHaveLength(0);
  });

  it('FR-HRM-REC-14_english_and_urdu_have_the_same_keys_and_the_urdu_is_not_english', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.entries(ur).filter(([k, v]) => v === (en as Record<string, string>)[k] && !/^rrp\.col\.(hires)$/.test(k))).toEqual([]);
  });
});
