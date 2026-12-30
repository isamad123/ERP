// Team goals, the goal tree and the cascade (slice S1.49a; FR-HRM-PRF-02, FR-XM-32): grouping by person, adding a goal for a team member, the expandable tree, and the cascade whose Save stays disabled
// until the weights add up to exactly the parent's weight (counted in scaled integers); each state, the server's refusal, and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { MyCycle } from '../../api/performance';
import MY_HR from '../../../../../../tests/WebAnswers/performance-my-hr.json';
import TREE from '../../../../../../tests/WebAnswers/goal-tree.json';
import TeamGoalsScreen from './performance-team';
import GoalTreeScreen from './performance-tree';
import { goal, json, myCycle, participant, posts, problem, serve, shell, show } from './performance-test-kit';

const READ = ['hrm.goals.read'];
const MANAGE = [...READ, 'hrm.goals.manage', 'hrm.goal_updates.record'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const never = () => new Promise<Response>(() => undefined) as unknown as Response;
const MY = { employments: [{ id: 'e1', employeeNo: 'E-1' }], cycles: [myCycle()] };

describe('FR-HRM-PRF-02 Team goals', () => {
  const teamGoals = [
    goal({ id: 'a', title: 'Raise sales', ownerEmploymentId: 'e2', ownerNo: 'E-2', ownerName: 'Sana Colleague' }),
    goal({ id: 'b', title: 'Close the books', ownerEmploymentId: 'e3', ownerNo: 'E-3', ownerName: 'Zain Team', status: 'draft', waiting: true, progress: null }),
    goal({ id: 'c', title: 'Train two people', ownerEmploymentId: 'e2', ownerNo: 'E-2', ownerName: 'Sana Colleague', weight: 0.2, progress: 0.5 }),
  ];
  const at = (permissions = MANAGE, goals: unknown[] = teamGoals, extra?: (m: string, u: string) => Response | undefined, locale: 'en' | 'ur' = 'en') => {
    serve((m, u) => {
      const own = extra?.(m, u);
      if (own) return own;
      if (u === '/api/hrm/performance/my') return json(MY);
      if (u.startsWith('/api/hrm/performance/goals?')) return json({ items: goals });
      if (u.includes('/participants')) return json({ cycleId: 'cy1', items: [participant({ employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague' }), participant({ id: 'p3', employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Team' }), participant({ id: 'p4', employmentId: 'e4', employeeNo: 'E-4', name: 'Left Out', status: 'excluded' })] });
      return json({});
    });
    show(<TeamGoalsScreen />, shell(permissions), '/performance/team', locale);
  };

  it('shows a loading state first', () => {
    serve(never);
    show(<TeamGoalsScreen />, shell(READ));
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
  });

  it('asks for the team view of the cycle and groups the goals by person with progress and status', async () => {
    const urls: string[] = [];
    at(MANAGE, teamGoals, (_m, u) => { urls.push(u); return undefined; });
    const groups = await screen.findAllByRole('region', { name: /^E-/ });
    expect(groups.map((g) => g.getAttribute('aria-label'))).toEqual(['E-2 Sana Colleague', 'E-3 Zain Team']);
    expect(urls.some((u) => u.includes('view=team') && u.includes('cycleId=cy1'))).toBe(true);
    const sana = screen.getByRole('table', { name: 'Goals of E-2 Sana Colleague' });
    expect(within(sana).getByText('Raise sales')).toBeTruthy();
    expect(within(sana).getByText('Train two people')).toBeTruthy();
    expect(within(sana).getByText('50%')).toBeTruthy();
    const zain = screen.getByRole('table', { name: 'Goals of E-3 Zain Team' });
    expect(within(zain).getByText('Waiting for approval')).toBeTruthy();
  });

  it('adds a goal for a team member chosen among the cycle participants, sending that person as the owner', async () => {
    at(MANAGE, teamGoals, (m, u) => (m === 'POST' && u === '/api/hrm/performance/goals' ? json(goal(), 201) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add goal for a team member' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a goal' });
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    expect(await within(dialog).findByText('Choose who it is for.')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: /Employee/ }));
    expect(screen.queryByRole('option', { name: /Left Out/ })).toBeNull(); // someone left out of the cycle cannot be given a goal
    await user.click(await screen.findByRole('option', { name: 'E-3 Zain Team' }));
    await user.click(within(dialog).getByRole('button', { name: /Framework/ }));
    await user.click(await screen.findByRole('option', { name: 'KPI' }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Title/ }), 'Audit');
    await user.type(within(dialog).getByRole('textbox', { name: /^Weight/ }), '25');
    await user.click(within(dialog).getByRole('button', { name: /Target direction/ }));
    await user.click(await screen.findByRole('option', { name: /No figure/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals', body: { cycleId: 'cy1', ownerEmploymentId: 'e3', framework: 'kpi', title: 'Audit', weight: 0.25, target: { value: null, unit: null, direction: 'none' } } });
  });

  it('offers no Add button without the manage permission', async () => {
    at(READ);
    await screen.findAllByRole('region', { name: /^E-/ });
    expect(screen.queryByRole('button', { name: 'Add goal for a team member' })).toBeNull();
  });

  it('shows the empty, error and denied states', async () => {
    at(MANAGE, []);
    expect(await screen.findByText('No team goals')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic', 500));
    show(<TeamGoalsScreen />, shell(READ));
    expect(await screen.findByText('The team goals could not be loaded.')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    show(<TeamGoalsScreen />, shell([]));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
    cleanup();
    serve((_m, u) => (u === '/api/hrm/performance/my' ? json(MY) : problem('errors.iam.forbidden', 403)));
    show(<TeamGoalsScreen />, shell(READ));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    at(MANAGE, teamGoals, undefined, 'ur');
    expect(await screen.findByRole('button', { name: 'ٹیم کے رکن کے لیے ہدف شامل کریں' })).toBeTruthy();
    expect(await screen.findByRole('table', { name: /Sana Colleague.*کے اہداف/ })).toBeTruthy();
  });
});

describe('G34 FR-HRM-PRF-02 (B159) goals of the company and of a unit', () => {
  const HR_ROUND = MY_HR as unknown as MyCycle;
  const at = (round: MyCycle = HR_ROUND, permissions = [...READ, 'hrm.goals.manage'], locale: 'en' | 'ur' = 'en', refuse?: Response) => {
    serve((m, u) => {
      if (u === '/api/hrm/performance/my') return json({ employments: [], cycles: [round] });
      if (u.endsWith('/goal-tree')) return json(TREE);
      if (u.startsWith('/api/org/org-units')) return json({ items: [{ id: 'u1', code: 'PROD', nameI18n: { en: 'Production', ur: 'پیداوار' } }] });
      if (m === 'POST' && u === '/api/hrm/performance/goals') return refuse ?? json({ id: 'g9' }, 201);
      return json({ items: [] });
    });
    show(<GoalTreeScreen />, shell(permissions), '/performance/tree', locale);
  };
  const fill = async (dialog: HTMLElement) => {
    const pick = async (button: RegExp, option: string) => { await userEvent.click(within(dialog).getByRole('button', { name: button })); await userEvent.click(await screen.findByRole('option', { name: option })); };
    await pick(/Framework/, 'KPI');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Title/ }), 'Grow the company');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Weight/ }), '100');
    await pick(/Target direction/, 'No figure: a percentage of completion');
  };

  it('shows the real tree with the unit by its name to HR who takes no part in the round', async () => {
    at();
    const tree = await screen.findByRole('list', { name: 'Goal tree' });
    expect(within(tree).getByRole('link', { name: 'Grow the company' })).toBeTruthy();
    const unit = TREE.items.find((g) => g.level === 'unit' && g.orgUnitName) as (typeof TREE.items)[number];
    const card = within(tree).getByRole('link', { name: unit.title }).closest('.erp-perf-node') as HTMLElement;
    expect(within(card).getByText((unit.orgUnitName as { en: string }).en)).toBeTruthy();
  });

  it('makes a goal of the company, and one of a unit only once the unit is chosen', async () => {
    at();
    await userEvent.click(await screen.findByRole('button', { name: 'Add goal' }));
    let dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Goal for/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Person', 'Company', 'Unit']);
    await userEvent.click(screen.getByRole('option', { name: 'Company' }));
    await fill(dialog);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals', body: { cycleId: HR_ROUND.cycleId, companyGoal: true, title: 'Grow the company' } }));
    expect(posts()[0]?.body).not.toHaveProperty('orgUnitId');
    expect(posts()[0]?.body).not.toHaveProperty('ownerEmploymentId');

    cleanup(); at();
    await userEvent.click(await screen.findByRole('button', { name: 'Add goal' }));
    dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: /Goal for/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Unit' }));
    await fill(dialog);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    expect(posts()).toHaveLength(0);
    await userEvent.click(within(dialog).getByRole('button', { name: /Unit the goal belongs to/ }));
    await userEvent.click(await screen.findByRole('option', { name: /Production/ }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Add goal' }));
    await waitFor(() => expect(posts()[0]).toMatchObject({ body: { orgUnitId: 'u1' } }));
  });

  it('offers no such goal where the server names no level, and none without the right', async () => {
    at({ ...HR_ROUND, goalLevels: [] });
    await screen.findByRole('list', { name: 'Goal tree' });
    expect(screen.queryByRole('button', { name: 'Add goal' })).toBeNull();
    cleanup(); at(HR_ROUND, READ);
    await screen.findByRole('list', { name: 'Goal tree' });
    expect(screen.queryByRole('button', { name: 'Add goal' })).toBeNull();
  });
});

