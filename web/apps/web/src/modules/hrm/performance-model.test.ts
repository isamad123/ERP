// The pure rules of the performance screens (slice S1.49a; FR-HRM-PRF-01, FR-HRM-PRF-02): percent and fraction without float error, the weight sum in scaled integers, the order of the phase dates,
// the checks before the server is asked, the bodies sent, status words, the tree and the cascade rows.
import { describe, expect, it } from 'vitest';
import {
  CYCLE_CHIP, GOAL_CHIP, GOAL_STATUSES, CYCLE_STATUSES, blankCascadeRow, buildTree, canCascade, canEditDraft, canNewVersion, canRecordProgress, cascadeBody, cascadeReady, checkCascadeRow, checkCycle,
  checkGoal, checkProgress, cycleActions, cycleBody, cycleDraftOf, cycleFieldOf, cycleFieldOpen, emptyCycle, emptyGoal, fractionToPercent, goalBody, goalDraftOf, goalFieldOf, groupByOwner, idAfter,
  percentToFraction, phaseOrderProblem, pickCycle, progressBody, ruleOf, sumUnits, unitsToPercent, versionBody, weightMayChange, weightSum, weightUnits, emptyProgress,
} from './performance-model';
import type { Goal } from '../../api/performance';
import { cycle, goal, PHASES } from './performance-test-kit';

describe('FR-HRM-PRF-02 percent and fraction', () => {
  it('turns a typed percent into the fraction the server keeps, exactly', () => {
    expect(percentToFraction('35')).toBe(0.35);
    expect(percentToFraction('12.5')).toBe(0.125);
    expect(percentToFraction('100')).toBe(1);
    expect(percentToFraction('0')).toBe(0);
    expect(percentToFraction('5.25')).toBe(0.0525);
    expect(percentToFraction(' 7 ')).toBe(0.07);
  });
  it('refuses a percent that is not from 0 to 100', () => {
    for (const bad of ['', 'abc', '-1', '100.5', '101', '1,5', '12.34567']) expect(percentToFraction(bad)).toBeNull();
  });
  it('shows a fraction as a percent without trailing zeros', () => {
    expect(fractionToPercent(0.35)).toBe('35');
    expect(fractionToPercent(0.125)).toBe('12.5');
    expect(fractionToPercent(1)).toBe('100');
    expect(fractionToPercent(0)).toBe('0');
    expect(fractionToPercent(0.005)).toBe('0.5');
    expect(fractionToPercent(0.1 + 0.2)).toBe('30');
    expect(fractionToPercent(null)).toBe('');
  });
  it('round-trips the percents a person types', () => {
    for (const p of ['0', '1', '33.33', '66.67', '12.5', '99.99', '100']) expect(fractionToPercent(percentToFraction(p))).toBe(p);
  });
});

describe('FR-HRM-PRF-02 the weight sum of a cascade, in integers scaled by 1,000,000', () => {
  it('counts a weight as a whole number of millionths', () => {
    expect(weightUnits(0.4)).toBe(400000);
    expect(weightUnits(0.1)).toBe(100000);
    expect(weightUnits(0.3333)).toBe(333300);
  });
  it('adds weights that a float would get wrong: 0.1 + 0.2 is exactly 0.3', () => {
    expect(0.1 + 0.2).not.toBe(0.3);
    expect(sumUnits([0.1, 0.2])).toBe(weightUnits(0.3));
    expect(weightSum(0.3, [0.1, 0.2]).exact).toBe(true);
  });
  it('is exact for thirds only when they add up to the parent', () => {
    expect(weightSum(1, [0.3333, 0.3333, 0.3334]).exact).toBe(true);
    const off = weightSum(1, [0.3333, 0.3333, 0.3333]);
    expect(off.exact).toBe(false);
    expect(off.difference).toBe(-100);
  });
  it('treats a row with no valid weight as zero and shows the sum as a percent', () => {
    const s = weightSum(0.4, [0.25, null]);
    expect(s).toEqual({ sum: 250000, parent: 400000, exact: false, difference: -150000 });
    expect(unitsToPercent(s.sum)).toBe('25');
    expect(unitsToPercent(s.parent)).toBe('40');
  });
});

