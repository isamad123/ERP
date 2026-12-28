// The pure rules of the performance screens (slice S1.49a; FR-HRM-PRF-01, FR-HRM-PRF-02): fractions on the wire and percents on screen without floating-point error, the weight sum of a cascade in
// integers scaled by 1,000,000, the order of a cycle's phase dates, the checks each form makes before it asks the server (the server checks again), the bodies that are sent, the goal tree built
// from the flat list, and which actions a goal in a given state offers.
import type {
  CascadeChild, Cycle, CycleBody, CycleStatus, CycleType, Direction, EligibilityRule, Framework, Goal, GoalBody, GoalStatus, GoalTarget, PhaseKey, Phases, ProgressBody, ReviewType, RuleAttribute,
  RuleCondition, RuleOperator,
} from '../../api/performance';

export const CYCLE_TYPES: readonly CycleType[] = ['annual', 'half_yearly', 'quarterly', 'continuous'];
export const REVIEW_TYPES: readonly ReviewType[] = ['self', 'manager', 'skip_level', 'peer', '360'];
export const PHASE_KEYS: readonly PhaseKey[] = ['goal_setting', 'self_review', 'manager_review', 'calibration_input', 'sign_off'];
export const FRAMEWORKS: readonly Framework[] = ['kpi', 'okr', 'scorecard'];
export const DIRECTIONS: readonly Direction[] = ['higher', 'lower', 'none'];
export const CYCLE_STATUSES: readonly CycleStatus[] = ['draft', 'goal_setting', 'in_progress', 'reviewing', 'closed'];
export const GOAL_STATUSES: readonly GoalStatus[] = ['draft', 'agreed', 'in_progress', 'achieved', 'partially_achieved', 'missed', 'cancelled'];
export const RULE_ATTRIBUTES: readonly RuleAttribute[] = ['unit', 'grade', 'employee_type', 'branch', 'location'];
export const DATE = /^\d{4}-\d{2}-\d{2}$/;
export const SCALE = 1_000_000;

export type Chip = 'draft' | 'active' | 'pending' | 'approved' | 'rejected' | 'inactive' | 'info' | 'blocked';
export const CYCLE_CHIP: Record<CycleStatus, Chip> = { draft: 'draft', goal_setting: 'active', in_progress: 'active', reviewing: 'pending', closed: 'inactive' };
export const GOAL_CHIP: Record<GoalStatus, Chip> = { draft: 'draft', agreed: 'approved', in_progress: 'active', achieved: 'approved', partially_achieved: 'info', missed: 'rejected', cancelled: 'inactive' };
export const PARTICIPANT_CHIP: Record<string, Chip> = { not_started: 'draft', goals_set: 'active', self_review: 'active', manager_review: 'pending', signed_off: 'approved', excluded: 'inactive' };

export const isOneOf = <T extends string>(list: readonly T[], value: string): value is T => (list as readonly string[]).includes(value);

// ------------------------------------------------------------------------------------------------------------------ percent and fractions

/** "35" or "12.5" (percent, at most two places) as the fraction the server keeps (0.35, 0.125); null when it is not a percent from 0 to 100. Done on the digits, never by dividing a float. */
export function percentToFraction(text: string): number | null {
  const t = text.trim();
  if (!/^\d{1,3}(\.\d{1,4})?$/.test(t)) return null;
  const [i = '0', f = ''] = t.split('.');
  if (Number(i) > 100 || (Number(i) === 100 && Number(f || '0') > 0)) return null;
  const digits = `${i.padStart(3, '0')}${f}`; // hundreds, tens, units, then the places
  const whole = digits.slice(0, 1);
  const frac = digits.slice(1).replace(/0+$/, '');
  return Number(frac ? `${whole}.${frac}` : whole);
}

/** A fraction (0.35) as the percent text shown and typed ("35"); empty for null. Up to four places, trailing zeros dropped. */
export function fractionToPercent(fraction: number | null | undefined): string {
  if (fraction === null || fraction === undefined || Number.isNaN(fraction)) return '';
  const [i = '0', f = ''] = fraction.toFixed(6).split('.');
  const digits = `${i}${f}`.replace(/^0+(?=\d)/, '');
  const padded = digits.padStart(5, '0');
  const whole = padded.slice(0, padded.length - 4).replace(/^0+(?=\d)/, ''); // percent = fraction x 100: four places of the fraction become two
  const frac = padded.slice(padded.length - 4).replace(/0+$/, '');
  return frac ? `${whole}.${frac}` : whole;
}

