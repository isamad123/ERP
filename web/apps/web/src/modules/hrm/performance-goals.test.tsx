// My goals, the goal detail and the goal dialogs (slice S1.49a; FR-HRM-PRF-02, FR-XM-32): each state (loading, empty, error, denied), the actions by the state of a goal, adding, editing, submitting,
// recording progress with evidence, a new version, the server's refusal beside the field, and the screens in Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import PROGRESS from '../../../../../../tests/WebAnswers/goal-progress.json';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import GoalsScreen from './performance-goals';
import { goal, json, myCycle, posts, problem, sent, serve, shell, show } from './performance-test-kit';

const READ = ['hrm.goals.read'];
const MANAGE = [...READ, 'hrm.goals.manage', 'hrm.goal_updates.record'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const never = () => new Promise<Response>(() => undefined) as unknown as Response;
const screenAt = (path: string, permissions: string[], locale: 'en' | 'ur' = 'en') =>
  show(<Routes><Route path="/performance/goals/*" element={<GoalsScreen />} /></Routes>, shell(permissions), path, locale);

const MY = { employments: [{ id: 'e1', employeeNo: 'E-1' }], cycles: [myCycle()] };

function server(goals: unknown[] = [goal()], extra?: (method: string, url: string) => Response | undefined, my: unknown = MY) {
  serve((method, url) => {
    const own = extra?.(method, url);
    if (own) return own;
    if (url === '/api/hrm/performance/my') return json(my);
    if (url.startsWith('/api/hrm/performance/goals?')) return json({ items: goals });
    if (url.startsWith('/api/doc/attachments?')) return json([{ id: 'f1', fileName: 'proof.pdf' }]);
    return json({});
  });
}

const typeInto = async (user: ReturnType<typeof userEvent.setup>, name: RegExp, text: string, within_?: HTMLElement) => {
  const field = (within_ ? within(within_) : screen).getByRole('textbox', { name });
  await user.clear(field);
  await user.type(field, text);
};
const choose = async (user: ReturnType<typeof userEvent.setup>, dialog: HTMLElement, button: RegExp, option: RegExp | string) => {
  await user.click(within(dialog).getByRole('button', { name: button }));
  await user.click(await screen.findByRole('option', { name: option }));
};

describe('FR-HRM-PRF-02 My goals', () => {
  it('shows a loading state first', () => {
    serve(never);
    screenAt('/performance/goals', READ);
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
  });

  it('lists the goals of the chosen cycle with weight, target, progress bar and status', async () => {
    server([goal(), goal({ id: 'g2', title: 'Train the team', status: 'draft', progress: null, weight: 0.6, target: { value: null, unit: null, direction: 'none' }, waiting: true })]);
    screenAt('/performance/goals', MANAGE);
    const table = await screen.findByRole('table', { name: 'My goals' });
    const row = within(table).getByRole('link', { name: 'Raise sales' }).closest('tr') as HTMLElement;
    expect(within(row).getByText('40%')).toBeTruthy();
    expect(within(row).getByText('At least 100 orders')).toBeTruthy();
    expect(within(row).getByText('35%')).toBeTruthy();
    expect(within(row).getByRole('progressbar', { name: 'Progress of Raise sales' }).getAttribute('value')).toBe('35');
    expect(within(row).getByText('In progress')).toBeTruthy();
    expect(within(row).getByRole('link', { name: 'Raise sales' }).getAttribute('href')).toBe('/performance/goals/g1');
    const waiting = within(table).getByRole('link', { name: 'Train the team' }).closest('tr') as HTMLElement;
    expect(within(waiting).getByText('Waiting for approval')).toBeTruthy();
    expect(within(waiting).getByText(/It cannot be changed until it is decided/)).toBeTruthy();
    expect(within(waiting).getByText('No progress yet')).toBeTruthy();
    expect(within(waiting).getByText('Percentage of completion')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'My goals' })).toBeTruthy();
  });

  it('asks for the goals of the first running cycle as mine and lets the person pick another cycle', async () => {
    const urls: string[] = [];
    server([goal()], (_m, u) => { urls.push(u); return undefined; }, { ...MY, cycles: [myCycle({ cycleId: 'old', name: 'Old cycle', status: 'closed' }), myCycle()] });
    screenAt('/performance/goals', MANAGE);
    await screen.findByRole('table', { name: 'My goals' });
    expect(urls.some((u) => u.includes('cycleId=cy1') && u.includes('view=mine'))).toBe(true);
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /Review cycle/ }));
    await user.click(await screen.findByRole('option', { name: /Old cycle/ }));
    await waitFor(() => expect(urls.some((u) => u.includes('cycleId=old'))).toBe(true));
    expect(screen.queryByRole('button', { name: 'Add goal' })).toBeNull(); // a closed cycle takes no goals
  });

  it('shows the empty, no-cycle, error and denied states', async () => {
    server([]);
    screenAt('/performance/goals', MANAGE);
    expect(await screen.findByText('No goals yet')).toBeTruthy();
    cleanup();
    server([], undefined, { employments: [], cycles: [] });
    screenAt('/performance/goals', MANAGE);
    expect(await screen.findByText('No review cycle yet')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic', 500));
    screenAt('/performance/goals', MANAGE);
    expect(await screen.findByText('The goals could not be loaded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
    cleanup();
    serve(() => json({}));
    screenAt('/performance/goals', []);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.iam.forbidden', 403));
    screenAt('/performance/goals', READ);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('says a person who is not in the cycle cannot add goals to it and offers no Add goal', async () => {
    server([], undefined, { ...MY, cycles: [myCycle({ participantId: null, employmentId: null })] });
    screenAt('/performance/goals', MANAGE);
    expect(await screen.findByText(/You do not take part in this cycle/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add goal' })).toBeNull();
  });

  it('offers the action each state allows and nothing else', async () => {
    server([goal({ id: 'd', title: 'Draft goal', status: 'draft', progress: null }), goal({ id: 'a', title: 'Agreed goal', status: 'agreed' }), goal({ id: 'w', title: 'Waiting goal', status: 'draft', waiting: true }), goal({ id: 'x', title: 'Done goal', status: 'achieved' })]);
    screenAt('/performance/goals', MANAGE);
    await screen.findByRole('table', { name: 'My goals' });
    const rowOf = (title: string) => screen.getByRole('link', { name: title }).closest('tr') as HTMLElement;
    for (const b of ['Edit Draft goal', 'Submit Draft goal for approval', 'Cancel the goal Draft goal']) expect(within(rowOf('Draft goal')).getByRole('button', { name: b })).toBeTruthy();
    expect(within(rowOf('Draft goal')).queryByRole('button', { name: /Record progress/ })).toBeNull();
    for (const b of ['Record progress on Agreed goal', 'New version of Agreed goal']) expect(within(rowOf('Agreed goal')).getByRole('button', { name: b })).toBeTruthy();
    expect(within(rowOf('Agreed goal')).queryByRole('button', { name: /^Edit/ })).toBeNull();
    expect(within(rowOf('Waiting goal')).queryAllByRole('button')).toHaveLength(0);
    expect(within(rowOf('Done goal')).queryAllByRole('button')).toHaveLength(0);
  });

  it('shows no action buttons to someone who may only read', async () => {
    server([goal({ status: 'draft' })]);
    screenAt('/performance/goals', READ);
    await screen.findByRole('table', { name: 'My goals' });
    expect(screen.queryAllByRole('button').filter((b) => /Edit|Submit|Cancel|Record|version|Add goal/.test(b.getAttribute('aria-label') ?? b.textContent ?? ''))).toHaveLength(0);
  });
});

describe('FR-HRM-PRF-02 adding and changing a goal', () => {
  it('checks the form first, then sends the weight as a fraction and the target as numbers', async () => {
    server([], (m, u) => (m === 'POST' && u === '/api/hrm/performance/goals' ? json(goal({ id: 'gnew' }), 201) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add goal' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a goal' });
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    expect(await within(dialog).findByText('Enter a title.')).toBeTruthy();
    expect(within(dialog).getByText('Choose the framework.')).toBeTruthy();
    expect(within(dialog).getByText('Choose the target direction.')).toBeTruthy();
    expect(within(dialog).getByText(/Enter a weight above 0/)).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await choose(user, dialog, /Framework/, 'KPI');
    await typeInto(user, /^Title/, 'Raise sales', dialog);
    await typeInto(user, /^Weight/, '40', dialog);
    await choose(user, dialog, /Target direction/, 'Higher is better');
    await typeInto(user, /^Target value/, '100', dialog);
    await typeInto(user, /^Unit/, 'orders', dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals', body: { cycleId: 'cy1', framework: 'kpi', title: 'Raise sales', weight: 0.4, target: { value: 100, unit: 'orders', direction: 'higher' } } });
    expect(await screen.findByText('The goal was added.')).toBeTruthy();
  });

  it('asks for the starting figure when lower is better', async () => {
    server([]);
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add goal' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a goal' });
    await choose(user, dialog, /Target direction/, 'Lower is better');
    await typeInto(user, /^Target value/, '5', dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    expect(await within(dialog).findByText('Enter the starting figure as a number.')).toBeTruthy();
  });

  it('shows the server refusal beside the field it names', async () => {
    server([], (m) => (m === 'POST' ? problem('errors.hrm.performance.weight_invalid', 422, { weight: ['errors.hrm.performance.weight_invalid'] }) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add goal' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a goal' });
    await choose(user, dialog, /Framework/, 'OKR');
    await typeInto(user, /^Title/, 'Ship it', dialog);
    await typeInto(user, /^Weight/, '90', dialog);
    await choose(user, dialog, /Target direction/, /No figure/);
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    const texts = await within(dialog).findAllByText('The weight must be above 0 and not above 100 percent.');
    expect(texts.length).toBeGreaterThanOrEqual(2);
    const weight = within(dialog).getByRole('textbox', { name: /^Weight/ });
    expect(weight.getAttribute('aria-invalid')).toBe('true');
  });

  it('edits a draft with the row version it read and submits it for approval', async () => {
    server([goal({ status: 'draft', progress: null })], (m, u) => {
      if (m === 'PUT' && u === '/api/hrm/performance/goals/g1') return json(goal());
      if (m === 'POST' && u === '/api/hrm/performance/goals/g1/submit') return json({ goal: goal(), instanceId: 'i1' }, 202);
      return undefined;
    });
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Edit Raise sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change the goal' });
    expect((within(dialog).getByRole('textbox', { name: /^Weight/ }) as HTMLInputElement).value).toBe('40');
    await typeInto(user, /^Title/, 'Raise sales by a third', dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ method: 'PUT', body: { title: 'Raise sales by a third', weight: 0.4, rowVersion: 3 } });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await user.click(await screen.findByRole('button', { name: 'Submit Raise sales for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]).toMatchObject({ url: '/api/hrm/performance/goals/g1/submit', body: { rowVersion: 3 } });
    expect(await screen.findByText('The goal was sent for approval.')).toBeTruthy();
  });

  it('cancels a draft only after a confirmation', async () => {
    server([goal({ status: 'draft', progress: null })], (m, u) => (m === 'POST' && u.endsWith('/cancel') ? json({}) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Cancel the goal Raise sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Cancel this goal?' });
    expect(posts()).toHaveLength(0);
    await user.click(within(dialog).getByRole('button', { name: 'Cancel goal' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals/g1/cancel', body: { rowVersion: 3 } });
  });

  it('a new version of an agreed goal says it needs approval again, locks the weight of a goal inside a cascade and sends only what changed', async () => {
    server([goal({ parentGoalId: 'g0', status: 'agreed' })], (m, u) => (m === 'POST' && u.endsWith('/versions') ? json({ goal: goal(), instanceId: 'i2' }, 202) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New version of Raise sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'New version of the goal' });
    expect(within(dialog).getByText(/needs your manager's approval again/)).toBeTruthy();
    expect((within(dialog).getByRole('textbox', { name: /^Weight/ }) as HTMLInputElement).disabled).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await within(dialog).findByText('Change at least one field before you send a new version.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await typeInto(user, /^Target value/, '120', dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals/g1/versions', body: { target: { value: 120, unit: 'orders', direction: 'higher', start: 10 } } });
    expect(posts()[0]?.body).not.toHaveProperty('weight');
    expect(await screen.findByText('The new version was sent for approval.')).toBeTruthy();
  });

  it('lets a goal without parent or sub-goals change its weight in a new version', async () => {
    server([goal({ status: 'agreed' })], (m) => (m === 'POST' ? json({}, 202) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New version of Raise sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'New version of the goal' });
    await typeInto(user, /^Weight/, '50', dialog);
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toEqual({ weight: 0.5 });
  });
});

describe('FR-HRM-PRF-02 recording progress', () => {
  it('takes the actual figure for a numeric target, with a comment and an uploaded evidence file', async () => {
    server([goal()], (m, u) => {
      if (m === 'POST' && u === '/api/doc/attachments') return json({ id: 'f9', fileName: 'proof.pdf' });
      if (m === 'POST' && u === '/api/hrm/performance/goals/g1/progress') return json({ update: {}, goal: goal() }, 201);
      return undefined;
    });
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Record progress on Raise sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Record progress: Raise sales' });
    await user.click(within(dialog).getByRole('button', { name: 'Record' }));
    expect(await within(dialog).findByText('Enter the figure as a number.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(within(dialog).getByRole('textbox', { name: /Actual figure/ }), '55.5');
    await user.type(within(dialog).getByRole('textbox', { name: /Comment/ }), 'Good month');
    await user.upload(within(dialog).getByTestId('evidence-input'), new File(['x'], 'proof.pdf', { type: 'application/pdf' }));
    expect(await within(dialog).findByText('proof.pdf')).toBeTruthy();
    expect(sent.some((c) => c.method === 'POST' && c.url === '/api/doc/attachments')).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: 'Record' }));
    await waitFor(() => expect(posts().some((p) => p.url === '/api/hrm/performance/goals/g1/progress')).toBe(true));
    expect(posts().find((p) => p.url === '/api/hrm/performance/goals/g1/progress')?.body).toEqual({ actual: 55.5, comment: 'Good month', fileIds: ['f9'] });
    expect(await screen.findByText('The progress was recorded.')).toBeTruthy();
  });

  it('takes a percentage for a goal without a number and sends it as a fraction', async () => {
    server([goal({ target: { value: null, unit: null, direction: 'none' }, actual: null })], (m, u) => (m === 'POST' && u.endsWith('/progress') ? json({}, 201) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Record progress on Raise sales' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).queryByRole('textbox', { name: /Actual figure/ })).toBeNull();
    await user.type(within(dialog).getByRole('textbox', { name: /Percentage complete/ }), '60');
    await user.click(within(dialog).getByRole('button', { name: 'Record' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body).toEqual({ progress: 0.6 });
  });

  it('shows why a progress entry was refused', async () => {
    server([goal()], (m) => (m === 'POST' ? problem('errors.hrm.performance.goal_not_approved', 409) : undefined));
    screenAt('/performance/goals', MANAGE);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Record progress on Raise sales' }));
    const dialog = await screen.findByRole('dialog');
    await user.type(within(dialog).getByRole('textbox', { name: /Actual figure/ }), '5');
    await user.click(within(dialog).getByRole('button', { name: 'Record' }));
    expect(await within(dialog).findByText('The goal is not approved yet.')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-02 the goal detail', () => {
  const detail = (extra: Record<string, unknown> = {}) => ({
    goal: goal({ parentGoalId: 'g0' }), parent: { id: 'g0', title: 'Grow the company', weight: 1 }, versions: [
      { id: 'g1', versionNo: 2, status: 'in_progress', approvedAt: '2026-03-01T05:00:00Z', supersededAt: null }, { id: 'g1a', versionNo: 1, status: 'cancelled', approvedAt: '2026-02-01T05:00:00Z', supersededAt: '2026-03-01T05:00:00Z' },
    ], canManage: true, ...extra,
  });
  const at = (data: unknown, permissions = MANAGE) => {
    serve((_m, u) => {
      if (u === '/api/hrm/performance/goals/g1') return json(data);
      if (u === '/api/hrm/performance/goals/g1/progress') return json({ ...PROGRESS, items: PROGRESS.items.map((i, n) => (n === 0 ? { ...i, fileIds: ['f1'] } : i)) });
      if (u.startsWith('/api/doc/attachments?')) return json([{ id: 'f1', fileName: 'proof.pdf' }]);
      return json({});
    });
    screenAt('/performance/goals/g1', permissions);
  };

  it('shows the goal with its parent, versions and progress history with evidence', async () => {
    at(detail());
    expect(await screen.findByRole('heading', { name: 'Raise sales' })).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Grow the company' }).getAttribute('href')).toBe('/performance/goals/g0');
    expect(screen.getByText('At least 100 orders')).toBeTruthy();
    const versions = screen.getByRole('table', { name: 'Versions' });
    expect(within(versions).getByText('version 2')).toBeTruthy();
    expect(within(versions).getByText('version 1')).toBeTruthy();
    expect(within(versions).getByText('(this one)')).toBeTruthy();
    const history = await screen.findByRole('table', { name: 'Progress history' });
    expect(within(history).getByText('First deal')).toBeTruthy();
    expect(within(history).getAllByRole('row').slice(1).map((r) => within(r).getAllByRole('cell')[1]!.textContent)).toEqual(['5', '2', '1']); // G33 (B160): the figure, not "[object Object]"
    expect(await within(history).findByRole('button', { name: 'proof.pdf' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Record progress on Raise sales' })).toBeTruthy();
  });

  it('hides the actions when the server says the person cannot manage the goal', async () => {
    at(detail({ canManage: false }), READ);
    await screen.findByRole('heading', { name: 'Raise sales' });
    expect(screen.queryByRole('button', { name: /Record progress on/ })).toBeNull();
  });

  it('says a new version is waiting for approval', async () => {
    at(detail({ goal: goal({ pendingVersionId: 'v3' }) }));
    expect(await screen.findByText('A new version of this goal is waiting for approval.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: /New version of/ })).toBeNull();
  });

  it('shows the not-found, error and denied states', async () => {
    serve(() => problem('errors.hrm.performance.goal_unknown', 404));
    screenAt('/performance/goals/g1', READ);
    expect(await screen.findByText('Goal not found')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic', 500));
    screenAt('/performance/goals/g1', READ);
    expect(await screen.findByText('The goal could not be loaded.')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    screenAt('/performance/goals/g1', []);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    server([goal()]);
    screenAt('/performance/goals', MANAGE, 'ur');
    expect(await screen.findByRole('table', { name: 'میرے اہداف' })).toBeTruthy();
    expect(screen.getByText('جاری')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'ہدف شامل کریں' })).toBeTruthy();
    expect(screen.getByText('35٪')).toBeTruthy();
  });

  it('X2 a goal without a target opens and is measured by its completion', async () => {
    server([{ ...goal(), target: {} as never }]);
    screenAt('/performance/goals', MANAGE);
    expect(await screen.findByText('Percentage of completion')).toBeTruthy();
  });
});