describe('FR-HRM-PRF-01 the order of the phase dates', () => {
  it('accepts dates that follow the phase order, equal dates included', () => {
    expect(phaseOrderProblem(PHASES)).toBeNull();
    expect(phaseOrderProblem({ ...PHASES, self_review: PHASES.goal_setting })).toBeNull();
  });
  it('names the first phase that is before the one that precedes it', () => {
    expect(phaseOrderProblem({ ...PHASES, manager_review: '2026-10-01' })).toEqual(['self_review', 'manager_review']);
    expect(phaseOrderProblem({ ...PHASES, sign_off: '2026-01-01' })).toEqual(['calibration_input', 'sign_off']);
  });
  it('leaves empty or impossible dates to the required check', () => {
    expect(phaseOrderProblem({ ...PHASES, self_review: '' })).toBeNull();
    expect(phaseOrderProblem({ ...PHASES, self_review: '2026-02-30' })).toBeNull();
  });
});

describe('FR-HRM-PRF-01 the cycle form', () => {
  const full = { ...emptyCycle('c1'), name: ' Annual ', cycleType: 'annual' as const, periodStart: '2026-01-01', periodEnd: '2026-12-31', formId: 'f1', reviewTypes: ['self' as const], phases: { ...PHASES } };
  it('accepts a complete draft and sends only what a draft may send', () => {
    expect(checkCycle(full)).toEqual({});
    expect(cycleBody(full, null)).toEqual({
      companyId: 'c1', name: 'Annual', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', formId: 'f1', eligibilityRule: { conditions: [] }, phases: PHASES, reviewTypes: ['self'],
    });
    expect(cycleBody(full, 'draft', 7)).not.toHaveProperty('companyId');
    expect(cycleBody(full, 'draft', 7).rowVersion).toBe(7);
  });
  it('asks for every required field and for phase dates in order', () => {
    const e = checkCycle({ ...emptyCycle(''), phases: { ...PHASES, manager_review: '2026-10-01' } });
    expect(Object.keys(e).sort()).toEqual(['company', 'cycleType', 'formId', 'manager_review', 'name', 'periodEnd', 'periodStart', 'reviewTypes'].sort());
    expect(e.manager_review).toBe('perf.err.phaseOrder');
    expect(checkCycle({ ...full, periodEnd: '2025-12-31' }).periodEnd).toBe('perf.err.periodOrder');
  });
  it('lets an open cycle change only its name and deadlines, and a closed one nothing', () => {
    expect(cycleBody(full, 'in_progress', 2)).toEqual({ name: 'Annual', phases: PHASES, rowVersion: 2 });
    expect(checkCycle({ ...emptyCycle(''), name: 'x', phases: { ...PHASES } }, 'in_progress')).toEqual({});
    expect(cycleFieldOpen('draft', 'other')).toBe(true);
    expect(cycleFieldOpen(null, 'other')).toBe(true);
    expect(cycleFieldOpen('goal_setting', 'other')).toBe(false);
    expect(cycleFieldOpen('goal_setting', 'name')).toBe(true);
    expect(cycleFieldOpen('reviewing', 'phases')).toBe(true);
    expect(cycleFieldOpen('closed', 'name')).toBe(false);
    expect(cycleFieldOpen('closed', 'phases')).toBe(false);
  });
  it('offers the actions of each state: open for a draft, advance and close while running, none once closed', () => {
    expect(cycleActions('draft')).toEqual(['open']);
    expect(cycleActions('goal_setting')).toEqual(['advance', 'close']);
    expect(cycleActions('in_progress')).toEqual(['advance', 'close']);
    expect(cycleActions('reviewing')).toEqual(['close']);
    expect(cycleActions('closed')).toEqual([]);
  });
  it('reads a cycle back into the form and writes the eligibility rule with "with sub-units" only for a unit', () => {
    const c = cycle({ eligibilityRule: { conditions: [{ attribute: 'unit', operator: 'in', values: ['u1'], subUnits: true }, { attribute: 'grade', operator: 'not_in', values: ['g1'] }] } });
    const d = cycleDraftOf(c);
    expect(d.conditions).toEqual([{ attribute: 'unit', field: '', operator: 'in', values: ['u1'], subUnits: true }, { attribute: 'grade', field: '', operator: 'not_in', values: ['g1'], subUnits: false }]);
    expect(ruleOf(d.conditions)).toEqual(c.eligibilityRule);
    expect(ruleOf([{ attribute: 'grade', field: '', operator: 'in', values: ['g'], subUnits: true }]).conditions[0]).not.toHaveProperty('subUnits');
  });
  it('R-3198 a value the server left out is not asked for and not sent, one by one and all together', () => {
    const whole = goal();
    const cuts: [string, Goal][] = (['title', 'weight', 'dueDate', 'description', 'perspective'] as const).map((k) => [k, { ...whole, [k]: undefined } as unknown as Goal]);
    cuts.push(['target', { ...whole, target: {} } as unknown as Goal]);
    cuts.push(['all', { ...whole, title: undefined, weight: undefined, dueDate: undefined, description: undefined, perspective: undefined, target: {} } as unknown as Goal]);
    for (const [name, g] of cuts) {
      const d = goalDraftOf(g);
      expect(checkGoal(d, { was: g }), name).toEqual({});
      expect(versionBody(d, g), name).toEqual({});
      const sent = goalBody(d, { rowVersion: 1, was: g });
      if (name !== 'all') expect(sent, name).not.toHaveProperty(name);
      else expect(Object.keys(sent).filter((k) => ['title', 'weight', 'target', 'dueDate', 'description', 'perspective'].includes(k))).toEqual([]);
    }
  });
  it('maps the server field names to the form fields', () => {
    expect(cycleFieldOf('phases.sign_off')).toBe('sign_off');
    expect(cycleFieldOf('periodEnd')).toBe('periodEnd');
    expect(cycleFieldOf('companyId')).toBe('company');
    expect(cycleFieldOf('unknown')).toBeNull();
  });
});

