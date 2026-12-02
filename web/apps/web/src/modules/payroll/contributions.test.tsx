// The contribution and gratuity screens (slice S1.37b Build items 7, 9 and 10; FR-HRM-PAY-20, FR-HRM-PAY-26, FR-HRM-CMP-07, GHR-06): the run summary per scheme and province with exact money,
// hidden and partial amounts, who may be missing a registration with the reasons, the gratuity figure with its steps, a missing rule shown as such (never zero), amounts hidden without the
// salary class, the preview of a draft version, the denied states and the texts in both languages. Every scheme, policy and number is FICTIONAL test data (AS-4).
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/pay.en.json';
import ur from '@erp/i18n/messages/pay.ur.json';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import ContributionsScreen from './contributions';
import GratuityPanel from './gratuity-panel';

const RUNS = { items: [{ id: 'r1', runNo: 'PR-TEST-001', status: 'calculated', currencyCode: 'PKR' }, { id: 'r0', runNo: 'PR-TEST-000', status: 'created', currencyCode: 'PKR' }] };
const SUMMARY = (o: Record<string, unknown> = {}) => ({
  runId: 'r1', runNo: 'PR-TEST-001', companyId: COMPANY, status: 'calculated', currencyCode: 'PKR', total: 1, page: 1, pageSize: 100,
  schemes: [
    { scheme: 'test_pessi', purpose: 'statutory', employees: 1, complete: true, employee: null, employer: 2800.5, regions: [{ region: 'TB', employees: 1, employee: null, employer: 2800.5 }] },
    { scheme: 'test_pf', purpose: 'provident_fund', employees: 1, complete: true, employee: 4000, employer: 4000, regions: [{ region: null, employees: 1, employee: 4000, employer: 4000 }] },
  ],
  items: [{ employmentId: 'e1', employeeNo: 'E-1', scheme: 'test_pessi', purpose: 'statutory', region: 'TB', base: 40007.15, employeeRate: null, employerRate: 0.07, employee: null, employer: 2800.5 }],
  ...o,
});
const FIGURE = (o: Record<string, unknown> = {}) => ({
  employmentId: 'e1', employeeNo: 'E-1', asOf: '2026-12-01', serviceStart: '2022-06-15', serviceEnd: '2026-12-01', separationKind: null, status: 'calculated', reasonKey: null,
  policyCode: 'test_gratuity', policyVersionId: 'v1', preview: false, serviceYears: 4, serviceMonths: 5, serviceDays: 17, countedYears: 4, currencyCode: 'PKR', amountsShown: true,
  amount: 240000.25, wage: 60000, steps: ['policy test_gratuity (version v1) on 2026-12-01', 'amount per counted year $wage = 60000; x 4 counted years = 240000'], ...o,
});

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const company = { id: COMPANY, code: 'C1', name: { en: 'First company' } };

const page = (permissions: string[], handler: (url: string) => Response | undefined) => {
  serve((_method, url) => handler(url) ?? json({}));
  show(<Routes><Route path="/payroll/contributions" element={<ContributionsScreen />} /></Routes>, { ...shell(permissions), activeCompany: company }, '/payroll/contributions');
};