/** The integer a weight (fraction) counts as when added: the fraction times 1,000,000, rounded. */
export const weightUnits = (fraction: number): number => Math.round(fraction * SCALE);
export const sumUnits = (fractions: readonly number[]): number => fractions.reduce((sum, w) => sum + weightUnits(w), 0);

export interface WeightSum { sum: number; parent: number; exact: boolean; difference: number }
/** The running sum of the sub-goals' weights against the parent's weight, in scaled integers (difference is sum minus parent). */
export function weightSum(parent: number, children: readonly (number | null)[]): WeightSum {
  const sum = children.reduce<number>((total, w) => total + (w === null ? 0 : weightUnits(w)), 0);
  const p = weightUnits(parent);
  return { sum, parent: p, exact: sum === p, difference: sum - p };
}

/** A scaled integer (units of one millionth of the whole) as the percent text ("12.5"). */
export function unitsToPercent(units: number): string {
  return fractionToPercent(units / SCALE);
}

// ------------------------------------------------------------------------------------------------------------------ decimals and dates

export const NUMBER = /^-?\d{1,13}(\.\d{1,4})?$/;
export const isNumberText = (text: string): boolean => NUMBER.test(text.trim());
/** A typed figure as a number for the wire (digits are validated before; no more than four places, so the number is the digits typed). */
export const figure = (text: string): number | null => (isNumberText(text) ? Number(text.trim()) : null);
export const figureText = (value: number | null | undefined): string => (value === null || value === undefined ? '' : String(value));
export const validDate = (text: string): boolean => {
  if (!DATE.test(text)) return false;
  const [y, m, d] = text.split('-').map(Number) as [number, number, number];
  const at = new Date(Date.UTC(y, m - 1, d));
  return at.getUTCFullYear() === y && at.getUTCMonth() === m - 1 && at.getUTCDate() === d;
};

/** The first two phases whose dates are out of order (a later phase before an earlier one), or null when the dates follow the order. Empty dates are left to the required check. */
export function phaseOrderProblem(phases: Partial<Phases>): [PhaseKey, PhaseKey] | null {
  let previous: PhaseKey | null = null;
  for (const key of PHASE_KEYS) {
    const date = phases[key] ?? '';
    if (!validDate(date)) continue;
    if (previous !== null && date < (phases[previous] ?? '')) return [previous, key];
    previous = key;
  }
  return null;
}

// ------------------------------------------------------------------------------------------------------------------ the cycle form

export interface ConditionDraft { attribute: RuleAttribute; field: string; operator: RuleOperator; values: string[]; subUnits: boolean }
export interface CycleDraft {
  companyId: string; name: string; cycleType: CycleType | ''; periodStart: string; periodEnd: string; formId: string; reviewTypes: ReviewType[]; phases: Record<PhaseKey, string>; conditions: ConditionDraft[];
}
export type CycleField = 'company' | 'name' | 'cycleType' | 'periodStart' | 'periodEnd' | 'formId' | 'reviewTypes' | 'phases' | PhaseKey;
export type CycleErrors = Partial<Record<CycleField, string>>;

export const emptyPhases = (): Record<PhaseKey, string> => ({ goal_setting: '', self_review: '', manager_review: '', calibration_input: '', sign_off: '' });
export const emptyCycle = (companyId = ''): CycleDraft => ({ companyId, name: '', cycleType: '', periodStart: '', periodEnd: '', formId: '', reviewTypes: [], phases: emptyPhases(), conditions: [] });

export const conditionsOf = (rule: EligibilityRule | null | undefined): ConditionDraft[] =>
  (rule?.conditions ?? []).map((c) => ({ attribute: c.attribute, field: '', operator: c.operator, values: [...c.values], subUnits: !!c.subUnits }));

export function ruleOf(conditions: readonly ConditionDraft[]): EligibilityRule {
  return {
    conditions: conditions.map((c): RuleCondition => ({
      attribute: c.attribute, operator: c.operator, values: c.values.map(String), ...(c.attribute === 'unit' && c.subUnits ? { subUnits: true } : {}),
    })),
  };
}

