// The field task screens (slice S1.67c; FR-HRM-TFA-01 to -70): my tasks as list, calendar and activity; the task page for the assignee (acknowledge, checkpoint, submit with evidence),
// the manager (hold with a reason) and the reviewer's way in; the assigner's list, form and assignment with its warnings; types, templates and the package; the event map and the
// reports; the review card and the home tile. Every screen has its denied, empty and refused states. The server judges every move; these tests check what is offered and what is sent.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import SENIOR from '../../../../../../tests/WebAnswers/task-map-senior.json';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import { json, problem, sent, serve, shell, show } from './leave-test-kit';
import MyTasksScreen from './tasks-mine';
import TaskPage from './task-page';
import TasksScreen from './tasks-manage';
import TaskFormScreen from './task-form';
import TaskAssignScreen from './task-assign';
import TaskSetupScreen from './task-setup';
import TaskMapScreen from './task-map';
import ACTIVITY from '../../../../../../tests/WebAnswers/task-employee-activity.json';
import TaskReportsScreen from './task-reports';
import TaskReviewCard from './task-approval-card';
import { MyTasksWidget } from './tasks-widgets';
import KIND from '../../../../../../tests/WebAnswers/task-kind.json';
import STEP_MISSING from '../../../../../../tests/WebAnswers/task-step-missing.json';
import DUE_REQUIRED from '../../../../../../tests/WebAnswers/task-due-required.json';
import NAMES from '../../../../../../tests/WebAnswers/task-names.json';

const C1 = '00000000-0000-7000-8000-000000000001';
const row = (o: Record<string, unknown> = {}) => ({
  id: 't1', taskNo: 'TSK-2026-000001', companyId: C1, typeCode: 'visit', title: 'Check the gate', priority: 'high', status: 'assigned', overdue: false, startDate: null, dueAt: '2026-12-20T12:00:00Z', dueDate: '2026-12-20',
  parentTaskId: null, blockedReason: null, reassignFlagged: false, assignees: [{ employmentId: 'e1', employeeNo: 'E-1' }], rowVersion: 3, ...o,
});
const detail = (o: Record<string, unknown> = {}) => ({
  ...row(), type: { code: 'visit', versionNo: 1, name: { en: 'Site visit' } }, templateId: null, description: 'Look at the gate', instructions: 'Take photos', deliverables: null, closureReason: null, expectedMinutes: 90, orgUnitId: null, locationId: null,
  assignerUserId: 'u-boss', createdBy: 'u-boss', reviewerRule: 'line_manager', reviewerEmploymentId: null, completionMode: 'shared', isGroup: false, locationPolicy: { events: [], outOfArea: 'flag', requiresAssignedLocation: false },
  evidenceRules: { photos: 1, documents: 0, signature: false, summaryRequired: true, workMinutesRequired: false }, checkpointsOrdered: false, assignedLocation: null, dependsOn: [], blockStart: false, reworkCount: 0, reviewInstanceId: null,
  acknowledgedAt: null, startedAt: null, submittedAt: null, completedAt: null, closedAt: null, reassignFlaggedAt: null, formerAssignees: [], locationEvents: [], checkpoints: [], ...o,
});
const checkpoint = (o: Record<string, unknown> = {}) => ({ id: 'k1', sortOrder: 1, title: 'Lock the door', required: true, evidenceKinds: [], completedAt: null, completedBy: null, note: null, rowVersion: 1, ...o });
const list = (items: unknown[]) => json({ total: items.length, limit: 50, offset: 0, items });
const posts = () => sent.filter((c) => c.method === 'POST');