describe('FR_HRM_PAY_20 contributions', () => {
  it('FR_HRM_PAY_20 asks for a calculated run, then shows totals per scheme and province and the shares per employee with exact money', async () => {
    page(['hrm.pay.results.read'], (url) => (url.startsWith('/api/hrm/pay-runs') ? json(RUNS) : url.startsWith('/api/hrm/pay/contributions?') ? json(SUMMARY()) : undefined));
    await screen.findByRole('heading', { name: 'Contributions' });
    expect(await screen.findByText('Choose a calculated run to see its contributions.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Pay run/ }));
    expect(screen.queryByRole('option', { name: 'PR-TEST-000' })).toBeNull(); // not calculated yet
    await userEvent.click(await screen.findByRole('option', { name: 'PR-TEST-001' }));
    const totals = await screen.findByRole('table', { name: 'Totals per scheme' });
    expect(within(totals).getByText('test_pessi')).toBeTruthy();
    expect(within(totals).getByText('Provident fund')).toBeTruthy();
    expect(within(totals).getAllByText(/2,800\.50/).length).toBe(2); // the scheme and its province TB
    expect(within(totals).getByText('TB')).toBeTruthy();
    const people = screen.getByRole('table', { name: 'Shares per employee' });
    expect(within(people).getByText(/40,007\.15/)).toBeTruthy();
    expect(within(people).getByText('0.07')).toBeTruthy();
    expect(sent.some((c) => c.url.startsWith('/api/hrm/pay/contributions?run=r1'))).toBe(true);
    expect(screen.queryByText(/Amounts are not shown/)).toBeNull();
  });

  it('GHR_06 says when amounts are hidden or only partly shown, never showing a zero', async () => {
    const hidden = SUMMARY({ schemes: [{ scheme: 'test_pf', purpose: 'provident_fund', employees: 1, complete: false, regions: [{ region: null, employees: 1 }] }], items: [{ employmentId: 'e1', employeeNo: 'E-1', scheme: 'test_pf', purpose: 'provident_fund', region: null }] });
    page(['hrm.pay.results.read'], (url) => (url.startsWith('/api/hrm/pay-runs') ? json(RUNS) : url.startsWith('/api/hrm/pay/contributions?') ? json(hidden) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: /Pay run/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'PR-TEST-001' }));
    expect(await screen.findByText(/Amounts are not shown: they need access to salary information/)).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'Shares per employee' })).queryByText(/0\.00/)).toBeNull();
    cleanup();
    const partial = SUMMARY({ schemes: [{ ...SUMMARY().schemes[1], complete: false }] });
    page(['hrm.pay.results.read'], (url) => (url.startsWith('/api/hrm/pay-runs') ? json(RUNS) : url.startsWith('/api/hrm/pay/contributions?') ? json(partial) : undefined));
    await userEvent.click(await screen.findByRole('button', { name: /Pay run/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'PR-TEST-001' }));
    expect(await screen.findByText(/Some amounts are hidden/)).toBeTruthy();
  });

  it('FR_HRM_PAY_20 lists who may be missing a registration with the reasons and a link to the person', async () => {
    const missing = { companyId: COMPANY, asOf: '2026-12-01', schemes: ['test_eobi'], total: 2, items: [
      { employmentId: 'e2', employeeNo: 'E-2', scheme: 'test_eobi', reasons: ['eligibility_rule', 'pay_structure'] },
      { employmentId: 'e3', employeeNo: 'E-3', scheme: 'test_eobi', reasons: ['structure_missing'] },
    ] };
    page(['hrm.employment_statutory_registrations.read'], (url) => (url.startsWith('/api/hrm/pay/contributions/missing?companyId=') ? json(missing) : undefined));
    const table = await screen.findByRole('table', { name: 'Who may be missing' });
    expect(within(table).getByRole('link', { name: 'Open E-2' }).getAttribute('href')).toBe('/people/employees/e2');
    expect(within(table).getByText("The scheme's rule suggests it; The pay structure carries the scheme's component")).toBeTruthy();
    expect(within(table).getByText(/Registered, but the pay structure carries none/)).toBeTruthy();
    expect(screen.getByText(/People of First company who may need a registration on 1 December 2026/)).toBeTruthy();
    expect(screen.queryByRole('tab', { name: 'Run summary' })).toBeNull(); // no right to results
  });

  it('GHR_08 previews a scheme draft and a later table version on a calculated run and shows old and new amounts', async () => {
    page(['hrm.pay.results.read', 'hrm.policies.read'], (url) => {
      if (url.startsWith('/api/hrm/pay-runs')) return json(RUNS);
      if (url.startsWith('/api/hrm/policies?companyId=')) return json({ items: [{ id: 'p1', companyId: COMPANY, code: 'test_pf', nameI18n: { en: 'TEST' }, policyType: 'contribution_scheme', source: 'tenant', isActive: true, rowVersion: 1 }], next: null });
      if (url.startsWith('/api/hrm/policies/p1/detail')) return json({ id: 'p1', companyId: COMPANY, policyType: 'contribution_scheme', code: 'test_pf', name: { en: 'TEST' }, source: 'tenant', versions: [{ id: 'v2', version: 2, status: 'draft', parameters: {}, isOverridden: false }] });
      if (url.startsWith('/api/hrm/statutory-tables')) return json({ items: [{ id: 't9', code: 'test.pf_rate', validFrom: '2099-01-01', validTo: null }, { id: 't1', code: 'test.old_rate', validFrom: '2020-01-01', validTo: null }] });
      if (url === '/api/hrm/pay/contributions/preview') {
        return json({ runId: 'r1', runNo: 'PR-TEST-001', currencyCode: 'PKR', versions: [], truncated: false, totals: [{ component: 'TEST_PF_EE', old: 4000, new: 4800, difference: 800 }],
          employees: [{ employmentId: 'e1', employeeNo: 'E-1', changed: true, lines: [{ component: 'TEST_PF_EE', old: 4000, new: 4800, difference: 800 }], oldProblem: null, newProblem: null }] });
      }
      return undefined;
    });
    await userEvent.click(await screen.findByRole('tab', { name: 'Preview new versions' }));
    expect(await screen.findByText('Choose a run and at least one version.')).toBeTruthy();
    expect(screen.queryByText(/test\.old_rate/)).toBeNull(); // a version already in force is not a new version
    await userEvent.click(screen.getAllByRole('button', { name: /Pay run/ })[0]!);
    await userEvent.click(await screen.findByRole('option', { name: 'PR-TEST-001' }));
    await userEvent.click(screen.getByRole('checkbox', { name: 'Scheme draft test_pf v2' }));
    await userEvent.click(screen.getByRole('checkbox', { name: 'Table version test.pf_rate (2099-01-01)' }));
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const totals = await screen.findByRole('table', { name: 'Change per component' });
    expect(within(totals).getByText(/4,800\.00/)).toBeTruthy();
    expect(within(totals).getByText(/800\.00/, { selector: 'td:last-child' })).toBeTruthy();
    expect(sent.find((c) => c.url === '/api/hrm/pay/contributions/preview')?.body).toEqual({ runId: 'r1', versionIds: ['v2', 't9'] });
  });

  it('FR_HRM_PAY_20 shows the empty and denied states', async () => {
    page(['hrm.employment_statutory_registrations.read'], (url) => (url.startsWith('/api/hrm/pay/contributions/missing') ? json({ companyId: COMPANY, asOf: '2026-12-01', schemes: [], total: 0, items: [] }) : undefined));
    expect(await screen.findByText('Nobody seems to be missing a registration.')).toBeTruthy();
    cleanup();
    page([], () => undefined);
    expect(await screen.findByText('You do not have access to contributions.')).toBeTruthy();
  });
});