export function cycleDraftOf(c: Cycle): CycleDraft {
  return {
    companyId: c.companyId, name: c.name, cycleType: c.cycleType, periodStart: c.periodStart, periodEnd: c.periodEnd, formId: c.formId ?? '', reviewTypes: [...c.reviewTypes],
    phases: { ...emptyPhases(), ...c.phases }, conditions: conditionsOf(c.eligibilityRule),
  };
}

export function checkCycle(d: CycleDraft, status: CycleStatus = 'draft'): CycleErrors {
  const e: CycleErrors = {};
  if (d.name.trim() === '') e.name = 'perf.err.name';
  if (status === 'draft') {
    if (!d.companyId) e.company = 'perf.err.company';
    if (!d.cycleType) e.cycleType = 'perf.err.cycleType';
    if (!validDate(d.periodStart)) e.periodStart = 'perf.err.periodStart';
    if (!validDate(d.periodEnd)) e.periodEnd = 'perf.err.periodEnd';
    else if (validDate(d.periodStart) && d.periodEnd < d.periodStart) e.periodEnd = 'perf.err.periodOrder';
    if (!d.formId) e.formId = 'perf.err.form';
    if (d.reviewTypes.length === 0) e.reviewTypes = 'perf.err.reviewTypes';
  }
  for (const key of PHASE_KEYS) if (!validDate(d.phases[key])) e[key] = 'perf.err.phaseDate';
  if (!PHASE_KEYS.some((k) => e[k])) {
    const bad = phaseOrderProblem(d.phases);
    if (bad) e[bad[1]] = 'perf.err.phaseOrder';
  }
  return e;
}

/** Whether a field of a cycle may still be changed: everything while it is a draft, the name and the five deadlines once it is open, nothing once it is closed. */
export function cycleFieldOpen(status: CycleStatus | null, field: 'name' | 'phases' | 'other'): boolean {
  if (status === null || status === 'draft') return true;
  if (status === 'closed') return false;
  return field === 'name' || field === 'phases';
}

export function cycleBody(d: CycleDraft, status: CycleStatus | null, rowVersion?: number): CycleBody {
  const phases = { ...d.phases } as Phases;
  const rv = rowVersion === undefined ? {} : { rowVersion };
  if (status !== null && status !== 'draft') return { name: d.name.trim(), phases, ...rv };
  return {
    ...(status === null ? { companyId: d.companyId } : {}), name: d.name.trim(), cycleType: d.cycleType as CycleType, periodStart: d.periodStart, periodEnd: d.periodEnd,
    formId: d.formId, eligibilityRule: ruleOf(d.conditions), phases, reviewTypes: [...d.reviewTypes], ...rv,
  };
}

/** The server's field names (`phases.sign_off`, `periodEnd`) as the form's fields. */
export function cycleFieldOf(name: string): CycleField | null {
  const last = name.split('.').pop() ?? name;
  const map: Record<string, CycleField> = {
    companyId: 'company', name: 'name', cycleType: 'cycleType', periodStart: 'periodStart', periodEnd: 'periodEnd', formId: 'formId', reviewTypes: 'reviewTypes', phases: 'phases',
    goal_setting: 'goal_setting', self_review: 'self_review', manager_review: 'manager_review', calibration_input: 'calibration_input', sign_off: 'sign_off',
  };
  return map[last] ?? null;
}

/** The next action a cycle in a state offers: draft opens, the others advance, a closed one none; close is offered while it is not closed. */
export function cycleActions(status: CycleStatus): ('open' | 'advance' | 'close')[] {
  if (status === 'draft') return ['open'];
  if (status === 'closed') return [];
  return status === 'reviewing' ? ['close'] : ['advance', 'close'];
}

// ------------------------------------------------------------------------------------------------------------------ the goal form

export interface GoalDraft {
  ownerEmploymentId: string; framework: Framework | ''; title: string; description: string; weight: string; targetValue: string; unit: string; direction: Direction | ''; start: string; dueDate: string; perspective: string;
}
export type GoalField = 'owner' | 'framework' | 'title' | 'weight' | 'targetValue' | 'direction' | 'start' | 'dueDate' | 'perspective' | 'description' | 'unit';
export type GoalErrors = Partial<Record<GoalField, string>>;

export const emptyGoal = (): GoalDraft => ({ ownerEmploymentId: '', framework: '', title: '', description: '', weight: '', targetValue: '', unit: '', direction: '', start: '', dueDate: '', perspective: '' });

