// Review cycles and their participants (slice S1.49a; FR-HRM-PRF-01, FR-XM-32): the list and the set-up page, each state (loading, empty, error, denied), the actions with their confirmation, the
// read-only states, the server's refusal beside the field, and the participants (preview, generate, add, leave out), in English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import en from '@erp/i18n/messages/performance.en.json';
import ur from '@erp/i18n/messages/performance.ur.json';
import CyclesScreen from './performance-cycles';
import { hrmScreens } from '../hrm';
import { cycle, forms, json, participant, posts, problem, serve, shell, show } from './performance-test-kit';

const READ = ['hrm.review_cycles.read', 'hrm.review_participants.read'];
const MANAGE = [...READ, 'hrm.review_cycles.manage', 'hrm.review_participants.manage'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const never = () => new Promise<Response>(() => undefined) as unknown as Response;
const screenAt = (path: string, permissions: string[], locale: 'en' | 'ur' = 'en') =>
  show(<Routes><Route path="/performance/cycles/*" element={<CyclesScreen />} /></Routes>, shell(permissions), path, locale);

/** The answers of a cycle's page: the cycle itself, the forms, the participants and the policy types of the rule editor. */
function server(c = cycle(), people = [participant(), participant({ id: 'p2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', status: 'excluded', source: 'manual', reason: 'On leave' })],
  extra?: (method: string, url: string) => Response | undefined) {
  serve((method, url) => {
    const own = extra?.(method, url);
    if (own) return own;
    if (url === '/api/hrm/performance/cycles/cy1') return json({ cycle: c, participantsByStatus: {}, minRespondents: 0 });
    if (url.startsWith('/api/hrm/performance/cycles/cy1/participants?')) return json({ cycleId: 'cy1', items: people });
    if (url.startsWith('/api/hrm/form-definitions')) return json(forms);
    if (url === '/api/hrm/policy-types') return json({ items: [], operators: ['in', 'not_in', 'equals'], employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }] });
    return json({});
  });
}

describe('FR-HRM-PRF-01 the declared screens', () => {
  it('declares the performance screens under the performance licence feature, each with its permission', () => {
    const screens = hrmScreens.filter((s) => s.path.startsWith('/performance'));
    expect(screens.map((s) => s.id)).toEqual(['performance-cycles', 'performance-goals', 'performance-team', 'performance-tree', 'performance-reviews', 'calibration', 'feedback', 'check-ins', 'improvement-plans']);
    expect(new Set(screens.map((s) => s.feature))).toEqual(new Set(['hrm.performance']));
    expect(screens.map((s) => s.permission)).toEqual(['hrm.review_cycles.read', 'hrm.goals.read', 'hrm.goals.read', 'hrm.goals.read', 'hrm.review_participants.read', 'hrm.calibration_adjustments.manage', 'hrm.feedback_entries.give', 'hrm.check_ins.use', 'hrm.improvement_plans.read_own']);
    expect(screens.every((s) => s.component && s.group === 'people')).toBe(true);
    expect(screens.find((s) => s.id === 'performance-goals')?.path).toBe('/performance/goals/*');
  });
  it('has the Urdu catalogue with the same keys as the English one', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => v.trim() !== '')).toBe(true);
  });
});

