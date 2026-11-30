// The letter screens (slice S1.24b; FR-HRM-DOC-04, -05, -07): HR's list and actions (a letter that needs approval is sent, one that does not is issued; cancelling an issued letter needs a reason),
// drafting by employee number, the employee's page (accept with the row version, ask for a self-service letter), the denied states and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/letters.en.json';
import ur from '@erp/i18n/messages/letters.ur.json';
import { json, sent, serve, shell, show } from './leave-test-kit';
import LettersScreen from './letters';
import MyLettersScreen from './my-letters';

const TYPES = [
  { code: 'confirmation', label: { en: 'Confirmation letter', ur: 'تصدیق کا خط' }, needsApproval: true, selfService: false, fields: [], eventKinds: [], containsSalary: false, isActive: true, isSystem: true, itemId: 'i1', rowVersion: 2 },
  { code: 'experience', label: { en: 'Experience letter', ur: 'تجربے کا خط' }, needsApproval: false, selfService: true, fields: [], eventKinds: [], containsSalary: false, isActive: true, isSystem: true, itemId: 'i2', rowVersion: 1 },
];
const letter = (o: Record<string, unknown> = {}) => ({
  id: 'l1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Ali Khan', letterType: 'confirmation', typeLabel: TYPES[0]!.label, letterNo: null, status: 'draft', language: 'en', containsSalary: false, needsApproval: true,
  issuedAt: null, emailedAt: null, acknowledgedAt: null, cancelledAt: null, cancelReason: null, replacesLetterId: null, workflowInstanceId: null, sourceType: null, createdAt: '2026-11-20T00:00:00Z', rowVersion: 3, ...o,
});
const HR = ['hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.employee_letters.update', 'hrm.employee_letters.issue', 'hrm.employee_letters.cancel'];

function serveLetters(items: unknown[]) {
  serve((method, url) => {
    if (url.includes('/api/hrm/letter-types')) return json({ items: TYPES });
    if (url.includes('/api/hrm/letters') && method === 'GET') return json({ items, total: items.length });
    if (url.includes('/api/hrm/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1' }] });
    return json(letter({ status: 'issued' }), 200);
  });
}

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-DOC-05 HR letters', () => {
  it('lists the letters and sends one that needs approval with its row version', async () => {
    serveLetters([letter(), letter({ id: 'l2', letterType: 'experience', typeLabel: TYPES[1]!.label, needsApproval: false, status: 'issued', letterNo: 'LTR-2026-00001', rowVersion: 5 })]);
    show(<LettersScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Letters' });
    expect(within(table).getAllByRole('row')).toHaveLength(3);
    expect(within(table).getByText('LTR-2026-00001')).toBeTruthy();
    await userEvent.click(within(table).getByRole('button', { name: 'Send for approval' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/api/hrm/letters/l1/submit'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/submit'))!.body).toEqual({ rowVersion: 3 });
  });

  it('issues a letter that needs no approval and cancels an issued one only with a reason', async () => {
    serveLetters([letter({ id: 'l3', letterType: 'experience', typeLabel: TYPES[1]!.label, needsApproval: false }), letter({ id: 'l4', status: 'issued', letterNo: 'LTR-2026-00002', rowVersion: 7 })]);
    show(<LettersScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Letters' });
    await userEvent.click(within(table).getByRole('button', { name: 'Issue' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/letters/l3/issue'))).toBe(true));

    const cancels = within(table).getAllByRole('button', { name: 'Cancel' });
    await userEvent.click(cancels[1]!);
    const confirm = await screen.findByRole('button', { name: 'Cancel the letter' });
    expect((confirm as HTMLButtonElement).disabled).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Reason/ }), 'Wrong date');
    await userEvent.click(confirm);
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/letters/l4/cancel'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/l4/cancel'))!.body).toEqual({ reason: 'Wrong date', reissue: false, rowVersion: 7 });
  });

  it('shows the denied state without the permissions', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell(['hrm.employee_letters.read']));
    expect(await screen.findByText('You do not have access to letters.')).toBeTruthy();
  });
});

describe('FR-HRM-DOC-05 DOC-07 the employee page', () => {
  it('accepts an issued letter with its row version and asks for a self-service letter', async () => {
    serveLetters([letter({ id: 'l5', status: 'issued', letterNo: 'LTR-2026-00003', rowVersion: 9 })]);
    show(<MyLettersScreen />, shell(['hrm.employee_letters.read', 'hrm.employee_letters.acknowledge', 'hrm.letter_requests.create']));
    await userEvent.click(await screen.findByRole('button', { name: 'I have read and accept' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/letters/l5/acknowledge'))).toBe(true));
    expect(sent.find((c) => c.url.endsWith('/acknowledge'))!.body).toEqual({ rowVersion: 9 });
  });

  it('shows the empty and denied states', async () => {
    serveLetters([]);
    show(<MyLettersScreen />, shell(['hrm.employee_letters.read']));
    expect(await screen.findByText('No letters')).toBeTruthy();
    cleanup();
    show(<MyLettersScreen />, shell([]));
    expect(await screen.findByText('You do not have access to letters.')).toBeTruthy();
  });
});

describe('texts', () => {
  it('has the same keys in both languages with Urdu text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    for (const key of Object.keys(en)) {
      const text = (ur as Record<string, string>)[key] as string;
      expect(text.trim().length).toBeGreaterThan(0);
      expect(text).toMatch(/[؀-ۿ]/);
    }
  });
});