export function goalDraftOf(g: Goal): GoalDraft {
  return {
    ownerEmploymentId: g.ownerEmploymentId ?? '', framework: g.framework, title: g.title ?? '', description: g.description ?? '', weight: fractionToPercent(g.weight), targetValue: figureText(g.target.value),
    unit: g.target.unit ?? '', direction: g.target.direction ?? '', start: figureText(g.target.start), dueDate: g.dueDate ?? '', perspective: g.perspective ?? '',
  };
}

/** What the server left out of the goal because the person may not read it (R-3198) and they left empty: it is not asked for and not sent, and the stored value stays. */
const leftOut = (d: GoalDraft, was: Goal | null | undefined) => ({
  title: !!was && (was.title as string | undefined) === undefined && d.title.trim() === '',
  weight: !!was && (was.weight as number | undefined) === undefined && d.weight.trim() === '',
  target: !!was && (was.target.direction as Direction | undefined) === undefined && d.direction === '',
});

export function checkGoal(d: GoalDraft, options: { needsOwner?: boolean; weightLocked?: boolean; was?: Goal | null } = {}): GoalErrors {
  const e: GoalErrors = {};
  const out = leftOut(d, options.was);
  if (options.needsOwner && !d.ownerEmploymentId) e.owner = 'perf.err.owner';
  if (!d.framework) e.framework = 'perf.err.framework';
  if (d.title.trim() === '' && !out.title) e.title = 'perf.err.title';
  if (!options.weightLocked && !out.weight) {
    const w = percentToFraction(d.weight);
    if (w === null || w <= 0) e.weight = 'perf.err.weight';
  }
  if (!d.direction && !out.target) e.direction = 'perf.err.direction';
  if (d.direction && d.direction !== 'none') {
    if (!isNumberText(d.targetValue)) e.targetValue = 'perf.err.targetValue';
    if (d.direction === 'lower' && !isNumberText(d.start)) e.start = 'perf.err.start';
  }
  if (d.direction === 'higher' && d.start.trim() !== '' && !isNumberText(d.start)) e.start = 'perf.err.startNumber';
  if (d.dueDate.trim() !== '' && !validDate(d.dueDate)) e.dueDate = 'perf.err.dueDate';
  return e;
}

export function targetOf(d: GoalDraft): GoalTarget {
  const direction = (d.direction || 'none') as Direction;
  const value = direction === 'none' ? null : figure(d.targetValue);
  const start = d.start.trim() === '' || direction === 'none' ? null : figure(d.start);
  return { value, unit: direction === 'none' || d.unit.trim() === '' ? null : d.unit.trim(), direction, ...(start === null ? {} : { start }) };
}

export function goalBody(d: GoalDraft, extra: { cycleId?: string; rowVersion?: number; owner?: boolean; was?: Goal } = {}): GoalBody {
  const out = leftOut(d, extra.was);
  return {
    ...(extra.cycleId ? { cycleId: extra.cycleId } : {}), ...(extra.owner && d.ownerEmploymentId ? { ownerEmploymentId: d.ownerEmploymentId } : {}), framework: d.framework as Framework, ...(out.title ? {} : { title: d.title.trim() }),
    ...(d.description.trim() ? { description: d.description.trim() } : {}), ...(out.weight ? {} : { weight: percentToFraction(d.weight) ?? 0 }), ...(out.target ? {} : { target: targetOf(d) }), ...(d.dueDate ? { dueDate: d.dueDate } : {}),
    ...(d.framework === 'scorecard' && d.perspective.trim() ? { perspective: d.perspective.trim() } : {}), ...(extra.rowVersion === undefined ? {} : { rowVersion: extra.rowVersion }),
  };
}

/** The body of a new version: only what changed against the goal in force (the weight only when the goal has no parent and no sub-goals). */
export function versionBody(d: GoalDraft, g: Goal): GoalBody {
  const body: GoalBody = {};
  const out = leftOut(d, g);
  if (d.title.trim() !== g.title && !out.title) body.title = d.title.trim();
  if (d.description.trim() !== (g.description ?? '')) body.description = d.description.trim();
  const weight = percentToFraction(d.weight);
  if (weightMayChange(g) && weight !== null && weightUnits(weight) !== weightUnits(g.weight)) body.weight = weight;
  const target = targetOf(d);
  if (!out.target && JSON.stringify(target) !== JSON.stringify({ value: g.target.value, unit: g.target.unit, direction: g.target.direction, ...(g.target.start === null || g.target.start === undefined ? {} : { start: g.target.start }) })) body.target = target;
  if (d.dueDate !== (g.dueDate ?? '')) body.dueDate = d.dueDate;
  if (d.framework === 'scorecard' && d.perspective.trim() !== (g.perspective ?? '')) body.perspective = d.perspective.trim();
  return body;
}

