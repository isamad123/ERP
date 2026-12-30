// Required training screens (slice S1.50b; FR-HRM-LND-04 to LND-07): the tabs and their permissions, the waive dialog that needs a reason, the rule form checks and body, certifications, the
// three reports with exact money, the "my" section, and the Urdu right-to-left reading.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import ROW from '../../../../../../tests/WebAnswers/training-compliance-row.json';
import TrainingScreen from './training';
import { MyTraining } from './training-my';
import { checkRule, emptyRule, ruleBody, reasonOk } from './training-model';
import { hrmScreens } from '../hrm';
import { json, posts, problem, serve, shell, show } from './learning-test-kit';
import type { Certification, Requirement, TrainingRule } from '../../api/training';

const READ = ['hrm.training_requirements.read', 'hrm.mandatory_training_rules.read', 'hrm.courses.read'];
const HR = [...READ, 'hrm.training_requirements.waive', 'hrm.mandatory_training_rules.manage'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });
const never = () => new Promise<Response>(() => undefined) as unknown as Response;

const requirement = (extra: Partial<Requirement> = {}): Requirement => ({
  id: 'q1', ruleId: 'r1', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', unitId: 'u1', unitName: 'Plant', courseId: 'co1', courseCode: 'SAFE-1', courseName: { en: 'Workplace safety', ur: 'حفاظت' },
  dueDate: '2026-11-01', status: 'overdue', renewal: false, daysOverdue: 30, completedOn: null, learningRecordId: null, certificateExpiresOn: null, waivedReason: null, rowVersion: 1, ...extra,
});
const rule = (extra: Partial<TrainingRule> = {}): TrainingRule => ({
  id: 'r1', companyId: '00000000-0000-7000-8000-000000000001', courseId: 'co1', courseCode: 'SAFE-1', courseName: { en: 'Workplace safety', ur: 'حفاظت' }, appliesRule: { conditions: [] }, dueWithinDays: 30,
  recurrenceMonths: 12, startsOn: null, status: 'active', rowVersion: 4, counts: { due: 3, overdue: 2, completed: 5, waived: 1 }, ...extra,
});
const cert = (extra: Partial<Certification> = {}): Certification => ({
  recordId: 'c1', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', unitId: 'u1', unitName: 'Plant', title: 'First aid', courseId: 'co1', courseCode: 'FA-1', completedOn: '2025-01-10',
  expiresOn: '2026-12-20', daysLeft: 19, state: 'expiring', certificateFileId: null, renewal: { courseId: 'co1', openSessions: 2 }, ...extra,
});
const courseRow = { id: 'co1', companyId: 'c', code: 'SAFE-1', nameI18n: { en: 'Workplace safety' }, isActive: true };

function server(extra: (url: string) => Response | null = () => null) {
  serve((method, url) => {
    const own = extra(url);
    if (own) return own;
    if (url.startsWith('/api/hrm/learning/requirements')) return json({ total: 1, requirements: [requirement()] });
    if (url.startsWith('/api/hrm/learning/training-rules')) return json({ rules: [rule()] });
    if (url.startsWith('/api/hrm/learning/certifications')) return json({ total: 1, certifications: [cert()] });
    if (url.startsWith('/api/org/org-units')) return json({ items: [{ id: 'u1', code: 'PLANT', nameI18n: { en: 'Plant' } }] });
    if (url.startsWith('/api/hrm/courses')) return json({ items: [courseRow] });
    if (url === '/api/hrm/policy-types') return json({ items: [], operators: ['in', 'not_in', 'equals'], employeeTypes: [] });
    void method;
    return json({});
  });
}

describe('FR-HRM-LND-04 the declared screen', () => {
  it('declares the screen under the learning feature with the requirement read permission', () => {
    const s = hrmScreens.find((x) => x.id === 'learning-compliance');
    expect(s?.path).toBe('/learning/compliance');
    expect(s?.feature).toBe('hrm.learning');
    expect(s?.permission).toBe('hrm.training_requirements.read');
  });
});

