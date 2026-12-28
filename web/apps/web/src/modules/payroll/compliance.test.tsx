// The compliance screens (slice S1.46a; FR-HRM-CPL-01, CPL-02, CPL-04): the month calendar and the task list (reminders are the server's), filing with a proof file, not applicable with a reason, the obligations
// (reminder days checked, the server's refusals shown), the registers (templates, the runner's empty states and its columns), the preview of a staged pack release, the denied states and the texts.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/compliance.en.json';
import ur from '@erp/i18n/messages/compliance.ur.json';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { todayIn } from '../hr/policies-model';
import ComplianceScreen from './compliance';
import { ComplianceWidget } from './compliance-widget';

const THIS_MONTH = todayIn('Asia/Karachi').slice(0, 7);
const task = (o: Record<string, unknown> = {}) => ({
  id: 't1', companyId: 'co1', obligationId: 'o1', obligationCode: 'RET1', obligationName: { en: 'Monthly return', ur: 'ماہانہ گوشوارہ' }, authority: 'Test authority', ownerRoleId: null, periodLabel: '2026-11',
  periodStart: '2026-11-01', periodEnd: '2026-11-30', dueDate: `${THIS_MONTH}-15`, status: 'upcoming', effectiveStatus: 'due', daysToDue: 3, ownerUserId: null, filedOn: null, evidenceFileId: null, note: null, mayAct: true,
  templateCode: null, rowVersion: 4, ...o,
});
const obligation = (o: Record<string, unknown> = {}) => ({
  id: 'o1', companyId: 'co1', code: 'RET1', name: { en: 'Monthly return' }, authority: 'Test authority', recurrence: { frequency: 'monthly', anchorMonth: 1, dueMonthsAfter: 1, dueDay: 15 }, leadDays: [30, 7],
  ownerRoleId: 'r1', ownerRoleCode: 'compliance_officer', templateCode: null, startsOn: null, endsOn: null, description: null, source: 'tenant', isActive: true, openTasks: 3, rowVersion: 2, ...o,
});
const template = (o: Record<string, unknown> = {}) => ({
  id: 'tp1', companyId: 'co1', code: 'MUSTER', name: { en: 'Muster of the company' }, kind: 'register', registerKind: 'muster_roll', authority: null, fileType: 'csv',
  layout: { columns: [{ field: 'employeeNo', label: { en: 'Staff number' } }, { field: 'presentDays', label: { en: 'Days present' } }] }, source: 'tenant', versionNo: 2, isActive: true, rowVersion: 3, ...o,
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const READ = ['hrm.compliance_tasks.read'];
const WORK = [...READ, 'hrm.compliance_tasks.update'];
const ADMIN = [...WORK, 'hrm.compliance_obligations.read', 'hrm.compliance_obligations.create', 'hrm.compliance_obligations.update', 'hrm.compliance_obligations.delete', 'hrm.statutory_return_templates.read',
  'hrm.statutory_return_templates.create', 'hrm.statutory_return_templates.update', 'hrm.statutory_return_templates.delete', 'hrm.compliance_registers.run', 'cfg.installed_packs.read'];

const serveAll = (extra?: (method: string, url: string, body: Record<string, unknown> | undefined) => Response | null) => serve((method, url, body) => {
  const own = extra?.(method, url, body);
  if (own) return own;
  if (url.includes('/api/hrm/compliance/tasks') && method === 'GET') return json({ items: [task(), task({ id: 't2', obligationName: { en: 'Yearly statement' }, effectiveStatus: 'overdue', status: 'overdue', periodLabel: '2026', daysToDue: -2 }), task({ id: 't3', status: 'filed', effectiveStatus: 'filed', obligationName: { en: 'Old filing' } })], total: 3 });
  if (url.includes('/api/hrm/compliance/obligations') && method === 'GET') return json({ roles: [{ id: 'r1', code: 'compliance_officer', name: { en: 'Compliance officer' } }], items: [obligation(), obligation({ id: 'o2', code: 'PACK1', source: 'pack', isActive: true, openTasks: 0, leadDays: [], ownerRoleId: null, ownerRoleCode: null })] });
  if (url.includes('/api/hrm/compliance/templates') && method === 'GET') return json({ items: [template(), template({ id: 'tp2', code: 'WAGES', registerKind: 'wage_register', name: { en: 'Wage register' } }), template({ id: 'tp3', code: 'RET', kind: 'return', registerKind: null, source: 'pack' })] });
  if (url.includes('/api/iam/roles')) return problem('errors.access.forbidden', 403); // the roles come with the obligations (R-3262)
  return json({});
});

describe('FR-HRM-CPL-01 the calendar and the task list', () => {
  it('shows this month with each task on its due date, and asks the server for the month the person moves to', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(READ));
    const calendar = await screen.findByRole('region', { name: 'Calendar of due dates' });
    expect(await within(calendar).findByText(/Monthly return · 2026-11/)).toBeTruthy();
    expect(within(calendar).getAllByText('Due').length).toBeGreaterThan(0);
    expect(sent.some((c) => c.url.includes(`from=${THIS_MONTH}-01`))).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Next month' }));
    await vi.waitFor(() => expect(sent.filter((c) => c.url.includes('/compliance/tasks')).length).toBeGreaterThan(1));
    expect(sent.filter((c) => c.url.includes('/compliance/tasks')).at(-1)!.url).not.toContain(`from=${THIS_MONTH}-01`);
  });

  it('lists open tasks with their status, hides the filed ones until asked, and the mine filter goes to the server', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tasks' }));
    const table = await screen.findByRole('region', { name: 'Compliance tasks' });
    expect(within(table).getByText('Yearly statement')).toBeTruthy();
    expect(within(table).getByText('Overdue')).toBeTruthy();
    expect(within(table).queryByText('Old filing')).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: /Show/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Filed' }));
    expect(await within(table).findByText('Old filing')).toBeTruthy();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Only the tasks asked of me' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('mine=true'))).toBe(true));
  });

  it('files a task with its proof: the file is uploaded to the task, then the task is filed with that file and its version', async () => {
    serveAll((method, url) => {
      if (url.endsWith('/api/doc/attachments') && method === 'POST') return json({ id: 'f1', fileName: 'proof.pdf' }, 201);
      if (url.endsWith('/t1/file')) return json(task({ status: 'filed', effectiveStatus: 'filed' }));
      return null;
    });
    show(<ComplianceScreen />, shell(READ));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tasks' }));
    const table = await screen.findByRole('region', { name: 'Compliance tasks' });
    await userEvent.click(within(table).getAllByRole('button', { name: 'Open' })[0]!);
    await userEvent.click(await screen.findByRole('button', { name: 'File with proof' }));
    const send = await screen.findByRole('button', { name: 'File the task' });
    expect((send as HTMLButtonElement).disabled).toBe(true); // no file, no filing
    await userEvent.upload(screen.getByTestId('proof-input'), new File(['pdf'], 'proof.pdf', { type: 'application/pdf' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Reference or note' }), 'Ref 42');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/t1/file'))).toBe(true));
    const upload = sent.find((c) => c.url.endsWith('/api/doc/attachments'))!;
    expect((upload.body as unknown as FormData).get('OwnerType')).toBe('hrm.compliance_tasks');
    expect((upload.body as unknown as FormData).get('OwnerId')).toBe('t1');
    expect(sent.find((c) => c.url.endsWith('/t1/file'))!.body).toEqual({ fileId: 'f1', note: 'Ref 42', rowVersion: 4 });
  });

  it('shows the server\'s reason when the proof is not accepted, and keeps the task open', async () => {
    serveAll((method, url) => {
      if (url.endsWith('/api/doc/attachments') && method === 'POST') return json({ id: 'f1', fileName: 'proof.pdf' }, 201);
      if (url.endsWith('/t1/file')) return problem('errors.hrm.compliance.proof_not_clean');
      return null;
    });
    show(<ComplianceScreen />, shell(WORK));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tasks' }));
    await userEvent.click(within(await screen.findByRole('region', { name: 'Compliance tasks' })).getAllByRole('button', { name: 'Open' })[0]!);
    await userEvent.click(await screen.findByRole('button', { name: 'File with proof' }));
    await userEvent.upload(screen.getByTestId('proof-input'), new File(['pdf'], 'proof.pdf', { type: 'application/pdf' }));
    await userEvent.click(screen.getByRole('button', { name: 'File the task' }));
    expect(await screen.findByText(/not passed the virus scan yet|could not be saved|Something went wrong/)).toBeTruthy();
    expect(screen.getByRole('button', { name: 'File the task' })).toBeTruthy();
  });

  it('marks a task not applicable only with a reason, and takes or gives back a task', async () => {
    serveAll((_method, url) => (url.endsWith('/t1/not-applicable') || url.endsWith('/t1/assign') ? json(task({ status: 'not_applicable' })) : null));
    show(<ComplianceScreen />, shell(WORK));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tasks' }));
    const open = async () => userEvent.click(within(await screen.findByRole('region', { name: 'Compliance tasks' })).getAllByRole('button', { name: 'Open' })[0]!);
    await open();
    await userEvent.click(await screen.findByRole('button', { name: 'Take this task' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/t1/assign'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/t1/assign'))!.body).toEqual({ ownerUserId: 'u-hr', rowVersion: 4 });
    await open();
    await userEvent.click(await screen.findByRole('button', { name: 'Not applicable' }));
    const send = await screen.findByRole('button', { name: 'Mark not applicable' });
    expect((send as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Why does this not apply/ }), 'No staff there');
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/t1/not-applicable'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/t1/not-applicable'))!.body).toEqual({ reason: 'No staff there', rowVersion: 4 });
  });

  it('G1 B98: offers no work the server says is not theirs, whatever rights they hold, and shows the denied state to a person without the right', async () => {
    serveAll((_m, url) => (url.includes('/tasks') ? json({ items: [task({ mayAct: false })] }) : null));
    show(<ComplianceScreen />, shell(WORK));
    await userEvent.click(await screen.findByRole('tab', { name: 'Tasks' }));
    await userEvent.click(within(await screen.findByRole('region', { name: 'Compliance tasks' })).getAllByRole('button', { name: 'Open' })[0]!);
    expect((await screen.findAllByRole('button', { name: 'Close' })).length).toBeGreaterThan(0);
    expect(screen.queryByRole('button', { name: 'File with proof' })).toBeNull();
    expect(screen.queryByRole('tab', { name: 'Obligations' })).toBeNull();
    cleanup();
    show(<ComplianceScreen />, shell([]));
    expect(await screen.findByText('You do not have access to the compliance calendar.')).toBeTruthy();
  });

  it('says so when nothing is due and when the server fails', async () => {
    serve((method, url) => (url.includes('/compliance/tasks') && method === 'GET' ? json({ items: [], total: 0 }) : json({})));
    show(<ComplianceScreen />, shell(READ));
    expect(await screen.findByText('Nothing is due this month')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.access.forbidden', 403));
    show(<ComplianceScreen />, shell(READ));
    expect(await screen.findByText('The compliance data could not be loaded.')).toBeTruthy();
  });
});