describe('FR-HRM-PRF-02 the goal form', () => {
  const full = { ...emptyGoal(), framework: 'kpi' as const, title: ' Raise sales ', weight: '40', direction: 'higher' as const, targetValue: '100', unit: 'orders' };
  it('accepts a complete goal and sends fractions and numbers', () => {
    expect(checkGoal(full)).toEqual({});
    expect(goalBody(full, { cycleId: 'cy1' })).toEqual({ cycleId: 'cy1', framework: 'kpi', title: 'Raise sales', weight: 0.4, target: { value: 100, unit: 'orders', direction: 'higher' } });
  });
  it('requires the starting figure for a lower-is-better target and a target value for a figure', () => {
    const low = { ...full, direction: 'lower' as const };
    expect(checkGoal(low).start).toBe('perf.err.start');
    expect(checkGoal({ ...low, start: '50' })).toEqual({});
    expect(checkGoal({ ...full, targetValue: '' }).targetValue).toBe('perf.err.targetValue');
    expect(checkGoal({ ...full, direction: 'none', targetValue: '' })).toEqual({});
    expect(goalBody({ ...full, direction: 'none' }).target).toEqual({ value: null, unit: null, direction: 'none' });
  });
  it('checks title, framework, weight, direction, owner and due date', () => {
    const e = checkGoal({ ...emptyGoal(), dueDate: '2026-13-01' }, { needsOwner: true });
    expect(Object.keys(e).sort()).toEqual(['direction', 'dueDate', 'framework', 'owner', 'title', 'weight']);
    expect(checkGoal({ ...full, weight: '0' }).weight).toBe('perf.err.weight');
    expect(checkGoal({ ...full, weight: '' }, { weightLocked: true }).weight).toBeUndefined();
  });
  it('sends the owner for a goal made for someone, the perspective only for a scorecard, and the row version on a change', () => {
    expect(goalBody({ ...full, ownerEmploymentId: 'e2' }, { owner: true })).toHaveProperty('ownerEmploymentId', 'e2');
    expect(goalBody({ ...full, ownerEmploymentId: 'e2' })).not.toHaveProperty('ownerEmploymentId');
    expect(goalBody({ ...full, perspective: 'Customer' })).not.toHaveProperty('perspective');
    expect(goalBody({ ...full, framework: 'scorecard', perspective: 'Customer' }).perspective).toBe('Customer');
    expect(goalBody(full, { rowVersion: 3 }).rowVersion).toBe(3);
  });
  it('reads a goal back into the form with its weight as a percent', () => {
    const d = goalDraftOf(goal());
    expect(d).toMatchObject({ framework: 'kpi', title: 'Raise sales', weight: '40', targetValue: '100', unit: 'orders', direction: 'higher', start: '10', dueDate: '2026-12-01' });
  });
  it('a new version carries only what changed, and the weight only for a goal without a parent or sub-goals', () => {
    const g = goal();
    const d = goalDraftOf(g);
    expect(versionBody(d, g)).toEqual({});
    expect(versionBody({ ...d, title: 'Raise sales a lot', weight: '50' }, g)).toEqual({ title: 'Raise sales a lot', weight: 0.5 });
    expect(versionBody({ ...d, targetValue: '120' }, g)).toEqual({ target: { value: 120, unit: 'orders', direction: 'higher', start: 10 } });
    const child = goal({ parentGoalId: 'g0' });
    expect(weightMayChange(child)).toBe(false);
    expect(versionBody({ ...goalDraftOf(child), weight: '50' }, child)).toEqual({});
    expect(weightMayChange(goal({ children: 2 }))).toBe(false);
    expect(weightMayChange(goal())).toBe(true);
  });
  it('maps the server field names to the form fields', () => {
    expect(goalFieldOf('weight')).toBe('weight');
    expect(goalFieldOf('target.value')).toBe('targetValue');
    expect(goalFieldOf('ownerEmploymentId')).toBe('owner');
    expect(goalFieldOf('nothing')).toBeNull();
  });
});