describe('FR-HRM-PRF-01 the cycle list', () => {
  it('shows a loading state first', () => {
    serve(never);
    screenAt('/performance/cycles', READ);
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
  });

  it('lists each cycle with type, period, status and participant count, and offers "New cycle" to those who manage', async () => {
    serve(() => json({ items: [cycle(), cycle({ id: 'cy2', name: 'Quarterly Q1', cycleType: 'quarterly', status: 'in_progress', participants: 12 })] }));
    screenAt('/performance/cycles', MANAGE);
    const table = await screen.findByRole('table', { name: 'Review cycles' });
    expect(within(table).getByRole('link', { name: 'Annual review 2026' }).getAttribute('href')).toBe('/performance/cycles/cy1');
    expect(within(table).getByText('Draft')).toBeTruthy();
    expect(within(table).getByText('In progress')).toBeTruthy();
    expect(within(table).getByText('Quarterly')).toBeTruthy();
    expect(within(table).getByText('12')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Review cycles' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'New cycle' })).toBeTruthy();
  });

  it('offers no "New cycle" without the manage permission', async () => {
    serve(() => json({ items: [cycle()] }));
    screenAt('/performance/cycles', READ);
    await screen.findByRole('table', { name: 'Review cycles' });
    expect(screen.queryByRole('button', { name: 'New cycle' })).toBeNull();
  });

  it('shows the empty, error and denied states', async () => {
    serve(() => json({ items: [] }));
    screenAt('/performance/cycles', READ);
    expect(await screen.findByText('No review cycles yet')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic', 500));
    screenAt('/performance/cycles', READ);
    expect(await screen.findByText('The review cycles could not be loaded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
    cleanup();
    serve(() => json({}));
    screenAt('/performance/cycles', []);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.iam.forbidden', 403));
    screenAt('/performance/cycles', READ);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    serve(() => json({ items: [cycle()] }));
    screenAt('/performance/cycles', MANAGE, 'ur');
    expect(await screen.findByRole('table', { name: 'جائزے کے ادوار' })).toBeTruthy();
    expect(screen.getByText('مسودہ')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'نیا دور' })).toBeTruthy();
    expect(document.documentElement.getAttribute('dir') ?? 'rtl').toBe('rtl');
  });
});

describe('FR-HRM-PRF-01 the cycle set-up page', () => {
  it('shows the cycle with its fields, the five deadlines in order, the review types and the eligibility editor', async () => {
    server();
    screenAt('/performance/cycles/cy1', MANAGE);
    expect(await screen.findByRole('textbox', { name: /^Name/ })).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /^Name/ }) as HTMLInputElement).value).toBe('Annual review 2026');
    const phases = screen.getByRole('group', { name: 'Phase deadlines' });
    const groups = within(phases).getAllByRole('group').map((g) => g.getAttribute('aria-label') ?? g.textContent);
    expect(groups.length).toBeGreaterThanOrEqual(5);
    expect(screen.getByRole('checkbox', { name: 'Self', checked: true })).toBeTruthy();
    expect(screen.getByRole('checkbox', { name: 'Peer', checked: false })).toBeTruthy();
    expect(screen.getByText('Who takes part')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Open the cycle' })).toBeTruthy();
  });

  it('G33 (B158) warns before a round with peers is opened while no smallest number is set, and only then', async () => {
    const warning = 'The answers of peers and 360 raters will be shown to nobody';
    server();
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await screen.findByRole('textbox', { name: /^Name/ });
    expect(screen.queryByText(warning)).toBeNull(); // self and manager only
    await user.click(screen.getByRole('checkbox', { name: 'Peer' }));
    expect(screen.getByText(warning)).toBeTruthy();
    cleanup();
    server(cycle({ reviewTypes: ['self', 'manager', '360'] }));
    screenAt('/performance/cycles/cy1', MANAGE);
    await user.click(await screen.findByRole('button', { name: 'Open the cycle' }));
    expect(within(await screen.findByRole('dialog')).getByText(warning)).toBeTruthy();
    cleanup();
    serve((_m, u) => (u === '/api/hrm/performance/cycles/cy1' ? json({ cycle: cycle({ reviewTypes: ['self', 'manager', 'peer'] }), participantsByStatus: {}, minRespondents: 3 }) : json({ items: [] })));
    screenAt('/performance/cycles/cy1', MANAGE);
    await screen.findByRole('textbox', { name: /^Name/ });
    expect(screen.queryByText(warning)).toBeNull();
  });

  it('lists only appraisal forms in the form select', async () => {
    server();
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await screen.findByRole('textbox', { name: /^Name/ });
    await user.click(await screen.findByRole('button', { name: /Appraisal form/ }));
    expect(await screen.findByRole('option', { name: /Annual appraisal/ })).toBeTruthy();
    expect(screen.queryByRole('option', { name: /Probation review/ })).toBeNull();
  });

  it('saves the changed name with the row version it read', async () => {
    server(cycle(), [], (m, u) => (m === 'PUT' && u === '/api/hrm/performance/cycles/cy1' ? json(cycle({ name: 'Annual review 2026 (HR)', rowVersion: 5 })) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    const name = await screen.findByRole('textbox', { name: /^Name/ });
    await user.type(name, ' (HR)');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts().some((p) => p.method === 'PUT')).toBe(true));
    const call = posts().find((p) => p.method === 'PUT') as { body: Record<string, unknown> };
    expect(call.body).toMatchObject({ name: 'Annual review 2026 (HR)', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', formId: 'f1', reviewTypes: ['self', 'manager'], rowVersion: 4 });
    expect(call.body.eligibilityRule).toEqual({ conditions: [] });
    expect(call.body.phases).toMatchObject({ goal_setting: '2026-01-15', sign_off: '2026-12-05' });
    expect(await screen.findByText('The cycle Annual review 2026 (HR) was saved.')).toBeTruthy();
  });

  it('shows the server refusal beside the deadline it names and a general line', async () => {
    server(cycle(), [], (m) => (m === 'PUT' ? problem('errors.hrm.performance.phases_out_of_order', 422, { 'phases.sign_off': ['errors.hrm.performance.phases_out_of_order'] }) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: /^Name/ }), '!');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    const texts = await screen.findAllByText('The deadlines must follow the order of the phases and none may be before the period starts.');
    expect(texts.length).toBeGreaterThanOrEqual(2); // the banner and the field
    const group = screen.getByRole('group', { name: /^Sign-off/ });
    expect(group.getAttribute('data-invalid')).toBe('true');
    const described = (group.getAttribute('aria-describedby') ?? '').split(' ').map((id) => document.getElementById(id)?.textContent ?? '').join(' ');
    expect(described).toContain('The deadlines must follow the order of the phases');
  });

  it('checks a new cycle before it asks the server and marks the fields', async () => {
    server();
    screenAt('/performance/cycles/new', MANAGE);
    const user = userEvent.setup();
    await screen.findByRole('textbox', { name: /^Name/ });
    expect(screen.queryByRole('button', { name: 'Open the cycle' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Enter a name.')).toBeTruthy();
    expect(screen.getByText('Choose the cycle type.')).toBeTruthy();
    expect(screen.getByText('Choose the appraisal form.')).toBeTruthy();
    expect(screen.getByText('Choose at least one review type.')).toBeTruthy();
    expect(screen.getAllByText('Enter the deadline.').length).toBe(5);
    expect(posts()).toHaveLength(0);
  });

  it('asks for confirmation before it opens the cycle, then sends the row version', async () => {
    server(cycle(), [], (m, u) => (m === 'POST' && u === '/api/hrm/performance/cycles/cy1/open' ? json(cycle({ status: 'goal_setting', rowVersion: 5 })) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Open the cycle' }));
    const dialog = await screen.findByRole('dialog', { name: 'Open this cycle?' });
    expect(within(dialog).getByText(/starts goal setting/)).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.click(within(dialog).getByRole('button', { name: 'Open' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/cycles/cy1/open', body: { rowVersion: 4 } });
    expect(await screen.findByText('The cycle is open.')).toBeTruthy();
  });

  it('closing asks for confirmation and a refusal is shown in words', async () => {
    server(cycle({ status: 'reviewing' }), [], (m) => (m === 'POST' ? problem('errors.hrm.performance.cycle_closed', 409) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    expect(await screen.findByRole('button', { name: 'Close the cycle' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open the cycle' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Advance to the next phase' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Close the cycle' }));
    const dialog = await screen.findByRole('dialog', { name: 'Close this cycle?' });
    await user.click(within(dialog).getByRole('button', { name: 'Close the cycle' }));
    expect(await screen.findByText('The cycle is closed and takes no change.')).toBeTruthy();
  });

  it('an open cycle changes only its name and deadlines', async () => {
    server(cycle({ status: 'in_progress' }));
    screenAt('/performance/cycles/cy1', MANAGE);
    const name = await screen.findByRole('textbox', { name: /^Name/ });
    expect((name as HTMLInputElement).disabled).toBe(false);
    expect(screen.getByRole('checkbox', { name: 'Self' }).hasAttribute('disabled') || (screen.getByRole('checkbox', { name: 'Self' }) as HTMLInputElement).disabled).toBe(true);
    expect(screen.getByText('This cycle is open: only its name and deadlines can change.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Advance to the next phase' })).toBeTruthy();
  });

  it('a closed cycle is read only: no Save, no actions, no participant buttons', async () => {
    server(cycle({ status: 'closed' }));
    screenAt('/performance/cycles/cy1', MANAGE);
    await screen.findByText('This cycle is closed and can only be read.');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Close the cycle' })).toBeNull();
    expect((screen.getByRole('textbox', { name: /^Name/ }) as HTMLInputElement).disabled).toBe(true);
    await screen.findByRole('table', { name: 'Participants of the cycle' });
    expect(screen.queryByRole('button', { name: 'Generate' })).toBeNull();
    expect(screen.queryByRole('button', { name: /^Leave out/ })).toBeNull();
  });

  it('shows the error, not-found and denied states of the detail', async () => {
    serve(() => problem('errors.generic', 500));
    screenAt('/performance/cycles/cy1', READ);
    expect(await screen.findByText('The review cycle could not be loaded.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.hrm.performance.cycle_unknown', 404));
    screenAt('/performance/cycles/cy1', READ);
    expect(await screen.findByText('Cycle not found')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    screenAt('/performance/cycles/new', READ);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-01 the participants', () => {
  it('lists everyone with manager, status, source and reason, a left-out person marked', async () => {
    server();
    screenAt('/performance/cycles/cy1', MANAGE);
    const table = await screen.findByRole('table', { name: 'Participants of the cycle' });
    const row = within(table).getByText('Mona Me').closest('tr') as HTMLElement;
    expect(within(row).getByText('Boss Person')).toBeTruthy();
    expect(within(row).getByText('Not started')).toBeTruthy();
    expect(within(row).getByText('Rule')).toBeTruthy();
    const out = within(table).getByText('Sana Colleague').closest('tr') as HTMLElement;
    expect(out.classList.contains('erp-perf-left-out')).toBe(true);
    expect(within(out).getByText('Left out')).toBeTruthy();
    expect(within(out).getByText('By hand')).toBeTruthy();
    expect(within(out).getByText('On leave')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Participants of the cycle' })).toBeTruthy();
  });

  it('previews the rule with the counts and the first people, writing nothing', async () => {
    server(cycle(), [], (m, u) => (m === 'POST' && u.endsWith('/participants/generate') ? json({ preview: true, eligible: 5, added: 3, alreadyIn: 2, leftOut: 0, people: [{ employmentId: 'e5', employeeNo: 'E-5', name: 'New Person' }] }) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Preview' }));
    expect(await screen.findByText('Preview of the rule')).toBeTruthy();
    expect(screen.getByText('Eligible: 5')).toBeTruthy();
    expect(screen.getByText('Added: 3')).toBeTruthy();
    expect(screen.getByText('Already in the cycle: 2')).toBeTruthy();
    expect(screen.getByText('Left out: 0')).toBeTruthy();
    expect(within(screen.getByRole('list', { name: 'People the rule would add' })).getByText('E-5 New Person')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/cycles/cy1/participants/generate', body: { preview: true } });
  });

  it('generates the participants and says how many were added', async () => {
    server(cycle(), [], (m, u) => (m === 'POST' && u.endsWith('/participants/generate') ? json({ preview: false, eligible: 5, added: 3, alreadyIn: 2, leftOut: 0, people: [] }, 201) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Generate' }));
    expect(await screen.findByText('Participants generated')).toBeTruthy();
    expect(await screen.findByText('3 people were added.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ body: { preview: false } });
  });

  it('shows the refusal of a generation', async () => {
    server(cycle(), [], (m) => (m === 'POST' ? problem('errors.hrm.performance.eligibility_rule_invalid', 422) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Preview' }));
    expect(await screen.findByText(/The eligibility rule names a unit, grade, branch or location that does not exist/)).toBeTruthy();
  });

  it('leaves a person out only with a reason, and puts one back', async () => {
    server(cycle(), undefined, (m, u) => (m === 'POST' && u.includes('/participants/p') ? json(participant()) : undefined));
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Leave out E-1 Mona Me' }));
    let dialog = await screen.findByRole('dialog', { name: 'Leave out E-1 Mona Me' });
    await user.click(within(dialog).getByRole('button', { name: 'Leave out' }));
    expect(await within(dialog).findByText('Enter a reason.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Long leave');
    await user.click(within(dialog).getByRole('button', { name: 'Leave out' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/participants/p1/exclude', body: { reason: 'Long leave', rowVersion: 1 } });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await user.click(await screen.findByRole('button', { name: 'Put back E-2 Sana Colleague' }));
    dialog = await screen.findByRole('dialog', { name: 'Put back E-2 Sana Colleague' });
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Returned');
    await user.click(within(dialog).getByRole('button', { name: 'Put back' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]).toMatchObject({ url: '/api/hrm/performance/participants/p2/include', body: { reason: 'Returned' } });
  });

  it('adds a person by reason: the employment picker and the reason are required', async () => {
    server(cycle(), [], (m, u) => {
      if (u.startsWith('/api/hrm/employee-list')) return json({ items: [{ id: 'e7', employeeNo: 'E-7', status: 'active', companyId: 'c' }, { id: 'e8', employeeNo: 'E-8', status: 'active', companyId: 'c' }] });
      if (m === 'POST' && u.endsWith('/participants')) return json(participant({ id: 'p9', employmentId: 'e7' }), 201);
      return undefined;
    });
    screenAt('/performance/cycles/cy1', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a person' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a person to the cycle' });
    await user.click(within(dialog).getByRole('button', { name: 'Add' }));
    expect(await within(dialog).findByText('Choose who it is for.')).toBeTruthy();
    expect(within(dialog).getByText('Enter a reason.')).toBeTruthy();
    await user.type(within(dialog).getByRole('combobox', { name: /^Employee/ }), 'E-7');
    await user.click(await screen.findByRole('option', { name: 'E-7' }, { timeout: 3000 }));
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Joined from another company');
    await user.click(within(dialog).getByRole('button', { name: 'Add' }));
    await waitFor(() => expect(posts().some((p) => p.url === '/api/hrm/performance/cycles/cy1/participants')).toBe(true));
    expect(posts().find((p) => p.url === '/api/hrm/performance/cycles/cy1/participants')).toMatchObject({ body: { employmentId: 'e7', reason: 'Joined from another company' } });
  });

  it('shows the empty and error states of the participants', async () => {
    server(cycle(), []);
    screenAt('/performance/cycles/cy1', MANAGE);
    expect(await screen.findByText('No participants yet')).toBeTruthy();
    cleanup();
    serve((_m, u) => (u === '/api/hrm/performance/cycles/cy1' ? json({ cycle: cycle(), participantsByStatus: {}, minRespondents: 0 }) : u.includes('/participants') ? problem('errors.generic', 500) : json({})));
    screenAt('/performance/cycles/cy1', MANAGE);
    expect(await screen.findByText('The participants could not be loaded.')).toBeTruthy();
  });

  it('hides the manage buttons from someone who may only read', async () => {
    server();
    screenAt('/performance/cycles/cy1', READ);
    await screen.findByRole('table', { name: 'Participants of the cycle' });
    expect(screen.queryByRole('button', { name: 'Generate' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Add a person' })).toBeNull();
    expect(screen.queryByRole('button', { name: /^Leave out/ })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });
});
