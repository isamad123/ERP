// The pure helpers of the field task screens (slice S1.67c): which buttons a status offers, ordered checkpoints, the evidence a submission still lacks, the calendar grouping, the
// company due time as an instant, the percent of an exact fraction and the package check.
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/tasks.en.json';
import ur from '@erp/i18n/messages/tasks.ur.json';
import type { TaskDetail, TaskListItem } from '../../api/tasks';
import { assigneeActions, checkpointProgress, evidenceMissing, fractionToPercent, groupByDueDate, managerActions, minutesParts, nextCheckpointIds, parsePackage, zonedInstant } from './tasks-model';

const cp = (id: string, sortOrder: number, done: boolean, required = true) => ({ id, sortOrder, title: id, required, evidenceKinds: [], completedAt: done ? '2026-12-14T08:00:00Z' : null, completedBy: null, note: null, rowVersion: 1 });
const item = (id: string, dueDate: string | null): TaskListItem => ({ id, taskNo: id, companyId: 'c', typeCode: 't', title: id, priority: 'normal', status: 'assigned', overdue: false, startDate: null, dueAt: null, dueDate, parentTaskId: null, blockedReason: null, reassignFlagged: false, assignees: [], rowVersion: 1 });

describe('FR-HRM-TFA-15 what a status offers', () => {
  it('offers the assignee exactly the moves of the status model for the assignee', () => {
    expect(assigneeActions('assigned')).toEqual(['acknowledge']);
    expect(assigneeActions('acknowledged')).toEqual(['start']);
    expect(assigneeActions('in_progress')).toEqual(['progress', 'checkpoint', 'submit', 'cannotPerform', 'hold']);
    expect(assigneeActions('returned')).toEqual(['rework']);
    for (const s of ['draft', 'on_hold', 'submitted', 'completed', 'rejected', 'closed'] as const) expect(assigneeActions(s)).toEqual([]);
  });
  it('offers a manager assign and cancel of a draft, hold and cancel of live work, resume of a hold, close or reopen of a result', () => {
    expect(managerActions('draft', false)).toEqual(['assign', 'cancel']);
    expect(managerActions('in_progress', false)).toContain('hold');
    expect(managerActions('on_hold', false)).toContain('resume');
    expect(managerActions('completed', false)).toEqual(['close', 'reopen']);
    expect(managerActions('rejected', false)).toEqual(['close']);
    expect(managerActions('submitted', false)).toEqual([]);
    expect(managerActions('assigned', true)).toContain('refresh');
    expect(managerActions('assigned', false)).not.toContain('refresh');
  });
});

describe('FR-HRM-TFA-30 checkpoints', () => {
  const task = (ordered: boolean) => ({ checkpointsOrdered: ordered, checkpoints: [cp('b', 20, false), cp('a', 10, true), cp('c', 30, false, false)] }) as Pick<TaskDetail, 'checkpoints' | 'checkpointsOrdered'>;
  it('counts done and required checkpoints left', () => expect(checkpointProgress(task(false))).toEqual({ done: 1, total: 3, requiredLeft: 1 }));
  it('lets only the first open one be completed when ordered, any open one when free', () => {
    expect([...nextCheckpointIds(task(true))]).toEqual(['b']);
    expect([...nextCheckpointIds(task(false))].sort()).toEqual(['b', 'c']);
  });
});

describe('FR-HRM-TFA-19 what a submission still lacks', () => {
  const rules = { photos: 2, documents: 1, signature: true, summaryRequired: true, workMinutesRequired: true };
  it('names every missing part', () => expect(evidenceMissing(rules, { photos: 1, documents: 0, signature: false }, '', null, '', 2)).toEqual(['checkpoints', 'photos', 'documents', 'signature', 'summary', 'minutes']));
  it('is empty when everything is there; a signature also needs the recipient’s name', () => {
    expect(evidenceMissing(rules, { photos: 2, documents: 1, signature: true }, 'Done', 30, 'A. Khan', 0)).toEqual([]);
    expect(evidenceMissing(rules, { photos: 2, documents: 1, signature: true }, 'Done', 30, ' ', 0)).toEqual(['signature']);
  });
  it('asks for nothing a task does not require', () => expect(evidenceMissing({ photos: 0, documents: 0, signature: false, summaryRequired: false, workMinutesRequired: false }, { photos: 0, documents: 0, signature: false }, '', null, '', 0)).toEqual([]));
});

describe('FR-HRM-TFA-25 calendar and time', () => {
  it('groups by the server’s company due date, earliest first and undated last', () => {
    const groups = groupByDueDate([item('x', '2026-12-20'), item('y', null), item('z', '2026-12-18'), item('w', '2026-12-20')]);
    expect(groups.map((g) => g.date)).toEqual(['2026-12-18', '2026-12-20', null]);
    expect(groups[1]?.items.map((i) => i.id)).toEqual(['x', 'w']);
  });
  it('splits minutes into hours and minutes', () => { expect(minutesParts(135)).toEqual({ hours: 2, minutes: 15 }); expect(minutesParts(-4)).toEqual({ hours: 0, minutes: 0 }); });
  it('turns a company wall-clock time into the right instant (Karachi is UTC+5, no clock change)', () => {
    expect(zonedInstant('2026-12-20', '17:00', 'Asia/Karachi')).toBe('2026-12-20T12:00:00.000Z');
    expect(zonedInstant('2026-12-20', '00:30', 'Asia/Karachi')).toBe('2026-12-19T19:30:00.000Z');
  });
  it('follows a clock change (New York: UTC-5 in winter, UTC-4 in summer)', () => {
    expect(zonedInstant('2026-01-15', '09:00', 'America/New_York')).toBe('2026-01-15T14:00:00.000Z');
    expect(zonedInstant('2026-07-15', '09:00', 'America/New_York')).toBe('2026-07-15T13:00:00.000Z');
  });
  it('refuses a date or time that is not one', () => { expect(zonedInstant('', '17:00', 'UTC')).toBeNull(); expect(zonedInstant('2026-12-20', '25:00', 'UTC')).toBeNull(); expect(zonedInstant('2026-13-20', '10:00', 'UTC')).toBeNull(); });
});

describe('FR-HRM-TFA-56 exact rates', () => {
  it('moves the point of a fraction two places without a float', () => {
    expect(fractionToPercent('0.8333')).toBe('83.33');
    expect(fractionToPercent('1')).toBe('100');
    expect(fractionToPercent('0')).toBe('0');
    expect(fractionToPercent('0.05')).toBe('5');
    expect(fractionToPercent('0.1234567')).toBe('12.34567');
    expect(fractionToPercent('x')).toBeNull();
  });
});

describe('FR-HRM-TFA-66 the package file', () => {
  it('accepts only an export of the task setup', () => {
    expect(parsePackage('').problem).toBe('empty');
    expect(parsePackage('{').problem).toBe('json');
    expect(parsePackage('[]').problem).toBe('format');
    expect(parsePackage('{"format":"other"}').problem).toBe('format');
    expect(parsePackage('{"format":"erp.task-setup/1","types":[]}').value).toEqual({ format: 'erp.task-setup/1', types: [] });
  });
});

describe('English and Urdu texts', () => {
  it('have the same keys and the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => [...s.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');
    for (const key of Object.keys(en) as (keyof typeof en)[]) expect(holes(ur[key]), key).toBe(holes(en[key]));
  });
});