describe('FR-HRM-PRF-02 progress and the actions of a goal', () => {
  it('takes the actual figure for a numeric target and the percentage for a goal without one', () => {
    expect(checkProgress(emptyProgress(), 'higher')).toEqual({ actual: 'perf.err.actual' });
    expect(checkProgress(emptyProgress(), 'none')).toEqual({ percent: 'perf.err.percent' });
    expect(checkProgress({ ...emptyProgress(), percent: '101' }, 'none')).toEqual({ percent: 'perf.err.percent' });
    expect(progressBody({ ...emptyProgress(), actual: '42.5', comment: ' on track ', fileIds: ['f1'] }, 'higher')).toEqual({ actual: 42.5, comment: 'on track', fileIds: ['f1'] });
    expect(progressBody({ ...emptyProgress(), percent: '60' }, 'none')).toEqual({ progress: 0.6 });
  });
  it('offers each action only in the states it belongs to', () => {
    expect(canEditDraft(goal({ status: 'draft' }))).toBe(true);
    expect(canEditDraft(goal({ status: 'draft', waiting: true }))).toBe(false);
    expect(canRecordProgress(goal({ status: 'agreed' }))).toBe(true);
    expect(canRecordProgress(goal({ status: 'draft' }))).toBe(false);
    expect(canRecordProgress(goal({ status: 'achieved' }))).toBe(false);
    expect(canNewVersion(goal({ status: 'in_progress' }))).toBe(true);
    expect(canNewVersion(goal({ status: 'in_progress', pendingVersionId: 'v2' }))).toBe(false);
    expect(canCascade(goal({ status: 'agreed' }), true)).toBe(true);
    expect(canCascade(goal({ status: 'agreed' }), false)).toBe(false);
    expect(canCascade(goal({ status: 'draft' }), true)).toBe(false);
  });
  it('has a status chip for every state of a cycle and of a goal', () => {
    for (const s of CYCLE_STATUSES) expect(CYCLE_CHIP[s]).toBeTruthy();
    for (const s of GOAL_STATUSES) expect(GOAL_CHIP[s]).toBeTruthy();
  });
});