export const weightMayChange = (g: Pick<Goal, 'parentGoalId' | 'children'>): boolean => g.parentGoalId === null && g.children === 0;

export function goalFieldOf(name: string): GoalField | null {
  const last = name.split('.').pop() ?? name;
  const map: Record<string, GoalField> = {
    ownerEmploymentId: 'owner', framework: 'framework', title: 'title', weight: 'weight', value: 'targetValue', direction: 'direction', start: 'start', dueDate: 'dueDate', perspective: 'perspective',
    description: 'description', unit: 'unit', target: 'targetValue',
  };
  return map[last] ?? null;
}

export const isLive = (g: Pick<Goal, 'status'>): boolean => g.status === 'agreed' || g.status === 'in_progress';
export const canEditDraft = (g: Pick<Goal, 'status' | 'waiting'>): boolean => g.status === 'draft' && !g.waiting;
export const canRecordProgress = (g: Pick<Goal, 'status' | 'waiting'>): boolean => isLive(g);
export const canNewVersion = (g: Pick<Goal, 'status' | 'pendingVersionId'>): boolean => isLive(g) && g.pendingVersionId === null;
export const canCascade = (g: Pick<Goal, 'status' | 'level'>, manage: boolean): boolean => manage && isLive(g);

// ------------------------------------------------------------------------------------------------------------------ progress

export interface ProgressDraft { actual: string; percent: string; comment: string; fileIds: string[] }
export type ProgressErrors = Partial<Record<'actual' | 'percent', string>>;
export const emptyProgress = (): ProgressDraft => ({ actual: '', percent: '', comment: '', fileIds: [] });

export function checkProgress(d: ProgressDraft, direction: Direction): ProgressErrors {
  const e: ProgressErrors = {};
  if (direction === 'none') {
    if (percentToFraction(d.percent) === null) e.percent = 'perf.err.percent';
  } else if (!isNumberText(d.actual)) e.actual = 'perf.err.actual';
  return e;
}

export function progressBody(d: ProgressDraft, direction: Direction): ProgressBody {
  return {
    ...(direction === 'none' ? { progress: percentToFraction(d.percent) ?? 0 } : { actual: figure(d.actual) ?? 0 }), ...(d.comment.trim() ? { comment: d.comment.trim() } : {}),
    ...(d.fileIds.length ? { fileIds: d.fileIds } : {}),
  };
}

// ------------------------------------------------------------------------------------------------------------------ the tree and the cascade

export interface TreeNode { goal: Goal; children: TreeNode[] }

/** The flat list as a forest: a goal whose parent is not in the list is a root. Siblings keep the list's order. */
export function buildTree(items: readonly Goal[]): TreeNode[] {
  const nodes = new Map<string, TreeNode>(items.map((g) => [g.id, { goal: g, children: [] }]));
  const roots: TreeNode[] = [];
  for (const g of items) {
    const node = nodes.get(g.id) as TreeNode;
    const parent = g.parentGoalId ? nodes.get(g.parentGoalId) : undefined;
    if (parent && parent !== node) parent.children.push(node); else roots.push(node);
  }
  return roots;
}

export interface CascadeRow { key: string; kind: 'person' | 'unit'; ownerEmploymentId: string; ownerLabel: string; orgUnitId: string; title: string; description: string; weight: string; targetValue: string; unit: string; direction: Direction | ''; dueDate: string }
let rows = 0;
export const blankCascadeRow = (parent?: Pick<Goal, 'target'>): CascadeRow => {
  rows += 1;
  return { key: `r${rows}`, kind: 'person', ownerEmploymentId: '', ownerLabel: '', orgUnitId: '', title: '', description: '', weight: '', targetValue: '', unit: parent?.target.unit ?? '', direction: parent?.target.direction ?? '', dueDate: '' };
};