describe('FR-HRM-CPL-01 the obligations', () => {
  it('lists the obligations with their recurrence, reminder days, owner role and the pack\'s mark', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Obligations' }));
    const table = await screen.findByRole('region', { name: 'Compliance obligations' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    expect(within(table).getByText('30, 7')).toBeTruthy();
    expect(within(table).getByText('compliance_officer')).toBeTruthy();
    expect(within(table).getByText('Pack')).toBeTruthy();
    expect(within(table).getAllByText('none').length).toBeGreaterThan(0);
  });

  it('adds an obligation with the recurrence and reminder days typed, and refuses bad reminder days before sending', async () => {
    serveAll((method, url) => (url.endsWith('/api/hrm/compliance/obligations') && method === 'POST' ? json(obligation(), 201) : null));
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Obligations' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add an obligation' }));
    const dialog = await screen.findByRole('dialog', { name: 'New obligation' });
    const save = within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Code/ }), 'MY1');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'My return');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Authority/ }), 'My authority');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reminder days/ }), '0');
    expect(within(dialog).getByText('Whole numbers from 1 to 90, at most six, none twice.')).toBeTruthy();
    expect(save.disabled).toBe(true);
    await userEvent.clear(within(dialog).getByRole('textbox', { name: /Reminder days/ }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reminder days/ }), '7, 30');
    await userEvent.click(save);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/obligations'))).toBe(true));
    const body = sent.find((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/obligations'))!.body!;
    expect(body).toMatchObject({ code: 'MY1', name: { en: 'My return' }, authority: 'My authority', leadDays: [30, 7], recurrence: { frequency: 'monthly', anchorMonth: 1, dueMonthsAfter: 1, dueDay: 15 }, ownerRoleId: null });
  });

  it('S1.54b G5: a weekly obligation asks for the last day of the week and the days after it, and sends only those', async () => {
    serveAll((method, url) => (url.endsWith('/api/hrm/compliance/obligations') && method === 'POST' ? json(obligation({ recurrence: { frequency: 'weekly', weekEndsOn: 7, dueDaysAfter: 7 } }), 201) : null));
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Obligations' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add an obligation' }));
    const dialog = await screen.findByRole('dialog', { name: 'New obligation' });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Code/ }), 'WK1');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'Weekly deposit');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Authority/ }), 'Test authority');
    await userEvent.click(within(dialog).getByRole('button', { name: /How often/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Weekly' }));
    expect(within(dialog).queryByText('Months after the period ends')).toBeNull();
    expect(within(dialog).getByText('0 to 60 days after the week\'s last day.')).toBeTruthy();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/obligations'))).toBe(true));
    const body = sent.find((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/obligations'))!.body as { recurrence: Record<string, unknown> };
    expect(body.recurrence).toEqual({ frequency: 'weekly', weekEndsOn: 7, dueDaysAfter: 7 });
  });

  it('shows the server\'s refusal under the field it names', async () => {
    serveAll((method, url) => (url.endsWith('/api/hrm/compliance/obligations') && method === 'POST' ? problem('errors.data.invalid_request', 400, { code: ['errors.hrm.compliance.code_taken'] }) : null));
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Obligations' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add an obligation' }));
    const dialog = await screen.findByRole('dialog', { name: 'New obligation' });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Code/ }), 'RET1');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'Again');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Authority/ }), 'X');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText('This code is already used in the company.')).toBeTruthy();
  });

  it('changes an obligation with its version, makes tasks now and retires one', async () => {
    serveAll((method, url) => {
      if (url.endsWith('/obligations/o1') && method === 'PUT') return json(obligation());
      if (url.endsWith('/o1/generate')) return json({ made: 2 });
      if (url.endsWith('/obligations/o1') && method === 'DELETE') return json(obligation({ isActive: false }));
      return null;
    });
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Obligations' }));
    const table = await screen.findByRole('region', { name: 'Compliance obligations' });
    await userEvent.click(within(table).getAllByRole('button', { name: 'Make tasks now' })[0]!);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/o1/generate'))).toBe(true));
    await userEvent.click(within(table).getAllByRole('button', { name: 'Retire' })[0]!);
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'DELETE')).toBe(true));
    await userEvent.click(within(table).getAllByRole('button', { name: 'Change' })[0]!);
    const dialog = await screen.findByRole('dialog', { name: 'Change obligation' });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')!.body).toMatchObject({ rowVersion: 2, leadDays: [30, 7], ownerRoleId: 'r1' });
  });
});