describe('FR-HRM-PRF-02 the tree and the cascade rows', () => {
  const items = [
    goal({ id: 'a', title: 'Company', level: 'company', parentGoalId: null }),
    goal({ id: 'b', title: 'Unit', level: 'unit', parentGoalId: 'a' }),
    goal({ id: 'c', title: 'Person', parentGoalId: 'b' }),
    goal({ id: 'd', title: 'Other person', parentGoalId: 'b' }),
    goal({ id: 'e', title: 'Orphan', parentGoalId: 'missing' }),
  ];
  it('builds a forest from the flat list; a goal whose parent is absent is a root', () => {
    const roots = buildTree(items);
    expect(roots.map((r) => r.goal.id)).toEqual(['a', 'e']);
    expect(roots[0]?.children[0]?.children.map((c) => c.goal.id)).toEqual(['c', 'd']);
  });
  it('does not loop on a goal that names itself as its parent', () => {
    expect(buildTree([goal({ id: 'x', parentGoalId: 'x' })]).map((r) => r.goal.id)).toEqual(['x']);
  });
  it('is ready only when every row is valid and the weights add up to exactly the parent', () => {
    const parent = goal({ weight: 0.3 });
    const row = (weight: string) => ({ ...blankCascadeRow(parent), ownerEmploymentId: 'e2', title: 'Sub', weight, direction: 'none' as const });
    expect(cascadeReady(parent, [])).toBe(false);
    expect(cascadeReady(parent, [row('10'), row('20')])).toBe(true);
    expect(cascadeReady(parent, [row('10'), row('19.99')])).toBe(false);
    expect(cascadeReady(parent, [row('10'), row('20'), row('5')])).toBe(false);
    expect(cascadeReady(parent, [row('10'), { ...row('20'), title: '' }])).toBe(false);
  });
  it('checks a row and writes the body for a person or a unit', () => {
    const parent = goal({ target: { value: 100, unit: 'orders', direction: 'higher' } });
    const blank = blankCascadeRow(parent);
    expect(blank.direction).toBe('higher');
    expect(Object.keys(checkCascadeRow(blank)).sort()).toEqual(['owner', 'targetValue', 'title', 'weight']);
    const body = cascadeBody([
      { ...blank, ownerEmploymentId: 'e2', title: ' A ', weight: '10', targetValue: '60' },
      { ...blankCascadeRow(), kind: 'unit', orgUnitId: 'u1', title: 'B', weight: '20', direction: 'none', dueDate: '2026-11-01' },
    ]);
    expect(body).toEqual([
      { ownerEmploymentId: 'e2', title: 'A', weight: 0.1, target: { value: 60, unit: 'orders', direction: 'higher' } },
      { orgUnitId: 'u1', title: 'B', weight: 0.2, target: { value: null, unit: null, direction: 'none' }, dueDate: '2026-11-01' },
    ]);
  });
  it('groups the team goals by owner in order of first appearance', () => {
    const groups = groupByOwner([goal({ id: '1', ownerEmploymentId: 'e1' }), goal({ id: '2', ownerEmploymentId: 'e2', ownerNo: 'E-2', ownerName: 'Sana' }), goal({ id: '3', ownerEmploymentId: 'e1' })]);
    expect(groups.map((g) => [g.key, g.goals.length])).toEqual([['e1', 2], ['e2', 1]]);
    expect(groups[1]?.label).toBe('E-2 Sana');
  });
  it('picks the chosen cycle, else the first that is not closed, else the first', () => {
    const list = [{ cycleId: 'a', status: 'closed' as const }, { cycleId: 'b', status: 'in_progress' as const }];
    expect(pickCycle(list, 'a')?.cycleId).toBe('a');
    expect(pickCycle(list, '')?.cycleId).toBe('b');
    expect(pickCycle([list[0] as (typeof list)[number]], '')?.cycleId).toBe('a');
    expect(pickCycle(undefined, '')).toBeUndefined();
  });
  it('reads the id after the screen path of a link', () => {
    expect(idAfter('/performance/goals/abc', '/performance/goals')).toBe('abc');
    expect(idAfter('/performance/goals', '/performance/goals')).toBe('');
  });
});
