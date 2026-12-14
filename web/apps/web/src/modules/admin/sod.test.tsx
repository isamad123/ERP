// The segregation-of-duties screen (slice S1.63c; FR-KRN-IAM-15, FR-ADM-ROL-08): rules in force and the suggestions (inactive until added); adding a suggestion
// states its effect first and answers "waiting for a second administrator"; the report lists who holds both sides with the roles and offers an acknowledgement
// with a note; the findings show refusals; a reader sees no button that changes anything.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { SodConflict, SodFinding, SodRule, SodSuggestion } from '../../api/sod';
import SodScreen from './sod';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(permissions: string[], features: string[] = ['iam.sod']): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features, flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts(features, grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const rule: SodRule = {
  id: 'r1', code: 'hrm.pay_run_create_approve', name: { en: 'Run payroll and approve it', ur: 'پے رول' }, description: null, severity: 'block', scope: 'user', left: 'hrm.pay.run',
  right: 'hrm.pay.run.approve', source: 'suggested', module: 'hrm', validFrom: '2026-12-01', validTo: null, reason: 'audit', active: true, rowVersion: 1, updatedAt: '2026-12-01T05:00:00Z', updatedByName: 'Admin',
};
const suggestion = (extra: Partial<SodSuggestion> = {}): SodSuggestion => ({
  code: 'hrm.salary_hold_create_release', module: 'hrm', name: { en: 'Hold salaries and approve their release' }, description: { en: 'Nobody does both.' }, severity: 'block',
  scope: 'user', left: 'hrm.pay.hold.manage', right: 'hrm.pay.hold.approve', activeRuleId: null, ...extra,
});
const conflict: SodConflict = {
  userId: 'u1', displayName: 'Sana Riaz', username: 'sana', userStatus: 'active', ruleId: 'r1', ruleCode: rule.code, ruleName: rule.name, severity: 'block', left: 'hrm.pay.run',
  leftRole: 'payroll_officer', leftVia: 'user', right: 'hrm.pay.run.approve', rightRole: 'payroll_approver', rightVia: 'group:finance', companyId: null, acknowledgedAt: null, acknowledgedNote: null,
};
const finding: SodFinding = {
  id: 'f1', at: '2026-12-10T06:00:00Z', ruleId: 'r1', ruleCode: rule.code, ruleName: rule.name, userId: 'u2', userName: 'Kamran', kind: 'assignment', outcome: 'refused',
  left: 'hrm.pay.run', right: 'hrm.pay.run.approve', companyId: null, action: 'iam.role.assign', objectType: 'iam.users', objectId: 'u2', note: null, by: 'u-me', byName: 'Me',
};

interface Sent { method: string; path: string; body: Record<string, unknown> | null }
const sent: Sent[] = [];

function serve() {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    const method = init?.method ?? 'GET';
    sent.push({ method, path, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });
    if (method === 'GET' && path === '/api/iam/sod/rules') return json({ items: [rule] });
    if (method === 'GET' && path === '/api/iam/sod/suggestions') return json({ items: [suggestion({ code: rule.code, name: rule.name, activeRuleId: 'r1' }), suggestion()] });
    if (method === 'GET' && path === '/api/iam/sod/conflicts') return json({ items: [conflict] });
    if (method === 'GET' && path === '/api/iam/sod/findings') return json({ items: [finding] });
    if (method === 'GET' && path === '/api/iam/sod/impact') return json({ roles: [{ id: 'ro1', code: 'payroll_manager', name: { en: 'Payroll Manager' }, baseline: true }], people: 4 });
    if (method === 'POST' || method === 'PUT') return json({ outcome: 'pending', id: null, requestId: 'm1' }, 202);
    return json({ status: 404, title: 'errors.data.not_found' }, 404);
  }));
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(permissions: string[], features?: string[]) {
  return render(
    <MemoryRouter initialEntries={['/admin/sod']}><I18nRoot locale="en"><ToastProvider><QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <ShellValueProvider value={shell(permissions, features)}><SodScreen /></ShellValueProvider>
    </QueryClientProvider></ToastProvider></I18nRoot></MemoryRouter>,
  );
}