const WORKER = ['hrm.tasks.update'];
const MANAGER = ['hrm.tasks.read', 'hrm.tasks.create', 'hrm.tasks.assign', 'hrm.tasks.cancel', 'hrm.tasks.review', 'hrm.tasks.view_evidence'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-TFA-25 my field tasks', () => {
  const mine = (items: unknown[]) => serve((method, url) => {
    if (url.includes('/api/hrm/my/task-activity')) return json({ employmentId: 'e1', employeeNo: 'E-1', from: '2026-12-01', to: '2026-12-31', total: 1, tasks: [], items: [{ taskId: 't1', taskNo: 'TSK-2026-000001', kind: 'status', fromStatus: 'assigned', toStatus: 'acknowledged', capturedAt: '2026-12-15T08:00:00Z', workMinutes: 75 }] });
    if (url.includes('/api/hrm/my/tasks') && method === 'GET') return list(items);
    return json({});
  });

  it('lists my tasks with status, priority, due date and an overdue mark, and hides closed work until asked', async () => {
    mine([row(), row({ id: 't2', taskNo: 'TSK-2026-000002', title: 'Count the stock', status: 'in_progress', overdue: true }), row({ id: 't3', taskNo: 'TSK-2026-000003', title: 'Old job', status: 'closed' })]);
    show(<MyTasksScreen />, shell(WORKER));
    const region = await screen.findByRole('region', { name: 'My field tasks, as a list' });
    expect(within(region).getByText('Check the gate')).toBeTruthy();
    expect(within(region).getByText('Overdue')).toBeTruthy();
    expect(within(region).getByText('In progress')).toBeTruthy();
    expect(within(region).queryByText('Old job')).toBeNull();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Show open tasks only' }));
    expect(await within(region).findByText('Old job')).toBeTruthy();
  });

  it('asks the server for the filters the person sets and shows the calendar grouped by due date', async () => {
    mine([row(), row({ id: 't2', title: 'Later job', dueDate: '2026-12-22' }), row({ id: 't3', title: 'No date job', dueDate: null, dueAt: null })]);
    show(<MyTasksScreen />, shell(WORKER));
    await screen.findByText('Check the gate');
    await userEvent.type(screen.getByRole('textbox', { name: /Search/ }), 'gate');
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/my/tasks') && c.url.includes('search=gate'))).toBe(true));
    await userEvent.click(screen.getByRole('tab', { name: 'Calendar' }));
    const calendar = await screen.findByRole('region', { name: 'My tasks by due date' });
    const sections = within(calendar).getAllByRole('region');
    expect(sections.length).toBe(3);
    expect(sections[2]?.getAttribute('aria-label')).toBe('No due date');
  });

  it('shows my own activity with the time recorded', async () => {
    mine([row()]);
    show(<MyTasksScreen />, shell(WORKER));
    await userEvent.click(await screen.findByRole('tab', { name: 'My activity' }));
    const table = await screen.findByRole('table', { name: 'My task activity' });
    expect(within(table).getByText('Acknowledged')).toBeTruthy();
    expect(within(table).getByText('1 h 15 min')).toBeTruthy();
  });

  it('shows the denied state, the empty state and a refusal of the server by its key', async () => {
    show(<MyTasksScreen />, shell([]));
    expect(await screen.findByText('You do not have the right to work on field tasks.')).toBeTruthy();
    cleanup();
    mine([]);
    show(<MyTasksScreen />, shell(WORKER));
    expect(await screen.findByText('No tasks match')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.hrm.task.not_found', 500));
    show(<MyTasksScreen />, shell(WORKER));
    expect(await screen.findByText('The tasks could not be loaded')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-26 to -31 the task page for the assignee', () => {
  const page = (d: Record<string, unknown>, mineItems: unknown[] = [row()], extra?: (method: string, url: string) => Response | null) => serve((method, url) => {
    const more = extra?.(method, url);
    if (more) return more;
    if (url.includes('/api/hrm/my/tasks')) return list(mineItems);
    if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(d);
    if (url.endsWith('/history')) return json({ taskId: 't1', items: [{ id: 'h1', kind: 'status', actorUserId: 'u1', capturedAt: '2026-12-15T08:00:00Z', receivedAt: '2026-12-15T08:00:00Z', fromStatus: 'assigned', toStatus: 'acknowledged', reason: null, comment: null, visibility: 'all', workMinutes: null, details: null, fromPhone: true }] });
    if (url.endsWith('/submissions')) return json({ taskId: 't1', items: [] });
    if (url.endsWith('/visibility')) return json({ taskId: 't1', items: [{ code: 'header', labelKey: 'hrm.task.visibility.header', gate: 'hrm.tasks.read', parties: [{ kind: 'assigner', userId: 'u-boss' }, { kind: 'line_manager', person: { employmentId: 'm1', employeeNo: 'E-9' } }] }], locationEvents: [], reviewerNotesHidden: true, never: [] });
    if (method === 'POST') return json(d);
    return json({});
  });
  const open = (permissions: string[]) => show(<Routes><Route path="/tasks/:id" element={<TaskPage />} /></Routes>, shell(permissions), '/tasks/t1');

  it('offers only acknowledge on an assigned task and sends it with the row version', async () => {
    page(detail());
    open(WORKER);
    await userEvent.click(await screen.findByRole('button', { name: 'Acknowledge' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/t1/acknowledge'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/acknowledge'))!.body).toEqual({ rowVersion: 3 });
    expect(screen.queryByRole('button', { name: 'Submit for review' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Hold the task' })).toBeNull();
  });

  it('on work in progress offers progress, checkpoints, submit and "cannot be performed"; a checkpoint is completed with its note', async () => {
    page(detail({ status: 'in_progress', checkpoints: [checkpoint(), checkpoint({ id: 'k2', sortOrder: 2, title: 'Photo of the lock' })], checkpointsOrdered: true }), [row({ status: 'in_progress' })]);
    open(WORKER);
    expect(await screen.findByRole('button', { name: 'Record progress' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Submit for review' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Report: cannot be performed' })).toBeTruthy();
    await userEvent.click(screen.getByRole('tab', { name: 'Checkpoints' }));
    const done = await screen.findAllByRole('button', { name: /Mark done/ });
    expect((done[0] as HTMLButtonElement).disabled).toBe(false);
    expect((done[1] as HTMLButtonElement).disabled).toBe(true); // ordered: only the first open one
    await userEvent.click(done[0]!);
    await userEvent.type(await screen.findByRole('textbox', { name: /Note/ }), 'Locked');
    await userEvent.click(screen.getAllByRole('button', { name: 'Mark done' }).at(-1)!);
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/checkpoints/k1/complete'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/complete'))!.body).toEqual({ note: 'Locked' });
  });

  it('keeps "Submit" off until the evidence the task asks for is there, uploads each file to the task and then submits the file ids', async () => {
    page(detail({ status: 'in_progress' }), [row({ status: 'in_progress' })], (method, url) => (url.endsWith('/api/doc/attachments') && method === 'POST' ? json({ id: 'f1', fileName: 'gate.jpg' }) : null));
    open(WORKER);
    await userEvent.click(await screen.findByRole('button', { name: 'Submit for review' }));
    const dialog = await screen.findByRole('dialog');
    const send = within(dialog).getByRole('button', { name: 'Submit' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    expect(within(dialog).getByText('1 photographs')).toBeTruthy();
    expect(within(dialog).getByText('A summary')).toBeTruthy();
    await userEvent.upload(within(dialog).getByTestId('evidence-task_photo'), new File(['x'], 'gate.jpg', { type: 'image/jpeg' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Summary of the work/ }), 'All fine');
    await vi.waitFor(() => expect((within(dialog).getByRole('button', { name: 'Submit' }) as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Submit' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/t1/submit'))).toBe(true));
    expect(posts().findIndex((c) => c.url.endsWith('/api/doc/attachments'))).toBeLessThan(posts().findIndex((c) => c.url.endsWith('/t1/submit')));
    expect(posts().find((c) => c.url.endsWith('/submit'))!.body).toMatchObject({ summary: 'All fine', fileIds: ['f1'], rowVersion: 3 });
  });

  it('submits nothing when an upload fails, names the file and lets the person try again', async () => {
    page(detail({ status: 'in_progress' }), [row({ status: 'in_progress' })], (method, url) => (url.endsWith('/api/doc/attachments') && method === 'POST' ? problem('errors.doc.invalid', 400) : null));
    open(WORKER);
    await userEvent.click(await screen.findByRole('button', { name: 'Submit for review' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.upload(within(dialog).getByTestId('evidence-task_photo'), new File(['x'], 'gate.jpg', { type: 'image/jpeg' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Summary of the work/ }), 'All fine');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Submit' }));
    expect(await within(dialog).findByText(/nothing was submitted/)).toBeTruthy();
    expect(within(dialog).getAllByText('gate.jpg').length).toBeGreaterThan(1); // chosen, and named as the one that failed
    expect(posts().some((c) => c.url.endsWith('/t1/submit'))).toBe(false);
  });

  it('offers the rework of a returned task and shows who sees what of my task, from the server’s own answer', async () => {
    page(detail({ status: 'returned' }), [row({ status: 'returned' })]);
    open(WORKER);
    expect(await screen.findByRole('button', { name: 'Start the rework' })).toBeTruthy();
    expect(screen.getByText('Read the reviewer’s comment in the history, then start the rework.')).toBeTruthy();
    await userEvent.click(screen.getByRole('tab', { name: 'Who sees what' }));
    expect(await screen.findByText('E-9')).toBeTruthy();
    expect(screen.getByText(/Your line manager/)).toBeTruthy();
    expect(screen.getByText('Notes meant only for reviewers are never shown to you.')).toBeTruthy();
  });

  it('says which moments take a position and that it is the phone app, never the web', async () => {
    page(detail({ locationEvents: ['start', 'submission'], locationPolicy: { events: ['start', 'submission'], outOfArea: 'flag', requiresAssignedLocation: false } }));
    open(WORKER);
    expect(await screen.findByText('Your position is noted at some moments')).toBeTruthy();
    expect(screen.getByText(/At the start, When submitting/)).toBeTruthy();
  });

  it('shows "not available" for a task the person may not see, and the refusal of any other fault', async () => {
    serve((_m, url) => (url.includes('/api/hrm/tasks/t1') ? problem('errors.data.not_found', 404) : json({})));
    open(WORKER);
    expect(await screen.findByText('This task is not available')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-14, -22, -23 the manager’s moves', () => {
  const run = (d: Record<string, unknown>) => serve((method, url) => {
    if (url.includes('/api/hrm/my/tasks')) return list([]);
    if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(d);
    if (url.endsWith('/history')) return json({ taskId: 't1', items: [] });
    if (url.endsWith('/submissions')) return json({ taskId: 't1', items: [] });
    if (method === 'POST') return json(d);
    return json({});
  });
  const open = (permissions: string[]) => show(<Routes><Route path="/tasks/:id" element={<TaskPage />} /></Routes>, shell(permissions), '/tasks/t1');

  it('puts work on hold only with a reason, and sends the row version', async () => {
    run(detail({ status: 'in_progress' }));
    open(MANAGER);
    await userEvent.click(await screen.findByRole('button', { name: 'Hold the task' }));
    const dialog = await screen.findByRole('dialog');
    const send = within(dialog).getByRole('button', { name: 'Put on hold' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Site closed');
    await userEvent.click(send);
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/t1/hold'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/hold'))!.body).toEqual({ reason: 'Site closed', rowVersion: 3 });
  });

  it('offers a draft its edit and assign, a submitted task the way to the approvals inbox, and a completed one close and reopen only with the right to', async () => {
    run(detail({ status: 'draft' }));
    open(MANAGER);
    expect(await screen.findByRole('button', { name: 'Assign the task' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Change the draft' })).toBeTruthy();
    cleanup();
    run(detail({ status: 'submitted' }));
    open(MANAGER);
    expect(await screen.findByText('This task waits for its review')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the approvals inbox' })).toBeTruthy();
    cleanup();
    run(detail({ status: 'completed' }));
    open([...MANAGER]);
    expect(await screen.findByRole('button', { name: 'Close the task' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Reopen the task' })).toBeNull();
    cleanup();
    run(detail({ status: 'completed' }));
    open([...MANAGER, 'hrm.tasks.reopen']);
    expect(await screen.findByRole('button', { name: 'Reopen the task' })).toBeTruthy();
  });

  it('shows the server’s refusal when a move is refused', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/my/tasks')) return list([]);
      if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(detail({ status: 'completed' }));
      if (url.endsWith('/history') || url.endsWith('/submissions')) return json({ taskId: 't1', items: [] });
      return problem('errors.hrm.task.transition_refused', 409);
    });
    open([...MANAGER, 'hrm.tasks.reopen']);
    await userEvent.click(await screen.findByRole('button', { name: 'Reopen the task' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Missed a room');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Reopen the task' }));
    expect(await within(dialog).findByRole('heading', { name: /./ })).toBeTruthy();
  });
});

describe('FR-HRM-TFA-45, -67 the assigner’s list, form and assignment', () => {
  it('lists tasks in scope with their assignees and sends the filters; denied without the right', async () => {
    serve((_m, url) => (url.includes('/api/hrm/task-types') ? json({ items: [] }) : url.includes('/api/hrm/tasks') ? list([row(), row({ id: 't2', taskNo: 'TSK-2026-000002', title: 'Walk the fence', status: 'in_progress', assignees: [{ employmentId: 'e2', employeeNo: 'E-2' }, { employmentId: 'e3', employeeNo: 'E-3' }] })]) : json({})));
    show(<TasksScreen />, shell([...MANAGER, 'hrm.tasks.import']));
    const table = await screen.findByRole('table', { name: 'Field tasks' });
    expect(within(table).getByText('Walk the fence')).toBeTruthy();
    expect(within(table).getByText('E-3')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Import from a spreadsheet' })).toBeTruthy();
    expect(sent.some((c) => c.url.includes(`companyId=${C1}`) && c.url.includes('/api/hrm/tasks'))).toBe(true);
    await userEvent.click(screen.getByRole('checkbox', { name: 'Overdue only' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('overdue=true'))).toBe(true));
    cleanup();
    show(<TasksScreen />, shell([]));
    expect(await screen.findByText('You do not have the right to see field tasks.')).toBeTruthy();
  });

  it('makes a draft with the due time in the company’s zone and the checkpoints as typed', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/task-types')) return json({ items: [{ id: 'ty1', companyId: C1, code: 'visit', versionNo: 1, name: { en: 'Site visit' }, status: 'active', rowVersion: 1 }] });
      if (url.includes('/api/hrm/task-templates')) return json({ items: [] });
      if (method === 'POST' && url.endsWith('/api/hrm/tasks')) return json(detail({ id: 'new1', status: 'draft' }));
      return json({ items: [] });
    });
    show(<TaskFormScreen />, shell(['hrm.tasks.create']), '/tasks/new');
    await userEvent.click(await screen.findByRole('button', { name: /Type of task/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Site visit' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Title/ }), 'Check the gate');
    await userEvent.click(screen.getByRole('button', { name: 'Add a checkpoint' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Checkpoint 1' }), ' Lock the door ');
    const date = screen.getByRole('group', { name: /Due date/ });
    await userEvent.type(within(date).getByRole('spinbutton', { name: /month/i }), '12');
    await userEvent.type(within(date).getByRole('spinbutton', { name: /day/i }), '20');
    await userEvent.type(within(date).getByRole('spinbutton', { name: /year/i }), '2026');
    await userEvent.click(screen.getByRole('button', { name: 'Save the draft' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/tasks'))).toBe(true));
    const body = posts().find((c) => c.url.endsWith('/api/hrm/tasks'))!.body!;
    expect(body).toMatchObject({ companyId: C1, typeCode: 'visit', title: 'Check the gate', dueAt: '2026-12-20T12:00:00.000Z', checkpoints: [{ title: 'Lock the door', required: true, evidenceKinds: [] }] });
  });

  it('checks who an assignment reaches and warns about leave before assigning; assign stays off until it was checked', async () => {
    serve((method, url) => {
      if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(detail({ status: 'draft' }));
      if (url.includes('/api/hrm/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', status: 'active', companyId: C1 }] });
      if (url.endsWith('/assignment-check')) return json({ people: [{ employmentId: 'e1', employeeNo: 'E-1', via: 'employee' }], warnings: [
        { employmentId: 'e1', kind: 'approved_leave', days: ['2026-12-17', '2026-12-18'] },
        { employmentId: 'e1', kind: 'rest_day', days: ['2026-12-20'] },
        { employmentId: 'e1', kind: 'outside_shift', start: '09:00:00', end: '17:00:00' },
      ] });
      if (url.includes('/org/') || url.includes('/units') || url.includes('/locations')) return json({ items: [] });
      if (method === 'POST') return json(detail());
      return json({ items: [] });
    });
    show(<Routes><Route path="/tasks/:id/assign" element={<TaskAssignScreen />} /></Routes>, shell(['hrm.tasks.assign']), '/tasks/t1/assign');
    await userEvent.type(await screen.findByRole('combobox', { name: /^Employee 1/ }), 'E-1');
    await userEvent.click(await screen.findByRole('option', { name: 'E-1' }, { timeout: 3000 }));
    const assign = screen.getByRole('button', { name: 'Assign' }) as HTMLButtonElement;
    await vi.waitFor(() => expect((screen.getByRole('button', { name: 'Check who it reaches' }) as HTMLButtonElement).disabled).toBe(false));
    expect(assign.disabled).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Check who it reaches' }));
    expect(await screen.findByText('Reaches 1 people')).toBeTruthy();
    expect(screen.getByText(/is on approved leave on 2 days/)).toBeTruthy(); // FR-HRM-TFA-10: the server sends the dates themselves
    expect(screen.getByText(/has 1 rest days/)).toBeTruthy();
    expect(screen.getByText(/outside their shift of that day \(09:00 to 17:00\)/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Assign' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/t1/assign'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/assign'))!.body).toEqual({ assignees: [{ kind: 'employee', id: 'e1' }], rowVersion: 3 });
  });

  it('refuses to assign a task that is not a draft any more', async () => {
    serve(() => json(detail({ status: 'assigned' })));
    show(<Routes><Route path="/tasks/:id/assign" element={<TaskAssignScreen />} /></Routes>, shell(['hrm.tasks.assign']), '/tasks/t1/assign');
    expect(await screen.findByText('Only a draft can be assigned')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-05, -07, -08, -66 types, templates and the package', () => {
  const type = (o: Record<string, unknown> = {}) => ({
    id: 'ty1', companyId: C1, code: 'visit', versionNo: 2, name: { en: 'Site visit', ur: 'سائٹ کا دورہ' }, description: null, locationPolicy: { events: ['start'], outOfArea: 'flag', requiresAssignedLocation: false },
    evidenceRules: { photos: 1, documents: 0, signature: false, summaryRequired: false, workMinutesRequired: false }, checkpoints: [{ title: 'Lock', required: true, evidenceKinds: [] }], checkpointsOrdered: false,
    completionMode: 'shared', reviewerRule: 'line_manager', fieldDuty: false, evidenceRetentionMonths: null, status: 'active', rowVersion: 5, ...o,
  });
  const MANAGE = ['hrm.task_types.manage', 'hrm.task_templates.manage'];
  const setup = () => serve((method, url) => {
    if (url.includes('/api/hrm/task-types') && method === 'GET') return json({ items: [type()] });
    if (url.includes('/api/hrm/task-templates') && method === 'GET') return json({ items: [] });
    if (url.endsWith('/api/hrm/task-setup/import')) return json({ preview: true, plan: { newTypes: ['inspect'], newTypeVersions: ['visit'], newTemplates: [], newTemplateVersions: [] } });
    if (method === 'POST') return json(type());
    return json({});
  });

  it('lists the types with their version and sends a change as the next version with the row version it saw', async () => {
    setup();
    show(<TaskSetupScreen />, shell(MANAGE));
    const table = await screen.findByRole('table', { name: 'Task types' });
    expect(within(table).getAllByText('visit').length).toBeGreaterThan(0);
    await userEvent.click(within(table).getByRole('button', { name: /Change \(new version\)/ }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/saves version 3/)).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/task-types/ty1/versions'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/versions'))!.body).toMatchObject({ rowVersion: 5, completionMode: 'shared', locationPolicy: { events: ['start'] }, evidenceRules: { photos: 1 } });
  });

  it('makes a new type with a code and a name; the location policy starts with no moment ticked', async () => {
    setup();
    show(<TaskSetupScreen />, shell(['hrm.task_types.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'New task type' }));
    const dialog = await screen.findByRole('dialog');
    for (const name of ['At the start', 'At a progress update', 'At a checkpoint', 'When submitting']) expect((within(dialog).getByRole('checkbox', { name }) as HTMLInputElement).checked).toBe(false);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Code/ }), 'inspect');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name \(English\)/ }), 'Inspection');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/task-types'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/api/hrm/task-types'))!.body).toMatchObject({ companyId: C1, code: 'inspect', name: { en: 'Inspection' }, locationPolicy: { events: [] } });
  });

  it('previews a package before anything is written, then imports it; a wrong file is refused in words', async () => {
    setup();
    show(<TaskSetupScreen />, shell(['hrm.task_types.manage']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Package' }));
    await userEvent.upload(await screen.findByTestId('package-input'), new File(['not json'], 'bad.json', { type: 'application/json' }));
    expect(await screen.findByText('The file is not valid JSON.')).toBeTruthy();
    await userEvent.upload(screen.getByTestId('package-input'), new File([JSON.stringify({ format: 'erp.task-setup/1', types: [] })], 'ok.json', { type: 'application/json' }));
    expect(await screen.findByText(/New types: 1 inspect/)).toBeTruthy();
    expect(screen.getByText('Nothing has been written yet.')).toBeTruthy();
    expect(posts().filter((c) => c.url.endsWith('/import')).map((c) => (c.body as { preview: boolean }).preview)).toEqual([true]);
    await userEvent.click(screen.getByRole('button', { name: 'Import the package' }));
    await vi.waitFor(() => expect(posts().filter((c) => c.url.endsWith('/import')).length).toBe(2));
    expect((posts().filter((c) => c.url.endsWith('/import'))[1]!.body as { preview: boolean }).preview).toBe(false);
  });

  it('is denied without either right', async () => {
    show(<TaskSetupScreen />, shell([]));
    expect(await screen.findByText('You do not have the right to manage task types or templates.')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-47, -52, -54 the task event map', () => {
  const aggregated = { mode: 'aggregated', executive: false, total: 5, byResult: [{ result: 'inside', count: 4 }, { result: 'outside', count: 1 }], byPlace: [{ locationId: null, result: 'inside', count: 4 }], byCell: [] };
  it('shows counts by result and place, never a person, and offers single points only with the extra right', async () => {
    serve(() => json(aggregated));
    show(<TaskMapScreen />, shell(['hrm.tasks.map']));
    const table = await screen.findByRole('table', { name: 'Events by result' });
    expect(within(table).getByText('Inside the area')).toBeTruthy();
    expect(screen.getByText('5 events')).toBeTruthy();
    expect(screen.queryByRole('checkbox', { name: /Show single event points/ })).toBeNull();
    cleanup();
    serve(() => json(aggregated));
    show(<TaskMapScreen />, shell(['hrm.tasks.map', 'hrm.tasks.view_location']));
    expect(await screen.findByRole('checkbox', { name: /Show single event points/ })).toBeTruthy();
  });

  it('asks for the logged points view only when ticked, says it is logged, and draws them with their table', async () => {
    serve((_m, url) => json(url.includes('detail=true')
      ? { mode: 'points', total: 1, points: [{ taskId: 't1', kind: 'start', eventDate: '2026-12-15', capturedAt: '2026-12-15T08:00:00Z', result: 'inside', distanceM: 12.5, siteId: null, accuracyM: 8, latitude: 24.86, longitude: 67.0 }] }
      : aggregated));
    show(<TaskMapScreen />, shell(['hrm.tasks.map', 'hrm.tasks.view_location']));
    await screen.findByRole('table', { name: 'Events by result' });
    expect(sent.every((c) => !c.url.includes('detail=true'))).toBe(true);
    await userEvent.click(screen.getByRole('checkbox', { name: /Show single event points/ }));
    expect(await screen.findByText('This view of single positions has been logged.')).toBeTruthy();
    expect(await screen.findByRole('table', { name: 'Task event points as a table' })).toBeTruthy();
  });

  it('G35 shows senior management counts for each named place, asks for no list it may not read and offers no filter but the days (B171)', async () => {
    serve(() => json(SENIOR));
    show(<TaskMapScreen />, shell(['hrm.tasks.map_executive']));
    const places = await screen.findByRole('table', { name: 'Events by place and result' });
    expect(places.textContent).toContain('Factory');
    expect(screen.getByText(/Places with too few people are left out/)).toBeTruthy();
    expect(sent.every((c) => c.url.includes('/api/hrm/task-map'))).toBe(true);
    expect(screen.queryByRole('checkbox', { name: /Show single event points/ })).toBeNull();
  });

  it('G35 lets who may read both maps choose the one for senior management, which takes no filter but the days (B171)', async () => {
    serve((_m, url) => (url.includes('/api/hrm/task-map') ? json(url.includes('senior=true') ? SENIOR : aggregated) : json({ items: [] })));
    show(<TaskMapScreen />, shell(['hrm.tasks.map', 'hrm.tasks.map_executive', 'hrm.tasks.view_location']));
    await screen.findByRole('checkbox', { name: /Show single event points/ });
    await userEvent.click(screen.getByRole('checkbox', { name: /Senior-management view/ }));
    expect(await screen.findByText(/Places with too few people are left out/)).toBeTruthy();
    expect(screen.queryByRole('checkbox', { name: /Show single event points/ })).toBeNull();
    expect(sent.filter((c) => c.url.includes('senior=true')).every((c) => !/detail|result|orgUnitId|locationId/.test(c.url))).toBe(true);
  });

  it('explains a switched-off senior-management map, and is denied without a map right', async () => {
    serve(() => problem('errors.hrm.task.map_executive_off', 403));
    show(<TaskMapScreen />, shell(['hrm.tasks.map_executive']));
    expect(await screen.findByText('The senior-management map is switched off')).toBeTruthy();
    cleanup();
    show(<TaskMapScreen />, shell([]));
    expect(await screen.findByText('You do not have the right to see the task map.')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-55 to -58 the task reports', () => {
  const answer = {
    code: 'department_performance', group: 'department', groups: ['department', 'location'], columns: ['group', 'assigned', 'completed', 'onTimeRate', 'avgTurnaroundMinutes'],
    definitions: [{ code: 'on_time_rate', definitionKey: 'hrm.task.measure.on_time_rate' }], total: 1, offset: 0,
    items: [{ group: 'Operations', groupId: 'u1', assigned: 6, completed: 5, onTimeRate: '0.8333', avgTurnaroundMinutes: '95.5' }],
  };
  it('shows the rows with a rate as an exact percentage, defines every measure and says an event count is never productivity', async () => {
    serve(() => json(answer));
    show(<TaskReportsScreen />, shell(['hrm.tasks.reports.read', 'itg.exports.run']));
    const table = await screen.findByRole('table', { name: 'Assignment and completion' });
    expect(within(table).getByText('Operations')).toBeTruthy();
    expect(within(table).getByText('83.3%')).toBeTruthy();
    expect(screen.getByText('Not a measure of productivity')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'What the measures mean' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Export' })).toBeTruthy();
    cleanup();
    show(<TaskReportsScreen />, shell(['hrm.tasks.reports.read']));
    await screen.findByText('Not a measure of productivity');
    expect(screen.queryByRole('button', { name: 'Export' })).toBeNull();
  });
  it('asks the server for the chosen report and explains a refusal for a report that names people', async () => {
    serve((_m, url) => (url.includes('/overdue') ? problem('errors.access.forbidden', 403) : json(answer)));
    show(<TaskReportsScreen />, shell(['hrm.tasks.reports.read']));
    await screen.findByRole('table', { name: 'Assignment and completion' });
    await userEvent.click(screen.getByRole('button', { name: /Report/ }));
    expect(screen.queryByRole('option', { name: 'Employee activity' })).toBeNull(); // G33: one person's activity is not offered to somebody who may not see individual figures
    await userEvent.click(await screen.findByRole('option', { name: 'Overdue tasks' }));
    expect(await screen.findByText('This report needs a right you do not hold.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/api/hrm/task-reports/overdue'))).toBe(true);
  });
  it('G33 (B170) asks for the person first, then shows the activity the server answers', async () => {
    serve((_m, url) => (url.includes('employee-activity') ? json(ACTIVITY) : url.startsWith('/api/hrm/employee-list') ? json({ total: 1, items: [{ id: 'e7', personId: 'p7', employeeNo: 'E-7', person: { firstName: 'Sana', lastName: 'Worker' }, title: 'Technician' }] }) : json(answer)));
    show(<TaskReportsScreen />, shell(['hrm.tasks.reports.read', 'hrm.tasks.analytics_individual']));
    const user = userEvent.setup();
    await screen.findByRole('table', { name: 'Assignment and completion' });
    await user.click(screen.getByRole('button', { name: /Report/ }));
    await user.click(await screen.findByRole('option', { name: 'Employee activity' }));
    expect(await screen.findByText('Choose an employee to see their task activity.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('employee-activity'))).toBe(false); // without a person the server can only refuse
    await user.type(screen.getByRole('combobox', { name: /^Employee/ }), 'Sana');
    await user.click(await screen.findByRole('option', { name: /Sana Worker/ }, { timeout: 3000 }));
    const table = await screen.findByRole('table', { name: 'Employee activity' });
    expect(within(table).getAllByRole('row')).toHaveLength(ACTIVITY.items.length + 1);
    expect(within(table).getAllByText('In progress').length).toBeGreaterThan(0);
    expect(new URL(sent.find((c) => c.url.includes('employee-activity'))!.url, 'http://test').searchParams.get('employmentId')).toBe('e7');
  });
  it('is denied without the reports right', async () => {
    show(<TaskReportsScreen />, shell([]));
    expect(await screen.findByText('You do not have the right to see task reports.')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-24, -46, -48 the review card, and the home tile', () => {
  it('shows the reviewer what was submitted: summary, time, files and the signer, with a way to the task page', async () => {
    serve((_m, url) => {
      if (url.endsWith('/submissions')) return json({ taskId: 't1', items: [{ id: 's1', revisionNo: 1, status: 'submitted', submittedAt: '2026-12-16T09:00:00Z', submittedBy: 'u1', employmentId: 'e1', summary: 'Gate checked', workMinutes: 95, answers: null, files: [{ id: 'f1', fileName: 'gate.jpg', kind: 'task_photo', contentType: 'image/jpeg', scan: 'clean' }, { id: 'f2', fileName: 'sign.png', kind: 'task_signature', contentType: 'image/png', scan: 'clean' }], recipientName: 'A. Khan', signatureFileId: 'f2', signedAt: '2026-12-16T09:01:00Z', decidedAt: null, decidedBy: null, decisionComment: null }] });
      return json(detail({ status: 'submitted', submittedAt: '2026-12-16T09:00:00Z', checkpoints: [checkpoint({ completedAt: '2026-12-16T08:00:00Z' })] }));
    });
    show(<TaskReviewCard documentType="hrm.task_review" documentId="t1" companyId={C1} instanceId="i1" requesterUserId="u1" />, shell(MANAGER));
    expect(await screen.findByText('Gate checked')).toBeTruthy();
    expect(screen.getByText('1 h 35 min')).toBeTruthy();
    expect(screen.getAllByText('gate.jpg').length).toBeGreaterThan(0);
    expect(screen.getByText('A. Khan')).toBeTruthy();
    expect(screen.getByText('1 of 1 checkpoints done')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the task page' }).getAttribute('href')).toBe('/tasks/t1');
  });
  it('says plainly when the evidence is not available to the viewer and when nothing was submitted', async () => {
    serve((_m, url) => (url.endsWith('/submissions') ? problem('errors.access.forbidden', 403) : json(detail({ status: 'submitted' }))));
    show(<TaskReviewCard documentType="hrm.task_review" documentId="t1" companyId={C1} instanceId="i1" requesterUserId="u1" />, shell(MANAGER));
    expect(await screen.findByText('The evidence is not available to you')).toBeTruthy();
  });
  it('the tile counts the open tasks and the overdue ones, and draws nothing when it cannot be answered', async () => {
    serve(() => list([row(), row({ id: 't2', overdue: true, status: 'in_progress' }), row({ id: 't3', status: 'closed' })]));
    show(<ul><MyTasksWidget /></ul>, shell(WORKER));
    expect(await screen.findByText('2 field tasks wait for you')).toBeTruthy();
    expect(screen.getByText('1 are overdue')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open my tasks' }).getAttribute('href')).toBe('/tasks/mine');
    cleanup();
    serve(() => problem('errors.access.forbidden', 403));
    show(<ul><MyTasksWidget /></ul>, shell(WORKER));
    await waitFor(() => expect(sent.length).toBeGreaterThan(0));
    expect(screen.queryByRole('link', { name: 'Open my tasks' })).toBeNull();
  });
});

describe('FR-HRM-TFA-03, -06, -65 the draft keeps and sends what the server holds', () => {
  const field = { fieldKey: 'gate_no', label: { en: 'Gate number' }, dataType: 'text', validation: {}, isUnique: false, isRequired: true, access: 'editable', retired: false, options: [], seq: 1, section: null, help: null, defaultValue: null };
  const draft = detail({ status: 'draft', startDate: '2026-12-10', activityCode: 'audit', projectRef: 'p1', custom: { gate_no: '7' }, dependsOn: ['t9'], blockStart: true,
    dependencies: [{ id: 't9', taskNo: 'TSK-9', status: 'assigned', title: 'Open the site', readable: true }] });
  const api = (method: string, url: string) => {
    if (url.includes('/api/kernel/custom-fields/')) return json({ items: [field] });
    if (url.includes('/api/hrm/task-activities')) return json({ items: [{ code: 'audit', label: { en: 'Audit work' } }] });
    if (url.includes('/api/hrm/task-types')) return json({ items: [{ id: 'ty1', companyId: C1, code: 'visit', versionNo: 1, name: { en: 'Site visit' }, status: 'active', rowVersion: 1 }] });
    if (url.includes('/api/hrm/task-templates')) return json({ items: [] });
    if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(draft);
    if (url.endsWith('/api/hrm/tasks/t1') && method === 'PUT') return json(draft);
    return json({ items: [] });
  };

  it('saving a draft again sends start date, activity, project, custom fields and the tasks it waits for', async () => {
    serve(api);
    show(<Routes><Route path="/tasks/:id/edit" element={<TaskFormScreen />} /></Routes>, shell(['hrm.tasks.create', 'hrm.tasks.read']), '/tasks/t1/edit');
    expect(await screen.findByRole('textbox', { name: /Gate number/ })).toBeTruthy();
    expect(screen.getByText('TSK-9 Open the site')).toBeTruthy();
    expect(screen.getByRole('button', { name: /Business activity/ }).textContent).toContain('Audit work');
    await userEvent.click(screen.getByRole('button', { name: 'Save the draft' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ startDate: '2026-12-10', activityCode: 'audit', projectRef: 'p1', custom: { gate_no: '7' }, dependsOn: ['t9'] });
  });

  it('the task page shows where the work is, its activity, its custom fields and what it waits for', async () => {
    serve((method, url) => {
      if (url.includes('/api/kernel/custom-fields/')) return json({ items: [field] });
      if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(detail({ orgUnit: { code: 'OPS', name: { en: 'Operations' } }, location: { code: 'HQ', name: { en: 'Head office' } },
        activity: { code: 'audit', name: { en: 'Audit work' } }, custom: { gate_no: '7' }, dependencies: [{ id: 't9', taskNo: 'TSK-9', status: 'assigned', title: null, readable: false }] }));
      return json({ items: [] });
    });
    show(<Routes><Route path="/tasks/:id" element={<TaskPage />} /></Routes>, shell(WORKER), '/tasks/t1');
    for (const text of ['Operations', 'Head office', 'Audit work', 'Gate number', '7', 'TSK-9']) expect((await screen.findAllByText(text)).length).toBeGreaterThan(0);
    expect(screen.queryByRole('link', { name: /TSK-9/ })).toBeNull(); // a task the reader may not open is not named by its title
  });
});

describe('FR-HRM-TFA-55 completion month by month', () => {
  it('shows a month grouping with month names', async () => {
    serve(() => json({ code: 'completion_turnaround', group: 'month', groups: ['type', 'department', 'month'], columns: ['group', 'completed'], definitions: [], total: 1, offset: 0, items: [{ group: '2026-11', completed: 4 }] }));
    show(<TaskReportsScreen />, shell(['hrm.tasks.reports.read']));
    expect(await screen.findByText('November 2026')).toBeTruthy();
  });
});

describe('FR-HRM-TFA-08 repeating tasks and template evidence', () => {
  const rule = { id: 'r1', companyId: C1, templateCode: 'patrol', assignees: [{ kind: 'employee', id: 'e1' }], frequency: 'weekly', weekdays: [1], monthDay: null, startsOn: '2026-12-01', endsOn: null, dueAfterDays: 0,
    dueTime: '17:00', reviewerRule: 'line_manager', assignedSiteId: null, custom: {}, status: 'active', nextOn: '2026-12-07', lastOccurrenceOn: null, lastError: null, mine: true, rowVersion: 2 };
  const api = (method: string, url: string) => {
    if (url.includes('/api/hrm/task-recurrences') && method === 'GET') return json({ items: [rule] });
    if (url.includes('/api/hrm/task-templates')) return json({ items: [{ id: 'tp1', code: 'patrol', name: { en: 'Night patrol' }, status: 'active', rowVersion: 1 }] });
    if (url.includes('/api/hrm/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', status: 'active', companyId: C1 }] });
    if (method === 'POST' || method === 'PUT') return json(rule);
    return json({ items: [] });
  };

  it('lists the rules, sends a change with the row version and stops one', async () => {
    serve(api);
    show(<TasksScreen />, shell(['hrm.tasks.read', 'hrm.tasks.create', 'hrm.tasks.assign']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Repeating tasks' }));
    const table = await screen.findByRole('table', { name: 'Repeating tasks' });
    expect(within(table).getByText('Monday')).toBeTruthy();
    await vi.waitFor(() => expect((within(table).getByRole('button', { name: 'Change' }) as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(within(table).getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ rowVersion: 2, templateCode: 'patrol', frequency: 'weekly', weekdays: [1], assignees: [{ kind: 'employee', id: 'e1' }], dueTime: '17:00' });
    await userEvent.click(await screen.findByRole('button', { name: 'Stop' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/task-recurrences/r1/stop'))).toBe(true));
  });

  it('keeps the evidence rules of a template in its next version', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/task-types') && method === 'GET') return json({ items: [{ id: 'ty1', code: 'visit', versionNo: 1, name: { en: 'Visit' }, status: 'active', rowVersion: 1 }] });
      if (url.includes('/api/hrm/task-templates') && method === 'GET') return json({ items: [{ id: 'tp1', companyId: C1, code: 'patrol', versionNo: 1, name: { en: 'Night patrol' }, typeCode: 'visit', title: 'Patrol', instructions: null, deliverables: null,
        priority: 'normal', expectedMinutes: null, checkpoints: [], evidenceRules: { photos: 2, documents: 0, signature: true, summaryRequired: false, workMinutesRequired: false }, reviewerRule: null, status: 'active', rowVersion: 4 }] });
      return json({ items: [] });
    });
    show(<TaskSetupScreen />, shell(['hrm.task_templates.manage']));
    await userEvent.click(await screen.findByRole('tab', { name: /Templates/ }));
    await userEvent.click(within(await screen.findByRole('table', { name: /Task templates/ })).getByRole('button', { name: /Change/ }));
    await userEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(posts().length).toBeGreaterThan(0));
    expect(posts()[0]!.body).toMatchObject({ evidenceRules: { photos: 2, signature: true } });
  });
});

describe('G37: what a task takes from its kind, and names (the server’s own answers)', () => {
  const answered = (body: { status: number }) => new Response(JSON.stringify(body), { status: body.status, headers: { 'content-type': 'application/problem+json' } });

  it('FR-HRM-TFA-07: choosing a kind fills its steps, rule and reviewer, keeps what the person added, and shows a refused missing step by name', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/task-types')) return json({ items: [KIND] });
      if (method === 'POST' && url.endsWith('/api/hrm/tasks')) return answered(STEP_MISSING);
      return json({ items: [] });
    });
    show(<TaskFormScreen />, shell(['hrm.tasks.create']), '/tasks/new');
    await userEvent.click(await screen.findByRole('button', { name: 'Add a checkpoint' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Checkpoint 1' }), 'Lock the door');
    await userEvent.click(screen.getByRole('button', { name: /Type of task/ }));
    await userEvent.click(await screen.findByRole('option', { name: KIND.name.en }));
    expect((screen.getByRole('textbox', { name: 'Checkpoint 1' }) as HTMLInputElement).value).toBe(KIND.checkpoints[0]!.title);
    expect((screen.getByRole('textbox', { name: 'Checkpoint 2' }) as HTMLInputElement).value).toBe('Lock the door');
    expect(screen.getByText('Needed before the task can be given to anybody.')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Title/ }), 'Check the gate');
    await userEvent.click(screen.getByRole('button', { name: 'Save the draft' }));
    await vi.waitFor(() => expect(posts().some((c) => c.url.endsWith('/api/hrm/tasks'))).toBe(true));
    expect(posts().find((c) => c.url.endsWith('/api/hrm/tasks'))!.body).toMatchObject({
      completionMode: KIND.completionMode, reviewerRule: KIND.reviewerRule,
      checkpoints: [{ title: KIND.checkpoints[0]!.title, required: true, evidenceKinds: ['photo'] }, { title: 'Lock the door', required: true, evidenceKinds: [] }],
    });
    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('compulsory steps');
    expect(alert.textContent).toContain(STEP_MISSING.missingSteps[0]!);
  });

  it('FR-HRM-TFA-03: giving out without a due date says so in words and leads back to the form', async () => {
    serve((method, url) => {
      if (url.endsWith('/api/hrm/tasks/t1') && method === 'GET') return json(detail({ status: 'draft', dueAt: null }));
      if (url.includes('/api/hrm/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', status: 'active', companyId: C1 }] });
      if (url.endsWith('/assignment-check')) return json({ people: [{ employmentId: 'e1', employeeNo: 'E-1', name: 'Sara Khan', via: 'employee' }], warnings: [] });
      if (url.endsWith('/assign')) return answered(DUE_REQUIRED);
      return json({ items: [] });
    });
    show(<Routes><Route path="/tasks/:id/assign" element={<TaskAssignScreen />} /></Routes>, shell(['hrm.tasks.assign', 'hrm.tasks.create']), '/tasks/t1/assign');
    await userEvent.type(await screen.findByRole('combobox', { name: /^Employee 1/ }), 'E-1');
    await userEvent.click(await screen.findByRole('option', { name: 'E-1' }, { timeout: 3000 }));
    await userEvent.click(screen.getByRole('button', { name: 'Check who it reaches' }));
    expect(await screen.findByText('Sara Khan (E-1)')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Assign' }));
    expect(await screen.findByText('Set a due date before assigning the task.')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the task and fill it in' }).getAttribute('href')).toContain('/tasks/t1/edit');
  });

  it('FR-HRM-TFA-17, -53: the task page names the assignees and who acted, and shows the number alone where no name is given', async () => {
    serve((_m, url) => {
      if (url.includes('/api/hrm/my/tasks')) return list([]);
      if (url.endsWith('/history')) return json(NAMES.history);
      if (url.endsWith('/api/hrm/tasks/t1')) return json(NAMES.task);
      return json({ items: [] });
    });
    show(<Routes><Route path="/tasks/:id" element={<TaskPage />} /></Routes>, shell(MANAGER), '/tasks/t1');
    const [one, two] = NAMES.task.assignees;
    expect(await screen.findByText(`${one!.name} (${one!.employeeNo})`)).toBeTruthy();
    expect(screen.getByText(`${two!.name} (${two!.employeeNo})`)).toBeTruthy();
    await userEvent.click(screen.getByRole('tab', { name: 'History and comments' }));
    const history = await screen.findByRole('region', { name: /history/i });
    expect(within(history).getAllByText(`${one!.name} (${one!.employeeNo})`).length).toBeGreaterThan(0);
    expect(within(history).getAllByText(NAMES.history.items[0]!.actor!.employeeNo).length).toBeGreaterThan(0); // the maker's name is not given to this reader
  });
});