describe('FR-HRM-PRF-02 the goal tree', () => {
  const items = [
    goal({ id: 'co', title: 'Grow the company', level: 'company', ownerEmploymentId: null, ownerNo: null, ownerName: null, weight: 1, status: 'in_progress', children: 1 }),
    goal({ id: 'un', title: 'Grow sales', level: 'unit', parentGoalId: 'co', ownerEmploymentId: null, ownerNo: null, ownerName: null, weight: 0.5, status: 'agreed', children: 2 }),
    goal({ id: 'p1', title: 'Win accounts', parentGoalId: 'un', weight: 0.3, progress: 0.2, ownerNo: 'E-2', ownerName: 'Sana Colleague' }),
    goal({ id: 'p2', title: 'Keep accounts', parentGoalId: 'un', weight: 0.2, progress: null, ownerNo: 'E-3', ownerName: 'Zain Team', status: 'draft', waiting: true }),
  ];
  const at = (permissions = MANAGE, tree: unknown[] = items, extra?: (m: string, u: string) => Response | undefined, locale: 'en' | 'ur' = 'en') => {
    serve((m, u) => {
      const own = extra?.(m, u);
      if (own) return own;
      if (u === '/api/hrm/performance/my') return json(MY);
      if (u === '/api/hrm/performance/cycles/cy1/goal-tree') return json({ items: tree });
      if (u.startsWith('/api/hrm/employee-list')) return json({ items: [{ id: 'e2', employeeNo: 'E-2', status: 'active', companyId: 'c' }, { id: 'e3', employeeNo: 'E-3', status: 'active', companyId: 'c' }, { id: 'e5', employeeNo: 'E-5', status: 'active', companyId: 'c' }] });
      return json({});
    });
    show(<GoalTreeScreen />, shell(permissions), '/performance/tree', locale);
  };

  it('shows a loading state first', () => {
    serve(never);
    show(<GoalTreeScreen />, shell(READ));
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
  });

  it('builds the tree from the flat list: roots and their children are shown, deeper levels are expandable', async () => {
    at();
    const tree = await screen.findByRole('list', { name: 'Goal tree' });
    expect(within(tree).getByRole('link', { name: 'Grow the company' })).toBeTruthy();
    expect(within(tree).getByRole('link', { name: 'Grow sales' })).toBeTruthy();
    expect(within(tree).queryByRole('link', { name: 'Win accounts' })).toBeNull();
    const user = userEvent.setup();
    await user.click(within(tree).getByRole('button', { name: 'Show the sub-goals of Grow sales' }));
    expect(within(tree).getByRole('link', { name: 'Win accounts' })).toBeTruthy();
    expect(within(tree).getByRole('link', { name: 'Keep accounts' })).toBeTruthy();
    expect(within(tree).getByText('Waiting for approval')).toBeTruthy();
    expect(within(tree).getAllByText('Company').length).toBeGreaterThanOrEqual(1);
    const collapse = within(tree).getByRole('button', { name: 'Hide the sub-goals of Grow sales' });
    expect(collapse.getAttribute('aria-expanded')).toBe('true');
    await user.click(collapse);
    expect(within(tree).queryByRole('link', { name: 'Win accounts' })).toBeNull();
  });

  it('offers Cascade only for an agreed or running goal to a person who manages goals', async () => {
    at();
    const tree = await screen.findByRole('list', { name: 'Goal tree' });
    expect(within(tree).getByRole('button', { name: 'Cascade Grow the company' })).toBeTruthy();
    expect(within(tree).getByRole('button', { name: 'Cascade Grow sales' })).toBeTruthy();
    cleanup();
    at(READ);
    const readOnly = await screen.findByRole('list', { name: 'Goal tree' });
    expect(within(readOnly).queryByRole('button', { name: /^Cascade/ })).toBeNull();
  });

  it('keeps Save disabled until the sub-goal weights add up to exactly the parent weight, counted without float error', async () => {
    at(MANAGE, [goal({ id: 'co', title: 'Grow sales', weight: 0.3, status: 'agreed', ownerNo: null, ownerName: null, ownerEmploymentId: null, level: 'unit' })]);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Cascade Grow sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Cascade: Grow sales' });
    expect(within(dialog).getByText(/must add up to exactly 30%/)).toBeTruthy();
    expect(within(dialog).getByText(/replaces the earlier sub-goals/)).toBeTruthy();
    const save = within(dialog).getByRole('button', { name: 'Save sub-goals' });
    expect(save.hasAttribute('disabled')).toBe(true);
    const fill = async (n: number, title: string, weight: string, ownerNo: string) => {
      const row = within(dialog).getByRole('group', { name: `Sub-goal ${n}` });
      await user.type(within(row).getByRole('combobox', { name: /^Employee/ }), ownerNo);
      await user.click(await screen.findByRole('option', { name: ownerNo }, { timeout: 3000 }));
      await user.type(within(row).getByRole('textbox', { name: /^Title/ }), title);
      await user.type(within(row).getByRole('textbox', { name: /^Weight/ }), weight);
      await user.click(within(row).getByRole('button', { name: /Target direction/ }));
      await user.click(await screen.findByRole('option', { name: /No figure/ }));
    };
    await fill(1, 'First', '10', 'E-2');
    expect(within(dialog).getByText(/Weights add up to 10% of 30%/)).toBeTruthy();
    expect(save.hasAttribute('disabled')).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: 'Add a sub-goal' }));
    await fill(2, 'Second', '20', 'E-3');
    expect(within(dialog).getByText(/Weights add up to 30% of 30%/)).toBeTruthy();
    expect(within(dialog).getByText(/This is exact\./)).toBeTruthy();
    expect(save.hasAttribute('disabled')).toBe(false);
    // 10 + 19.99 is not 30: a fraction of a percent off keeps Save disabled
    const second = within(dialog).getByRole('group', { name: 'Sub-goal 2' });
    await user.clear(within(second).getByRole('textbox', { name: /^Weight/ }));
    await user.type(within(second).getByRole('textbox', { name: /^Weight/ }), '19.99');
    expect(save.hasAttribute('disabled')).toBe(true);
    expect(within(dialog).getByText(/exactly the parent's weight/)).toBeTruthy();
  });

  it('sends the sub-goals as fractions that add up exactly, and shows the server answer when it refuses', async () => {
    let refuse = true;
    at(MANAGE, [goal({ id: 'co', title: 'Grow sales', weight: 0.3, status: 'agreed', ownerNo: null, ownerName: null, ownerEmploymentId: null, level: 'unit' })], (m, u) => {
      if (m === 'POST' && u === '/api/hrm/performance/goals/co/cascade') return refuse ? problem('errors.hrm.performance.weights_mismatch', 422, { 'children[0].weight': ['errors.hrm.performance.weights_mismatch'] }) : json({}, 201);
      return undefined;
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Cascade Grow sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Cascade: Grow sales' });
    const row = within(dialog).getByRole('group', { name: 'Sub-goal 1' });
    await user.type(within(row).getByRole('combobox', { name: /^Employee/ }), 'E-2');
    await user.click(await screen.findByRole('option', { name: 'E-2' }, { timeout: 3000 }));
    await user.type(within(row).getByRole('textbox', { name: /^Title/ }), 'All of it');
    await user.type(within(row).getByRole('textbox', { name: /^Weight/ }), '30');
    await user.click(within(row).getByRole('button', { name: /Target direction/ }));
    await user.click(await screen.findByRole('option', { name: /No figure/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Save sub-goals' }));
    expect((await within(dialog).findAllByText('The weights of the sub-goals must add up to the weight of the goal above them.')).length).toBeGreaterThanOrEqual(2);
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/performance/goals/co/cascade', body: { children: [{ ownerEmploymentId: 'e2', title: 'All of it', weight: 0.3, target: { value: null, unit: null, direction: 'none' } }] } });
    refuse = false;
    await user.click(within(dialog).getByRole('button', { name: 'Save sub-goals' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(await screen.findByText('The sub-goals were saved.')).toBeTruthy();
  });

  it('starts the cascade from the sub-goals already in place and says it replaces them', async () => {
    at();
    const user = userEvent.setup();
    const tree = await screen.findByRole('list', { name: 'Goal tree' });
    await user.click(within(tree).getByRole('button', { name: 'Cascade Grow sales' }));
    const dialog = await screen.findByRole('dialog', { name: 'Cascade: Grow sales' });
    expect(within(dialog).getByText(/The 0 sub-goals|The 2 sub-goals now in place/)).toBeTruthy();
    expect(within(dialog).getByRole('group', { name: 'Sub-goal 2' })).toBeTruthy();
    expect((within(within(dialog).getByRole('group', { name: 'Sub-goal 1' })).getByRole('textbox', { name: /^Title/ }) as HTMLInputElement).value).toBe('Win accounts');
    expect(within(dialog).getByText(/Weights add up to 50% of 50%/)).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Save sub-goals' }).hasAttribute('disabled')).toBe(false);
  });

  it('shows the empty, error and denied states', async () => {
    at(MANAGE, []);
    expect(await screen.findByText('No goals in this cycle')).toBeTruthy();
    cleanup();
    serve((_m, u) => (u === '/api/hrm/performance/my' ? json(MY) : problem('errors.generic', 500)));
    show(<GoalTreeScreen />, shell(READ));
    expect(await screen.findByText('The goal tree could not be loaded.')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    show(<GoalTreeScreen />, shell([]));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    at(MANAGE, items, undefined, 'ur');
    expect(await screen.findByRole('list', { name: 'اہداف کا شجرہ' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Grow sales کیسکیڈ کریں' })).toBeTruthy();
  });
});