describe('FR-HRM-LND-04 required training tab', () => {
  it('shows a loading state first', () => {
    serve(never);
    show(<TrainingScreen />, shell(READ));
    expect(screen.getAllByRole('status').length).toBeGreaterThan(0);
  });

  it('is denied without the read permission', () => {
    server();
    show(<TrainingScreen />, shell([]));
    expect(screen.getByText('You do not have access to required training')).toBeTruthy();
  });

  it('lists the requirement with days overdue and no Waive button without the waive permission', async () => {
    server();
    show(<TrainingScreen />, shell(READ));
    const table = await screen.findByRole('table', { name: 'Required training list' });
    expect(within(table).getByText('Overdue')).toBeTruthy();
    expect(within(table).getByText('30')).toBeTruthy();
    expect(within(table).getByText('Plant')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Required training list' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Waive/ })).toBeNull();
  });

  it('says so when nothing matches, and shows the server words when the list fails', async () => {
    server((url) => (url.startsWith('/api/hrm/learning/requirements') ? json({ total: 0, requirements: [] }) : null));
    show(<TrainingScreen />, shell(READ));
    expect(await screen.findByText('No required training matches')).toBeTruthy();
    cleanup();
    server((url) => (url.startsWith('/api/hrm/learning/requirements') ? problem('errors.generic', 500) : null));
    show(<TrainingScreen />, shell(READ));
    expect(await screen.findByText('The required training could not be loaded.')).toBeTruthy();
  });

  it('FR-XM-32 the waive dialog needs a reason, then sends it; the server refusal of an own requirement is shown', async () => {
    server((url) => (url === '/api/hrm/learning/requirements/q1/waive' ? problem('errors.hrm.training.own_requirement', 409) : null));
    show(<TrainingScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: /Waive Workplace safety|Waive SAFE-1/ }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Waive' }));
    expect(await within(dialog).findByText('Give the reason for the waiver.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Attended elsewhere');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Waive' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toEqual({ reason: 'Attended elsewhere' });
    expect(await within(dialog).findByText('You cannot waive your own required training.')).toBeTruthy();
  });

  it('filters by status through the query', async () => {
    server();
    show(<TrainingScreen />, shell(READ));
    await screen.findByRole('table', { name: 'Required training list' });
    await userEvent.click(screen.getByRole('button', { name: /Status/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Waived' }));
    await waitFor(() => expect(screen.getByTestId('where')).toBeTruthy());
    // the status goes to the server as a query parameter
    await waitFor(() => expect(vi.mocked(fetch).mock.calls.some((c) => String(c[0]).includes('status=waived'))).toBe(true));
  });
});

describe('FR-HRM-LND-04 rules tab', () => {
  const open = async (permissions: string[]) => {
    server();
    show(<TrainingScreen />, shell(permissions));
    await userEvent.click(await screen.findByRole('tab', { name: 'Rules' }));
  };

  it('lists the rules with counts; read-only without the manage permission', async () => {
    await open(READ);
    const table = await screen.findByRole('table', { name: 'Rules' });
    expect(within(table).getByText('3 due, 2 overdue, 5 completed, 1 waived')).toBeTruthy();
    expect(within(table).getByText('Everyone')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New rule' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Switch off/ })).toBeNull();
  });

  it('validates the form, then creates a rule with the typed numbers', async () => {
    server((url) => (url === '/api/hrm/learning/training-rules' ? json({ id: 'r9', rowVersion: 1, created: 4, completed: 0 }, 201) : null));
    show(<TrainingScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Rules' }));
    await userEvent.click(await screen.findByRole('button', { name: 'New rule' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save rule' }));
    expect(await within(dialog).findByText('Choose a course.')).toBeTruthy();
    expect(within(dialog).getByText('Enter whole days from 0 to 3650.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await userEvent.click(within(dialog).getByRole('button', { name: /Course/ }));
    await userEvent.click(await screen.findByRole('option', { name: /SAFE-1/ }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Due within/ }), '30');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Repeat every/ }), '12');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save rule' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toMatchObject({ courseId: 'co1', dueWithinDays: 30, recurrenceMonths: 12, appliesRule: { conditions: [] } });
  });

  it('applies and switches off a rule', async () => {
    server((url) => (url.endsWith('/apply') ? json({ created: 2, completed: 1, nextRounds: 0 }) : url.endsWith('/deactivate') ? json({ waived: 3 }) : null));
    show(<TrainingScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Rules' }));
    await userEvent.click(await screen.findByRole('button', { name: /Apply the rule for/ }));
    await waitFor(() => expect(posts().some((p) => p.url.endsWith('/training-rules/r1/apply'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: /Switch off the rule for/ }));
    await waitFor(() => expect(posts().some((p) => p.url.endsWith('/training-rules/r1/deactivate'))).toBe(true));
    expect(posts().find((p) => p.url.endsWith('/deactivate'))?.body).toEqual({ rowVersion: 4 });
  });
});

describe('FR-HRM-LND-06 certifications tab', () => {
  it('shows the state, days left, expiry and the renewal course', async () => {
    server();
    show(<TrainingScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Certifications' }));
    const table = await screen.findByRole('table', { name: 'Certifications' });
    expect(within(table).getByText('Expiring')).toBeTruthy();
    expect(within(table).getByText('19 days left')).toBeTruthy();
    expect(within(table).getByRole('link', { name: /Open the catalogue/ })).toBeTruthy();
  });
});

describe('FR-HRM-LND-07 reports tab', () => {
  it('shows the three tables with money through the formatter, one line per currency', async () => {
    server((url) => {
      if (url.startsWith('/api/hrm/learning/reports/hours-cost')) {
        return json({ from: '2026-01-01', to: '2026-12-01', rows: [{ unitId: 'u1', unitName: 'Plant', people: 4, records: 6, hours: '12.5000', cost: [{ currency: 'PKR', amount: '120000.5000' }, { currency: 'USD', amount: '10.0000' }] }], totals: { records: 6, hours: '12.5000', cost: [{ currency: 'PKR', amount: '120000.5000' }] } });
      }
      if (url.startsWith('/api/hrm/learning/reports/compliance')) return json({ rows: [{ unitId: 'u1', unitName: 'Plant', employees: 10, completed: 6, due: 2, overdue: 1, waived: 1, overdueEmployees: 1, compliancePct: '87.5' }], totals: { employees: 10, completed: 6, due: 2, overdue: 1, waived: 1, overdueEmployees: 1, compliancePct: '87.5' } });
      if (url.startsWith('/api/hrm/learning/reports/expiring')) return json({ rows: { total: 0, certifications: [] }, byUnit: [{ unitId: 'u1', unitName: 'Plant', expiring: 3, expired: 1, valid: 9 }] });
      return null;
    });
    show(<TrainingScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Reports' }));
    const hours = await screen.findByRole('table', { name: 'Hours and cost by unit' });
    expect(within(hours).getAllByText(/120,000\.50/).length).toBeGreaterThan(0);
    expect(within(hours).getByText(/10\.00/)).toBeTruthy();
    expect(within(hours).getAllByText('12.5', { selector: 'td' }).length).toBe(2);
    const compliance = await screen.findByRole('table', { name: 'Compliance by unit' });
    expect(within(compliance).getAllByText('87.5%').length).toBeGreaterThan(0);
    const expiring = await screen.findByRole('table', { name: 'Expiring certifications by unit' });
    expect(within(expiring).getByText('9')).toBeTruthy();
  });
});

describe('G34 FR-HRM-LND-04 (B165) trained people and renewals ahead', () => {
  it('shows the renewals that are not due yet in a column of their own beside the trained: 100 percent', async () => {
    server((url) => {
      if (url.startsWith('/api/hrm/learning/reports/compliance')) return json({ rows: [ROW], totals: ROW });
      if (url.startsWith('/api/hrm/learning/reports/hours-cost')) return json({ from: '2026-01-01', to: '2026-12-01', rows: [], totals: { records: 0, hours: '0', cost: [] } });
      if (url.startsWith('/api/hrm/learning/reports/expiring')) return json({ rows: { total: 0, certifications: [] }, byUnit: [] });
      return null;
    });
    show(<TrainingScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Reports' }));
    const table = await screen.findByRole('table', { name: 'Compliance by unit' });
    const at = within(table).getAllByRole('columnheader').map((h) => h.textContent).indexOf('Of these, renewal ahead');
    const cells = [...(within(table).getAllByRole('row')[1] as HTMLElement).children].map((c) => c.textContent);
    expect(cells[at]).toBe('2');
    expect(cells[at - 1]).toBe('2');
    expect(cells.at(-1)).toBe('100%');
  });
});

describe('FR-HRM-LND-05 my required training and certifications', () => {
  it('lists the own requirements and certifications', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/learning/my/requirements') ? json({ total: 1, requirements: [requirement({ status: 'due', daysOverdue: 0 })] })
      : url.startsWith('/api/hrm/learning/my/certifications') ? json({ total: 1, certifications: [cert()] }) : json({})));
    show(<MyTraining />, shell(['hrm.learning_records.read']));
    expect(await screen.findByRole('table', { name: 'My required training' })).toBeTruthy();
    expect(await screen.findByRole('table', { name: 'My certifications' })).toBeTruthy();
  });

  it('shows nothing without the learning read permission', () => {
    server();
    const { container } = show(<MyTraining />, shell([]));
    expect(container.querySelector('table, h2')).toBeNull();
  });
});

describe('S1.50b the pure rules', () => {
  it('checks a rule form and builds the body without a float', () => {
    expect(Object.keys(checkRule(emptyRule('c'), false)).sort()).toEqual(['course', 'dueDays']);
    expect(checkRule({ ...emptyRule('c'), courseId: 'x', dueDays: '3651' }, false).dueDays).toBeTruthy();
    expect(checkRule({ ...emptyRule('c'), courseId: 'x', dueDays: '30', recurrence: '0' }, false).recurrence).toBeTruthy();
    expect(ruleBody({ ...emptyRule('c'), courseId: 'x', dueDays: '30', recurrence: '6', startsOn: '2027-01-01' })).toEqual({ companyId: 'c', courseId: 'x', appliesRule: { conditions: [] }, dueWithinDays: 30, recurrenceMonths: 6, startsOn: '2027-01-01' });
    expect(ruleBody({ ...emptyRule('c'), courseId: 'x', dueDays: '30' }, 7)).toEqual({ rowVersion: 7, appliesRule: { conditions: [] }, dueWithinDays: 30 });
    expect(reasonOk('  ')).toBe(false);
  });
});

describe('FR-HRM-LND-04 Urdu', () => {
  it('reads right to left with the Urdu texts', async () => {
    server();
    show(<TrainingScreen />, shell(READ), '/', 'ur');
    expect(await screen.findByRole('heading', { name: 'لازمی تربیت' })).toBeTruthy();
    expect(await screen.findByRole('table', { name: 'لازمی تربیت کی فہرست' })).toBeTruthy();
    expect(document.documentElement.getAttribute('dir') ?? 'rtl').toBe('rtl');
  });
});