describe('the segregation-of-duties screen', () => {
  it('FR_KRN_IAM_15_lists_the_rules_in_force_and_offers_only_suggestions_not_yet_added', async () => {
    serve();
    show(['iam.sod.read', 'iam.sod.manage']);
    const rules = within(await screen.findByRole('table', { name: 'Rules in force' }));
    expect(rules.getByText('Run payroll and approve it')).toBeTruthy();
    expect(rules.getByText('Refuse')).toBeTruthy();
    expect(rules.getByRole('button', { name: 'End the rule Run payroll and approve it' })).toBeTruthy();
    const suggestions = within(await screen.findByRole('table', { name: 'Suggestions' }));
    expect(suggestions.getByText('Added')).toBeTruthy();
    expect(suggestions.getAllByRole('button')).toHaveLength(1);
    expect(suggestions.getByRole('button', { name: 'Add the rule Hold salaries and approve their release' })).toBeTruthy();
  });

  it('FR_KRN_IAM_15_adding_a_suggestion_states_its_effect_and_waits_for_a_second_administrator', async () => {
    serve();
    const user = userEvent.setup();
    show(['iam.sod.read', 'iam.sod.manage']);
    await user.click(await screen.findByRole('button', { name: 'Add the rule Hold salaries and approve their release' }));
    const dialog = within(await screen.findByRole('alertdialog'));
    expect(dialog.getByText(/is refused with this rule's name/)).toBeTruthy();
    // Review S1.63c M1: the dialog says which roles hold both sides on their own and how many people hold both today.
    expect(await dialog.findByText(/Roles that alone hold both sides: Payroll Manager\./)).toBeTruthy();
    expect(dialog.getByText(/People who hold both sides today: 4\./)).toBeTruthy();
    expect(sent.find((s) => s.path === '/api/iam/sod/impact')).toBeTruthy();
    await user.type(dialog.getByRole('textbox', { name: /Reason/ }), 'internal audit');
    await user.click(dialog.getByRole('button', { name: 'Add' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toBeTruthy());
    expect(sent.find((s) => s.method === 'POST')).toEqual({ method: 'POST', path: '/api/iam/sod/rules', body: { suggestionCode: 'hrm.salary_hold_create_release', severity: 'block', reason: 'internal audit' } });
    expect(await screen.findByText(/waiting for a second administrator/)).toBeTruthy();
  });

  it('FR_ADM_ROL_08_the_report_shows_who_holds_both_sides_and_an_acknowledgement_sends_the_note', async () => {
    serve();
    const user = userEvent.setup();
    show(['iam.sod.read', 'iam.sod.manage']);
    await user.click(await screen.findByRole('tab', { name: 'Who holds both sides' }));
    const report = within(await screen.findByRole('table', { name: 'Who holds both sides' }));
    expect(report.getByText('Sana Riaz')).toBeTruthy();
    expect(report.getByText('payroll_approver (group:finance)')).toBeTruthy();
    await user.click(report.getByRole('button', { name: 'Acknowledge the conflict of Sana Riaz' }));
    const dialog = within(await screen.findByRole('alertdialog'));
    await user.type(dialog.getByRole('textbox', { name: /Reason/ }), 'two-person branch');
    await user.click(dialog.getByRole('button', { name: 'Acknowledge' }));
    await waitFor(() => expect(sent.find((s) => s.method === 'POST')).toBeTruthy());
    expect(sent.find((s) => s.method === 'POST')?.body).toEqual({ ruleId: 'r1', userId: 'u1', note: 'two-person branch' });
  });

  it('FR_KRN_IAM_15_the_findings_show_refusals_and_a_reader_changes_nothing', async () => {
    serve();
    const user = userEvent.setup();
    show(['iam.sod.read']);
    expect(within(await screen.findByRole('table', { name: 'Rules in force' })).queryAllByRole('button')).toHaveLength(0);
    expect(screen.queryByRole('button', { name: 'Write a rule' })).toBeNull();
    await user.click(screen.getByRole('tab', { name: 'Findings' }));
    const findings = within(await screen.findByRole('table', { name: 'Findings' }));
    expect(findings.getByText('Kamran')).toBeTruthy();
    expect(findings.getByText('Refused')).toBeTruthy();
    expect(findings.getByText('Giving access')).toBeTruthy();
  });

  it('FR_KRN_IAM_15_without_the_add_on_the_rules_in_force_can_be_read_and_ended_but_nothing_added', async () => {
    // Review S1.63c M2 (R-849): rules in force keep applying without the licence, so the screen still shows them and offers ending, nothing else.
    serve();
    show(['iam.sod.read', 'iam.sod.manage'], []);
    expect(await screen.findByText(/no longer includes segregation of duties/)).toBeTruthy();
    const rules = within(await screen.findByRole('table', { name: 'Rules in force' }));
    expect(rules.getByRole('button', { name: 'End the rule Run payroll and approve it' })).toBeTruthy();
    expect(rules.getAllByRole('button')).toHaveLength(1);
    expect(screen.queryByRole('button', { name: 'Write a rule' })).toBeNull();
    expect(screen.queryByRole('table', { name: 'Suggestions' })).toBeNull();
    expect(sent.find((s) => s.path === '/api/iam/sod/suggestions')).toBeUndefined();
  });
});