/** An existing sub-goal as a row of the cascade editor (a cascade replaces the earlier sub-goals, so the editor starts from them). */
export function cascadeRowOf(g: Goal): CascadeRow {
  rows += 1;
  return {
    key: `r${rows}`, kind: g.ownerEmploymentId ? 'person' : 'unit', ownerEmploymentId: g.ownerEmploymentId ?? '', ownerLabel: `${g.ownerNo ?? ''} ${g.ownerName ?? ''}`.trim(), orgUnitId: g.orgUnitId ?? '', title: g.title,
    description: g.description ?? '', weight: fractionToPercent(g.weight), targetValue: figureText(g.target.value), unit: g.target.unit ?? '', direction: g.target.direction, dueDate: g.dueDate ?? '',
  };
}

/** The server's errors of one row (`children[2].weight` becomes `weight`). */
export function rowErrorsOf(fields: Record<string, string>, index: number): Record<string, string> {
  const prefix = `children[${index}].`;
  return Object.fromEntries(Object.entries(fields).filter(([k]) => k.startsWith(prefix)).map(([k, v]) => [k.slice(prefix.length), v]));
}

export type CascadeErrors = Partial<Record<'owner' | 'title' | 'weight' | 'targetValue' | 'direction', string>>;
export function checkCascadeRow(r: CascadeRow): CascadeErrors {
  const e: CascadeErrors = {};
  if (r.kind === 'person' ? !r.ownerEmploymentId : !r.orgUnitId) e.owner = 'perf.err.owner';
  if (r.title.trim() === '') e.title = 'perf.err.title';
  const w = percentToFraction(r.weight);
  if (w === null || w <= 0) e.weight = 'perf.err.weight';
  if (!r.direction) e.direction = 'perf.err.direction';
  else if (r.direction !== 'none' && !isNumberText(r.targetValue)) e.targetValue = 'perf.err.targetValue';
  return e;
}

/** The cascade can be saved when there is at least one row, every row is valid and the weights add up to exactly the parent's weight. */
export function cascadeReady(parent: Pick<Goal, 'weight'>, list: readonly CascadeRow[]): boolean {
  if (list.length === 0) return false;
  if (list.some((r) => Object.keys(checkCascadeRow(r)).length > 0)) return false;
  return weightSum(parent.weight, list.map((r) => percentToFraction(r.weight))).exact;
}

export function cascadeBody(list: readonly CascadeRow[]): CascadeChild[] {
  return list.map((r) => ({
    ...(r.kind === 'person' ? { ownerEmploymentId: r.ownerEmploymentId } : { orgUnitId: r.orgUnitId }), title: r.title.trim(), ...(r.description.trim() ? { description: r.description.trim() } : {}),
    weight: percentToFraction(r.weight) ?? 0,
    target: targetOf({ ...emptyGoal(), direction: r.direction, targetValue: r.targetValue, unit: r.unit }), ...(r.dueDate ? { dueDate: r.dueDate } : {}),
  }));
}

/** Goals grouped by owner for the team view, in the order the owners first appear. */
export function groupByOwner(goals: readonly Goal[]): { key: string; label: string; goals: Goal[] }[] {
  const groups = new Map<string, { key: string; label: string; goals: Goal[] }>();
  for (const g of goals) {
    const key = g.ownerEmploymentId ?? `unit:${g.orgUnitId ?? g.id}`;
    const label = `${g.ownerNo ?? ''} ${g.ownerName ?? ''}`.trim();
    const group = groups.get(key) ?? { key, label, goals: [] };
    group.goals.push(g);
    groups.set(key, group);
  }
  return [...groups.values()];
}

/** The last path part of a link (`/performance/goals/<id>`) after the screen's own path; empty when there is none. */
export const idAfter = (pathname: string, root: string): string => {
  const rest = pathname.startsWith(root) ? pathname.slice(root.length).replace(/^\/+/, '') : '';
  return rest.split('/')[0] ?? '';
};

/** The cycle a screen starts with: the one chosen, else the first that is not closed, else the first. */
export function pickCycle<T extends { cycleId: string; status: CycleStatus }>(cycles: readonly T[] | undefined, chosen: string): T | undefined {
  return cycles?.find((c) => c.cycleId === chosen) ?? cycles?.find((c) => c.status !== 'closed') ?? cycles?.[0];
}
