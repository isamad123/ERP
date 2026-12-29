// The document vault screens (slice S1.24a; FR-HRM-DOC-01 to DOC-03, GHR-02): HR's list with the filters and the decisions (a reason is required to reject), the request to a selection by employee
// number (numbers not found are named and nothing is sent), the type management, the employee's own page (hand in a file in two steps, HR's reason on a rejected paper), the denied states and
// the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/documents.en.json';
import ur from '@erp/i18n/messages/documents.ur.json';
import { json, problem, sent, serve, shell, show } from './leave-test-kit';
import DocumentsScreen from './documents';
import MyDocumentsScreen from './my-documents';

const TYPES = [
  { code: 'national_id', label: { en: 'National identity card', ur: 'قومی شناختی کارڈ' }, category: 'identity', expires: true, reminderDays: null, fieldClass: 'personal', hrOnly: false, isActive: true, isSystem: true, itemId: 'i1', rowVersion: 1 },
  { code: 'degree', label: { en: 'Degree or certificate' }, category: 'education', expires: false, reminderDays: [60, 30], fieldClass: 'restricted', hrOnly: true, isActive: true, isSystem: false, itemId: 'i2', rowVersion: 3 },
];
const entry = (o: Record<string, unknown> = {}) => ({
  id: 'd1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Ali Khan', documentType: 'national_id', typeLabel: TYPES[0]!.label, category: 'identity', fieldClass: 'personal', status: 'submitted', title: null,
  issueDate: '2020-01-01', expiryDate: '2030-01-01', requestedDueDate: null, requestNote: null, rejectedReason: null, fileId: 'f1', submittedAt: '2026-11-20T00:00:00Z', verifiedAt: null, overdue: false, expiresInDays: null, rowVersion: 4, ...o,
});