describe('FR-HRM-CPL-02 the registers', () => {
  it('lists the templates, runs a wage register of a final pay run with the template\'s columns and keeps the muster roll waiting for a month', async () => {
    serveAll((method, url) => {
      if (url.includes('/api/hrm/pay-runs') && method === 'GET') return json({ items: [{ id: 'pr1', runNo: 'PR-1', companyId: 'co1', status: 'locked' }, { id: 'pr2', runNo: 'PR-2', companyId: 'co1', status: 'calculated' }] });
      if (url.includes('/registers/tp2/run')) return json({ template: { id: 'tp2', code: 'WAGES', name: { en: 'Wage register' }, kind: 'wage_register', fileType: 'csv', versionNo: 1 }, companyId: 'co1',
        columns: [{ field: 'employeeNo', label: { en: 'Staff number' } }, { field: 'net', label: { en: 'Net pay' } }], items: [{ employeeNo: 'E-1', net: '70000.0000' }, { employeeNo: 'E-2', net: null }], more: false, next: null, total: 2 });
      return null;
    });
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Registers' }));
    const templates = await screen.findByRole('region', { name: 'Register and return templates' });
    expect(within(templates).getByText('Muster roll')).toBeTruthy();
    expect(within(templates).getAllByText('Return').length).toBeGreaterThan(0);
    await userEvent.click(within(templates).getAllByRole('button', { name: 'Run' })[1]!);
    expect(await screen.findByText(/pay run that is locked, paid, posted or closed/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: /Pay run/ }));
    expect(screen.queryByRole('option', { name: /PR-2/ })).toBeNull(); // only a final run is offered
    await userEvent.click(await screen.findByRole('option', { name: /PR-1/ }));
    const rows = await screen.findByRole('region', { name: 'Register rows' });
    expect(within(rows).getByText('Net pay')).toBeTruthy();
    expect(within(rows).getByText('70000.0000')).toBeTruthy(); // an exact decimal text, as the server gave it
    expect(sent.some((c) => c.url.includes('/registers/tp2/run') && c.url.includes('payRunId=pr1'))).toBe(true);
    // The muster roll waits for its month: nothing is asked before it is chosen.
    await userEvent.click(screen.getByRole('button', { name: /Register/ }));
    await userEvent.click(await screen.findByRole('option', { name: /MUSTER/ }));
    expect(await screen.findByText('Choose the register and the month.')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('/registers/tp1/run'))).toBe(false);
  });

  it('adds a register template with the chosen columns in order and their labels', async () => {
    serveAll((method, url) => {
      if (url.includes('/registers/catalogue')) return json({ registers: [{ kind: 'muster_roll', columns: ['employeeNo', 'employeeName', 'presentDays'] }, { kind: 'wage_register', columns: ['employeeNo', 'net', 'component:BASIC'] }] });
      if (url.endsWith('/api/hrm/compliance/templates') && method === 'POST') return json(template(), 201);
      return null;
    });
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Registers' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a register template' }));
    const dialog = await screen.findByRole('dialog', { name: 'New register template' });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Code/ }), 'MY_MUSTER');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Name in English/ }), 'My muster');
    await userEvent.click(await within(dialog).findByRole('checkbox', { name: 'presentDays' }));
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'employeeNo' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Move employeeNo up' }));
    await userEvent.clear(within(dialog).getByRole('textbox', { name: 'Heading of employeeNo in English' }));
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Heading of employeeNo in English' }), 'Staff no');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/templates'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/compliance/templates'))!.body).toMatchObject({
      code: 'MY_MUSTER', registerKind: 'muster_roll', fileType: 'csv', layout: { columns: [{ field: 'employeeNo', label: { en: 'Staff no' } }, { field: 'presentDays', label: { en: 'presentDays' } }] },
    });
  });

  it('keeps the registers away from a person without the right to run them', async () => {
    serveAll();
    show(<ComplianceScreen />, shell(WORK));
    expect(await screen.findByRole('tab', { name: 'Tasks' })).toBeTruthy();
    expect(screen.queryByRole('tab', { name: 'Registers' })).toBeNull();
    expect(screen.queryByRole('tab', { name: 'Pack releases' })).toBeNull();
  });
});

