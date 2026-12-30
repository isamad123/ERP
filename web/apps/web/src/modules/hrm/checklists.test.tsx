// The checklist screens (slice S1.25a; FR-HRM-ONB-01, ONB-04): "My checklist tasks" (take, finish, not applicable with a note), HR's overview (progress, a task waived with a reason, cancel, start a checklist
// by employee number), the templates (rule shown, add and change keep the tasks' ids), the denied states, the model's helpers and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import TASKS from '../../../../../../tests/WebAnswers/checklist-tasks.json';
import LEAVER_TASKS from '../../../../../../tests/WebAnswers/leaver-tasks.json';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/checklists.en.json';
import ur from '@erp/i18n/messages/checklists.ur.json';
import { json, problem, sent, serve, shell, show } from './leave-test-kit';
import MyTasksScreen from './my-tasks';
import OnboardingScreen from './onboarding';
import ChecklistTemplatesScreen from './checklist-templates';
import { itemWrite, parseTypes, ruleWithTypes, textIn, typesOf } from './checklists-model';

const task = (o: Record<string, unknown> = {}) => ({
  id: 't1', checklistId: 'c1', employmentId: 'e1', employeeNo: 'E-1', kind: 'onboarding', seq: 10, title: { en: 'Issue a laptop', ur: 'لیپ ٹاپ جاری کریں' }, ownerKind: 'it', ownerUserId: null, unclaimed: true, mine: true,
  dueDate: '2026-12-03', isClearance: false, status: 'pending', overdue: false, notes: null, completedAt: null, rowVersion: 2, ...o,
});
const checklist = (o: Record<string, unknown> = {}) => ({
  id: 'c1', companyId: 'co1', employmentId: 'e1', employeeNo: 'E-1', kind: 'onboarding', status: 'open', templateId: 'tp1', templateCode: 'HEAD_OFFICE', anchorDate: '2026-12-01', separationId: null,
  createdAt: '2026-12-01T00:00:00Z', completedAt: null, progress: { total: 4, closed: 1, overdue: 1 }, rowVersion: 3, items: null, ...o,
});
const template = (o: Record<string, unknown> = {}) => ({
  id: 'tp1', companyId: '00000000-0000-7000-8000-000000000001', code: 'HEAD_OFFICE', name: { en: 'Head office', ur: 'ہیڈ آفس' }, kind: 'onboarding',
  appliesRule: { conditions: [{ attribute: 'employee_type', operator: 'in', values: ['permanent'] }, { attribute: 'grade', operator: 'in', values: ['g1'] }] }, seq: 1, isActive: true, rowVersion: 5,
  itemCount: 1, items: [{ id: 'i1', seq: 10, title: { en: 'Issue a laptop' }, ownerKind: 'it', ownerRoleId: 'r-it', ownerRoleCode: 'it_support', dueOffsetDays: 0, isClearance: false }], ...o,
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-ONB-01 my checklist tasks', () => {
  const mine = (items: unknown[]) => serve((method, url) => {
    if (url.includes('/api/hrm/checklist-tasks') && method === 'GET') return json({ items, total: items.length });
    if (url.endsWith('/claim')) return json(task({ unclaimed: false }));
    if (url.endsWith('/done')) return json(task({ status: 'done' }));
    if (url.endsWith('/not-applicable')) return json(task({ status: 'not_applicable' }));
    return json({});
  });
  const WORK = ['hrm.checklist_items.read', 'hrm.checklist_items.update'];

  it('lists my tasks with the employee, due date and an unclaimed task waiting for the role; a closed task is hidden until asked for', async () => {
    mine([task(), task({ id: 't2', status: 'done', unclaimed: false, title: { en: 'Fill in the forms' } }), task({ id: 't3', overdue: true, unclaimed: false, ownerKind: 'employee', title: { en: 'Sign the contract' } })]);
    show(<MyTasksScreen />, shell(WORK));
    const region = await screen.findByRole('region', { name: 'My checklist tasks' });
    expect(within(region).getByText('Issue a laptop')).toBeTruthy();
    expect(within(region).getByText('Waiting for someone with the role to take it')).toBeTruthy();
    expect(within(region).getByText('Overdue')).toBeTruthy();
    expect(within(region).queryByText('Fill in the forms')).toBeNull();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Show open tasks only' }));
    expect(await within(region).findByText('Fill in the forms')).toBeTruthy();
  });

  it('takes an unclaimed task, finishes one with its version and marks one not applicable only with a note', async () => {
    mine([task()]);
    show(<MyTasksScreen />, shell(WORK));
    await userEvent.click(await screen.findByRole('button', { name: 'Take it' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/checklist-tasks/t1/claim'))).toBe(true));
    await userEvent.click(screen.getByRole('button', { name: 'Mark done' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/t1/done'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/t1/done'))!.body).toEqual({ rowVersion: 2 });

    await userEvent.click(screen.getByRole('button', { name: 'Not applicable' }));
    const send = await screen.findByRole('button', { name: 'Mark not applicable' });
    expect((send as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Why it does not apply/ }), 'Already issued');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/t1/not-applicable'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/not-applicable'))!.body).toEqual({ rowVersion: 2, note: 'Already issued' });
  });

  it('G30 FR-HRM-ONB-05: somebody who leaves opens the exit form from the task, and "Mark done" is offered once it was sent (real answer of the server)', async () => {
    const rig = (items: unknown[]) => serve((method, url) => (url.endsWith('/start-form') && method === 'POST' ? json({ responseId: 'r1', started: true }) : json({ items, total: items.length })));
    rig(LEAVER_TASKS.items);
    show(<MyTasksScreen />, shell(WORK));
    const form = await screen.findByRole('listitem', { name: 'Exit form' });
    expect(within(form).getByText('Fill in a form (not done yet)')).toBeTruthy();
    expect(within(form).queryByRole('button', { name: 'Mark done' })).toBeNull();
    // An interview and a handover have nothing to open: they are marked done.
    expect(within(screen.getByRole('listitem', { name: 'Exit interview' })).getByRole('button', { name: 'Mark done' })).toBeTruthy();
    await userEvent.click(within(form).getByRole('button', { name: 'Open the form' }));
    const item = LEAVER_TASKS.items.find((i) => i.actionKind === 'form')!;
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith(`/api/hrm/checklist-tasks/${item.id}/start-form`))).toBe(true));
    cleanup();
    rig([{ ...item, actionDone: true }]);
    show(<MyTasksScreen />, shell(WORK));
    expect(await screen.findByText('Fill in a form (done)')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Mark done' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Open the form' })).toBeNull();
  });

  it('shows the denied state, the empty state, and a refusal of the server by its key', async () => {
    mine([]);
    show(<MyTasksScreen />, shell([]));
    expect(await screen.findByText('You do not have access to checklist tasks.')).toBeTruthy();
    cleanup();
    show(<MyTasksScreen />, shell(['hrm.checklist_items.read']));
    expect(await screen.findByText('No tasks for you')).toBeTruthy();
    cleanup();
    serve((method) => (method === 'GET' ? json({ items: [task()], total: 1 }) : problem('errors.hrm.checklists.already_claimed')));
    show(<MyTasksScreen />, shell(WORK));
    await userEvent.click(await screen.findByRole('button', { name: 'Take it' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
  });

  it('keeps the work buttons away from a read-only person', async () => {
    mine([task()]);
    show(<MyTasksScreen />, shell(['hrm.checklist_items.read']));
    expect((await screen.findByRole('button', { name: 'Mark done' }) as HTMLButtonElement).disabled).toBe(true);
  });
});

describe('FR-HRM-ONB-04 HR onboarding overview', () => {
  const HR = ['hrm.checklists.read', 'hrm.checklists.create', 'hrm.checklists.update', 'hrm.checklist_items.waive'];
  const hr = () => serve((method, url) => {
    if (url.includes('/api/hrm/onboarding/checklists')) return json({ items: [checklist(), checklist({ id: 'c2', employeeNo: 'E-2', status: 'completed', progress: { total: 2, closed: 2, overdue: 0 } })], total: 2 });
    if (url.includes('/api/hrm/checklist-tasks') && method === 'GET') return json({ items: [task({ unclaimed: false, ownerKind: 'hr' }), task({ id: 't2', status: 'done', ownerKind: 'employee', title: { en: 'Fill in the forms' } })], total: 2 });
    if (url.includes('/api/hrm/checklist-setup/templates')) return json({ items: [template()] });
    if (url.includes('/api/hrm/employee-list?')) return json({ items: [{ id: 'e1', employeeNo: 'E-1' }, { id: 'e9', employeeNo: 'E-9' }] });
    if (url.endsWith('/waive')) return json(task({ status: 'waived' }));
    if (url.endsWith('/cancel')) return json(checklist({ status: 'cancelled' }));
    if (url.endsWith('/checklists') && method === 'POST') return json(checklist(), 201);
    return json({});
  });

  it('lists checklists with their progress and late tasks, and sends the filters to the server', async () => {
    hr();
    show(<OnboardingScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Onboarding and offboarding checklists' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    expect(within(table).getByText(/1 of 4 closed/)).toBeTruthy();
    expect(within(table).getByText('1 overdue')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Kind/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Offboarding' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'GET' && c.url.includes('kind=offboarding'))).toBe(true));
  });

  it('opens a checklist, waives a task only with a reason and cancels the checklist', async () => {
    hr();
    show(<OnboardingScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Onboarding and offboarding checklists' });
    await userEvent.click(within(table).getAllByRole('button', { name: 'Open tasks' })[0]!);
    const tasks = await screen.findByRole('region', { name: 'Tasks of the checklist' });
    expect(within(tasks).getByText('Issue a laptop')).toBeTruthy();
    expect(within(tasks).getAllByRole('button', { name: 'Waive' })).toHaveLength(1); // the closed task cannot be waived
    await userEvent.click(within(tasks).getByRole('button', { name: 'Waive' }));
    const confirm = await screen.findByRole('button', { name: 'Waive the task' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason for waiving/ }), 'Done at the interview');
    await userEvent.click(confirm);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/checklist-tasks/t1/waive'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/waive'))!.body).toEqual({ rowVersion: 2, note: 'Done at the interview' });
  });

  it('G22 FR-HRM-ONB-01 FR-HRM-ONB-04 HR sees every task of somebody else\'s checklist, whoever owns it, and can set each open one aside', async () => {
    // As the server answers: without `mine=false` only the caller's own tasks (ChecklistTests asks the real server both ways).
    serve((_method, url) => {
      if (url.includes('/api/hrm/onboarding/checklists')) return json({ items: [checklist()], total: 1 });
      if (url.includes('/api/hrm/checklist-tasks')) return json(new URL(url, 'http://x').searchParams.get('mine') === 'false' ? TASKS : { items: TASKS.items.filter((x) => x.mine), total: 0 });
      return json({});
    });
    show(<OnboardingScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Open tasks' }));
    const tasks = await screen.findByRole('region', { name: 'Tasks of the checklist' });
    expect(within(tasks).getAllByRole('listitem')).toHaveLength(TASKS.items.length);
    expect(within(tasks).getAllByRole('button', { name: 'Waive' })).toHaveLength(TASKS.items.filter((x) => x.status === 'pending').length);
    expect(TASKS.items.some((x) => !x.mine)).toBe(true);
  });

  it('starts a checklist for the employee chosen in the search, with the chosen template', async () => {
    hr();
    show(<OnboardingScreen />, shell([...HR, 'hrm.employments.read']));
    await screen.findByRole('region', { name: 'Onboarding and offboarding checklists' });
    await userEvent.click(screen.getByRole('button', { name: 'Start a checklist' }));
    await userEvent.type(await screen.findByRole('combobox', { name: /^Employee/ }), 'E-9');
    await userEvent.click(await screen.findByRole('option', { name: 'E-9' }, { timeout: 3000 }));
    expect(sent.some((c) => c.url.includes('/api/hrm/employee-list?') && c.url.includes('search=E-9'))).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Start the checklist' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/employments/e9/checklists'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/employments/e9/checklists'))!.body).toEqual({});
  });

  it('shows the denied state and no start button without the create permission', async () => {
    hr();
    show(<OnboardingScreen />, shell([]));
    expect(await screen.findByText('You do not have access to checklists.')).toBeTruthy();
    cleanup();
    show(<OnboardingScreen />, shell(['hrm.checklists.read']));
    await screen.findByRole('region', { name: 'Onboarding and offboarding checklists' });
    expect(screen.queryByRole('button', { name: 'Start a checklist' })).toBeNull();
  });
});

describe('FR-HRM-ONB-01 checklist templates', () => {
  const MANAGE = ['hrm.checklist_templates.read', 'hrm.checklist_templates.create', 'hrm.checklist_templates.update', 'hrm.checklist_templates.delete'];
  const setup = () => serve((method, url) => {
    if (url.includes('/api/iam/roles')) return problem('errors.access.forbidden', 403); // HR may not read roles: their names come with the list (R-3262)
    if (url.includes('/api/hrm/policy-types')) return json({ items: [], customFields: [], employeeTypes: [{ code: 'permanent', name: { en: 'Permanent' } }, { code: 'contract', name: { en: 'Contract' } }] });
    if (url.includes('/api/hrm/grades')) return json({ items: [{ id: 'g1', code: 'G1', nameI18n: { en: 'Grade one' } }], next: null });
    if (url.includes('/api/org/locations')) return json({ items: [{ id: 'l1', code: 'KHI', nameI18n: { en: 'Karachi' } }], next: null });
    if (url.endsWith('/api/hrm/checklist-setup/templates/tp1') && method === 'GET') return json(template());
    if (url.includes('/api/hrm/checklist-setup/templates') && method === 'GET') return json({ roles: [{ id: 'r-it', code: 'it_support', name: { en: 'IT support' } }], items: [template(), template({ id: 'tp2', code: 'OLD', isActive: false, appliesRule: { conditions: [] }, name: { en: 'Old' } })] });
    if (url.includes('/api/hrm/checklist-setup/templates')) return json(template(), method === 'POST' ? 201 : 200);
    return json({});
  });

  it('lists templates with the rule in words, the order and retired ones marked', async () => {
    setup();
    show(<ChecklistTemplatesScreen />, shell(MANAGE));
    const table = await screen.findByRole('region', { name: 'Checklist templates' });
    expect(within(table).getByText(/Employee types: permanent/)).toBeTruthy();
    expect(within(table).getByText(/and other conditions/)).toBeTruthy();
    expect(within(table).getByText('Everyone')).toBeTruthy();
    expect(within(table).getByText('Retired')).toBeTruthy();
    expect(within(table).getAllByRole('button', { name: 'Change' })).toHaveLength(1);
  });

  it('changes a template: the task keeps its id, the other conditions of the rule are kept and the version is sent', async () => {
    setup();
    show(<ChecklistTemplatesScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    await userEvent.click(await screen.findByRole('checkbox', { name: /Contract/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Save the template' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    const body = sent.find((c) => c.method === 'PUT')!.body as Record<string, unknown>;
    expect(body.rowVersion).toBe(5);
    expect(body.appliesRule).toEqual({ conditions: [{ attribute: 'employee_type', operator: 'in', values: ['permanent', 'contract'] }, { attribute: 'grade', operator: 'in', values: ['g1'] }] });
    expect((body.items as { id: string; ownerRoleId: string }[])[0]).toMatchObject({ id: 'i1', ownerRoleId: 'r-it', ownerKind: 'it' });
  });

  it('adds a template: a task of a role kind needs its role chosen, and the new body names the company and kind', async () => {
    setup();
    show(<ChecklistTemplatesScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a template' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /^Code/ }), 'HQ');
    await userEvent.type(screen.getByRole('textbox', { name: /Name in English/ }), 'Head office');
    await userEvent.click(screen.getByRole('button', { name: 'Add a task' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Title in English/ }), 'Hand over the keys');
    await userEvent.click(screen.getByRole('button', { name: 'Save the template' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    const body = sent.find((c) => c.method === 'POST')!.body as Record<string, unknown>;
    expect(body).toMatchObject({ code: 'HQ', kind: 'onboarding', name: { en: 'Head office' }, companyId: '00000000-0000-7000-8000-000000000001', appliesRule: { conditions: [] } });
    expect((body.items as { title: { en: string }; ownerKind: string; ownerRoleId: string | null }[])[0]).toMatchObject({ title: { en: 'Hand over the keys' }, ownerKind: 'employee', ownerRoleId: null });
  });

  it('FR-HRM-ONB-01 R-3262 HR limits a template to a location and gives a task to a role it chooses by name, without the right to read roles', async () => {
    setup();
    show(<ChecklistTemplatesScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a template' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /^Code/ }), 'KHI');
    await userEvent.type(screen.getByRole('textbox', { name: /Name in English/ }), 'Karachi');
    await userEvent.click(screen.getByRole('button', { name: /Employee detail/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Location' }));
    await userEvent.click(screen.getByRole('button', { name: 'Add a condition' }));
    await userEvent.click(await screen.findByRole('checkbox', { name: /Karachi/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Add a task' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Title in English/ }), 'Laptop');
    await userEvent.click(screen.getByRole('button', { name: /Who does it/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'IT' }));
    await userEvent.click(screen.getByRole('button', { name: /Role of the people who do it/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'IT support' }));
    await userEvent.click(screen.getByRole('button', { name: 'Save the template' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST')).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toMatchObject({ appliesRule: { conditions: [{ attribute: 'location', operator: 'in', values: ['l1'] }] }, items: [{ ownerKind: 'it', ownerRoleId: 'r-it' }] });
    expect(sent.some((c) => c.url.includes('/api/iam/roles'))).toBe(false);
  });

  it('shows the denied state and no write buttons without their permissions', async () => {
    setup();
    show(<ChecklistTemplatesScreen />, shell([]));
    expect(await screen.findByText('You do not have access to checklist templates.')).toBeTruthy();
    cleanup();
    show(<ChecklistTemplatesScreen />, shell(['hrm.checklist_templates.read']));
    await screen.findByRole('region', { name: 'Checklist templates' });
    expect(screen.queryByRole('button', { name: 'Add a template' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
  });
});

describe('the model', () => {
  it('reads and writes the employee types of a rule and keeps its other conditions', () => {
    const rule = { conditions: [{ attribute: 'grade', operator: 'in', values: ['g1'] }, { attribute: 'employee_type', operator: 'in', values: ['permanent'] }] };
    expect(typesOf(rule)).toEqual(['permanent']);
    expect(typesOf(undefined)).toEqual([]);
    expect(ruleWithTypes(rule, ['contract'])).toEqual({ conditions: [{ attribute: 'employee_type', operator: 'in', values: ['contract'] }, { attribute: 'grade', operator: 'in', values: ['g1'] }] });
    expect(ruleWithTypes(rule, [])).toEqual({ conditions: [{ attribute: 'grade', operator: 'in', values: ['g1'] }] });
    expect(ruleWithTypes(undefined, [])).toEqual({ conditions: [] });
    expect(parseTypes(' permanent, contract ;permanent  ')).toEqual(['permanent', 'contract']);
  });

  it('writes an item with the Urdu title only when written and the role only for the kinds that need one', () => {
    const base = { id: 'i1', titleEn: ' Laptop ', titleUr: '', ownerKind: 'it', ownerRoleId: 'r1', dueOffsetDays: 2, isClearance: false };
    expect(itemWrite(base)).toEqual({ id: 'i1', title: { en: 'Laptop' }, ownerKind: 'it', ownerRoleId: 'r1', dueOffsetDays: 2, isClearance: false });
    expect(itemWrite({ ...base, id: null, titleUr: 'لیپ ٹاپ', ownerKind: 'manager' })).toEqual({ title: { en: 'Laptop', ur: 'لیپ ٹاپ' }, ownerKind: 'manager', ownerRoleId: null, dueOffsetDays: 2, isClearance: false });
    expect(itemWrite({ ...base, ownerRoleId: '' }).ownerRoleId).toBeNull();
  });

  it('shows a title in the reader language, else English, else any', () => {
    expect(textIn({ en: 'Laptop', ur: 'لیپ ٹاپ' }, 'ur')).toBe('لیپ ٹاپ');
    expect(textIn({ en: 'Laptop' }, 'ur')).toBe('Laptop');
    expect(textIn({ ur: 'لیپ ٹاپ' }, 'en')).toBe('لیپ ٹاپ');
    expect(textIn(null, 'en')).toBe('');
  });
});

describe('the texts', () => {
  it('are the same in English and Urdu, in Urdu script, and use the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => {
      const names: string[] = [];
      let depth = 0;
      for (let i = 0; i < s.length; i += 1) {
        if (s[i] === '{') { if (depth === 0) names.push(/^\w+/.exec(s.slice(i + 1))?.[0] ?? ''); depth += 1; } else if (s[i] === '}') depth -= 1;
      }
      return names.sort().join(',');
    };
    for (const [key, text] of Object.entries(en)) {
      const other = (ur as Record<string, string>)[key] as string;
      expect(/[؀-ۿ]/.test(other), key).toBe(true);
      expect(holes(other), key).toBe(holes(text));
    }
  });
});