function hr(items: unknown[] = [entry()]) {
  serve((method, url) => {
    if (url.includes('/api/hrm/document-types')) return json({ items: TYPES });
    if (url.includes('/api/hrm/documents') && method === 'GET') return json({ items, total: items.length });
    if (url.includes('/api/hrm/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-1' }, { id: 'e2', employeeNo: 'E-2' }] });
    if (url.endsWith('/api/hrm/document-requests')) return json({ created: ['n1', 'n2'], skipped: [] }, 201);
    return json({});
  });
}
const HR = ['hrm.employee_documents.read', 'hrm.employee_documents.verify', 'hrm.employee_documents.delete', 'hrm.document_requests.create', 'hrm.document_types.manage'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-DOC-01 DOC-02 HR vault', () => {
  it('lists the papers with their status and the filters are sent to the server', async () => {
    hr([entry(), entry({ id: 'd2', status: 'requested', fileId: null, requestedDueDate: '2026-11-01', overdue: true, employeeNo: 'E-2' })]);
    show(<DocumentsScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Documents' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    expect(within(table).getByText('Handed in, to check')).toBeTruthy();
    expect(within(table).getByText('Overdue')).toBeTruthy();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Overdue requests only' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'GET' && c.url.includes('overdue=true'))).toBe(true));
  });

  it('verifies a handed-in paper with its row version and rejects only with a reason', async () => {
    hr();
    show(<DocumentsScreen />, shell(HR));
    await screen.findByRole('region', { name: 'Documents' });
    await userEvent.click(screen.getByRole('button', { name: 'Verify' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/documents/d1/verify'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/verify'))!.body).toEqual({ rowVersion: 4 });

    await userEvent.click(screen.getByRole('button', { name: 'Reject' }));
    const confirm = await screen.findByRole('button', { name: 'Reject the paper' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason shown to the employee/ }), 'Blurred');
    await userEvent.click(confirm);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/documents/d1/reject'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/reject'))!.body).toEqual({ rowVersion: 4, reason: 'Blurred' });
  });

  it('asks for papers by employee number: numbers not found are named and nothing is sent until they are fixed', async () => {
    hr();
    show(<DocumentsScreen />, shell(HR));
    await screen.findByRole('region', { name: 'Documents' });
    await userEvent.click(screen.getByRole('button', { name: 'Ask for papers' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Employee numbers/ }), 'E-1, E-9');
    expect(await screen.findByText('Not found in this company: E-9')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Send the request' }) as HTMLButtonElement).disabled).toBe(true);
    expect(sent.filter((c) => c.method === 'POST')).toHaveLength(0);
  });

  it('shows the denied state without the read permission and no decision buttons without the verify permission', async () => {
    hr();
    show(<DocumentsScreen />, shell([]));
    expect(await screen.findByText("You may not see employees' documents.")).toBeTruthy();
    cleanup();
    show(<DocumentsScreen />, shell(['hrm.employee_documents.read']));
    await screen.findByRole('region', { name: 'Documents' });
    expect(screen.queryByRole('button', { name: 'Verify' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Ask for papers' })).toBeNull();
    expect(screen.queryByRole('tab', { name: 'Document types' })).toBeNull();
  });

  it('lists the document types with their reminder days and who sees them', async () => {
    hr();
    show(<DocumentsScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('tab', { name: 'Document types' }));
    const table = await screen.findByRole('region', { name: 'Document types' });
    expect(within(table).getByText('60, 30')).toBeTruthy();
    expect(within(table).getByText(/Restricted/)).toBeTruthy();
    expect(within(table).getByText(/HR only/)).toBeTruthy();
    expect(within(table).getByText('Company setting')).toBeTruthy();
  });
});

describe('FR-HRM-DOC-02 the employee page', () => {
  const mine = (items: unknown[]) => serve((method, url) => {
    if (url.includes('/api/hrm/document-types')) return json({ items: [TYPES[0]] });
    if (url.includes('/api/hrm/documents') && method === 'GET') return json({ items, total: items.length });
    if (url.endsWith('/api/doc/attachments') && method === 'POST') return json({ id: 'f2', fileName: 'id.pdf' }, 201);
    if (url.endsWith('/api/hrm/documents/d1/submit')) return json(entry({ status: 'submitted' }));
    if (url.endsWith('/api/hrm/documents/d1/submit')) return problem('errors.hrm.documents.no_file');
    return json({});
  });

  it('shows what HR asked for and, for a rejected paper, HR\'s reason', async () => {
    mine([entry({ status: 'rejected', rejectedReason: 'The photo is blurred', requestedDueDate: '2026-12-01', requestNote: 'A clear copy please' })]);
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.create']));
    expect(await screen.findByText("HR's reason: The photo is blurred")).toBeTruthy();
    expect(screen.getByText(/A clear copy please/)).toBeTruthy();
    expect(screen.getByText('Rejected')).toBeTruthy();
  });

  it('hands in a file in two steps: the file is attached as a personal document, then the entry is handed in with its version', async () => {
    mine([entry({ status: 'requested', fileId: null, requestedDueDate: '2026-12-01' })]);
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read', 'hrm.employee_documents.create', 'hrm.employee_documents.update']));
    await userEvent.click(await screen.findByRole('button', { name: 'Attach and hand in' }));
    const send = await screen.findByRole('button', { name: 'Hand in' });
    expect((send as HTMLButtonElement).disabled).toBe(true); // no file yet
    await userEvent.upload(screen.getByTestId('vault-file'), new File(['%PDF-1.7'], 'id.pdf', { type: 'application/pdf' }));
    await userEvent.click(send);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/documents/d1/submit'))).toBe(true));
    expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/doc/attachments'))).toBe(true);
    expect(sent.find((c) => c.url.endsWith('/submit'))!.body).toMatchObject({ rowVersion: 4 });
  });

  it('shows the empty state and the denied state', async () => {
    mine([]);
    show(<MyDocumentsScreen />, shell(['hrm.employee_documents.read']));
    expect(await screen.findByText('You have no papers yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add a paper' })).toBeNull();
    cleanup();
    show(<MyDocumentsScreen />, shell([]));
    expect(await screen.findByText('You may not file papers.')).toBeTruthy();
  });
});

describe('the texts', () => {
  it('are the same in English and Urdu, in Urdu script, and use the same placeholders', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    // The arguments of a message: the names opened at the top level (inside a plural the branches are text).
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