describe('FR-HRM-CPL-04 the preview of a staged pack release', () => {
  it('shows what the release would add, update, keep and switch off, with the company\'s template next to the pack\'s', async () => {
    const item = (key: string, effect: string, customer: unknown, pack: unknown) => ({ type: 'statutory_return_template', key, companyId: 'co1', companyCode: 'C1', effect, customerValue: customer, packValue: pack });
    serveAll((_method, url) => {
      if (url.endsWith('/api/cfg/packs/')) return json({ installed: [{ packId: 'country-xx', version: '1.0.0', title: { en: 'Country' } }] });
      if (url.includes('/api/cfg/packs/country-xx/impact')) return json({ packId: 'country-xx', fromVersion: '1.0.0', toVersion: '1.0.1', counts: { keep: 1, add: 1, retire: 1 }, total: 3, truncated: false, items: [
        item('A_ADD', 'add', null, { fileType: 'xlsx', layout: { columns: [1, 2] } }),
        item('B_KEEP', 'keep', { fileType: 'csv', layout: { columns: [1] } }, { fileType: 'csv', layout: { columns: [1, 2, 3] } }),
        item('C_OFF', 'retire', { fileType: 'csv', layout: { columns: [1] } }, null)] });
      return null;
    });
    show(<ComplianceScreen />, shell(ADMIN));
    await userEvent.click(await screen.findByRole('tab', { name: 'Pack releases' }));
    await userEvent.click(await screen.findByRole('button', { name: /Pack/ }));
    await userEvent.click(await screen.findByRole('option', { name: /country-xx/ }));
    expect(await screen.findByText('From version 1.0.0 to version 1.0.1')).toBeTruthy();
    const table = await screen.findByRole('region', { name: 'Templates changed by the release' });
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(4);
    expect(within(rows[1]!).getByText('B_KEEP')).toBeTruthy(); // what the company changed comes first
    expect(within(rows[1]!).getByText('Company\'s change kept')).toBeTruthy();
    expect(within(rows[1]!).getByText('1 columns, csv')).toBeTruthy();
    expect(within(rows[1]!).getByText('3 columns, csv')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('objectType=statutory_return_template'))).toBe(true);
    expect(sent.every((c) => c.method === 'GET')).toBe(true); // looking writes nothing
  });
});

describe('FR-HRM-CPL-01 the home tile', () => {
  it('shows how many tasks are overdue and due soon with a way in, and nothing when nothing is late', async () => {
    serve((_method, url) => (url.includes('/compliance/summary') ? json({ open: 5, dueSoon: 2, overdue: 1 }) : json({})));
    show(<ul><ComplianceWidget /></ul>, shell(READ));
    expect(await screen.findByText('1 compliance task is overdue')).toBeTruthy();
    expect(screen.getByText('2 compliance tasks are due soon')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the compliance calendar' }).getAttribute('href')).toBe('/payroll/compliance');
    cleanup();
    serve((_method, url) => (url.includes('/compliance/summary') ? json({ open: 3, dueSoon: 0, overdue: 0 }) : json({})));
    show(<ul><ComplianceWidget /></ul>, shell(READ));
    await vi.waitFor(() => expect(sent.some((c) => c.url.includes('/compliance/summary'))).toBe(true));
    expect(screen.queryByRole('link')).toBeNull();
  });
});

describe('FR-HRM-CPL-01 the texts', () => {
  it('has every text in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => /\p{Script=Arabic}/u.test(v))).toBe(true);
  });
});