describe('FR_HRM_PAY_26 gratuity', () => {
  const panel = (permissions: string[], handler: (url: string) => Response | undefined) => {
    serve((_method, url) => handler(url) ?? json({}));
    show(<GratuityPanel employmentId="e1" companyId={COMPANY} />, shell(permissions));
  };

  it('FR_HRM_PAY_26 shows the figure, the service, the counted years and the steps with exact money', async () => {
    panel(['hrm.pay.gratuity.read'], (url) => (url.startsWith('/api/hrm/employments/e1/gratuity') ? json(FIGURE()) : undefined));
    const facts = await screen.findByLabelText('Gratuity earned', { selector: 'dl' });
    expect(within(facts).getByText(/240,000\.25/)).toBeTruthy();
    expect(within(facts).getByText(/60,000\.00/)).toBeTruthy();
    expect(within(facts).getByText('Worked out')).toBeTruthy();
    expect(within(facts).getByText('4 years 5 months 17 days')).toBeTruthy();
    expect(within(facts).getByText('test_gratuity')).toBeTruthy();
    expect(screen.getByText(/x 4 counted years = 240000/)).toBeTruthy();
    expect(sent[0]?.url).toBe('/api/hrm/employments/e1/gratuity'); // the company's today is the server's choice
  });

  it('FR_XM_29 a missing rule is shown as not configured, never as zero', async () => {
    panel(['hrm.pay.gratuity.read'], (url) => (url.startsWith('/api/hrm/employments/e1/gratuity')
      ? json(FIGURE({ status: 'rule_missing', reasonKey: 'errors.hrm.pay.gratuity.no_rule', policyCode: null, policyVersionId: null, amount: undefined, wage: undefined, countedYears: null, serviceYears: null, steps: ['errors.hrm.pay.gratuity.no_rule: no gratuity policy applies'] }))
      : undefined));
    expect(await screen.findByText(/No gratuity policy applies to this person on this date\. Settlements and accruals stay blocked/)).toBeTruthy();
    expect(screen.getByText('Rule not configured')).toBeTruthy();
    expect(screen.queryByText(/0\.00/)).toBeNull();
  });

  it('GHR_06 without the salary class the amount, the wage and the steps are not shown', async () => {
    panel(['hrm.pay.gratuity.read'], (url) => (url.startsWith('/api/hrm/employments/e1/gratuity') ? json(FIGURE({ amountsShown: false, amount: undefined, wage: undefined, steps: undefined })) : undefined));
    expect(await screen.findByText(/The amount and the wage are not shown/)).toBeTruthy();
    expect(screen.queryByText(/240,000/)).toBeNull();
    expect(screen.queryByText('How it was worked out')).toBeNull();
  });

  it('GHR_08 previews a draft version of a gratuity policy of the company', async () => {
    panel(['hrm.pay.gratuity.read', 'hrm.policies.read'], (url) => {
      if (url.startsWith('/api/hrm/policies?companyId=')) return json({ items: [{ id: 'p1', companyId: COMPANY, code: 'test_gratuity', nameI18n: { en: 'TEST' }, policyType: 'gratuity', source: 'tenant', isActive: true, rowVersion: 1 }], next: null });
      if (url.startsWith('/api/hrm/policies/p1/detail')) return json({ id: 'p1', companyId: COMPANY, policyType: 'gratuity', code: 'test_gratuity', name: { en: 'TEST' }, source: 'tenant', versions: [{ id: 'v2', version: 2, status: 'draft', parameters: {}, isOverridden: false }, { id: 'v1', version: 1, status: 'active', parameters: {}, isOverridden: false }] });
      if (url.includes('policyVersionId=v2')) return json(FIGURE({ preview: true, policyVersionId: 'v2', amount: 300000 }));
      if (url.startsWith('/api/hrm/employments/e1/gratuity')) return json(FIGURE());
      return undefined;
    });
    await userEvent.click(await screen.findByRole('button', { name: /Preview a draft policy version/ }));
    expect(screen.queryByRole('option', { name: 'test_gratuity v1' })).toBeNull(); // only drafts
    await userEvent.click(await screen.findByRole('option', { name: 'test_gratuity v2' }));
    expect(await screen.findByText(/Preview of policy version test_gratuity: nothing is saved/)).toBeTruthy();
    expect(screen.getByText(/300,000\.00/)).toBeTruthy();
  });

  it('every contribution and gratuity text has an Urdu text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.keys(en).filter((k) => k.startsWith('pay.contrib.') || k.startsWith('pay.gratuity.')).length).toBeGreaterThan(60);
  });
});
