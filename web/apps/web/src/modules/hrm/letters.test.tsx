// The letter screens (slice S1.24b; FR-HRM-DOC-04, -05, -07): HR's list and actions (a letter that needs approval is sent, one that does not is issued; cancelling an issued letter needs a reason),
// drafting for a chosen employee, the employee's page (accept with the row version, ask for a self-service letter), the denied states and the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/letters.en.json';
import ur from '@erp/i18n/messages/letters.ur.json';
import { json, sent, serve, shell, show } from './leave-test-kit';
import WARNING from '../../../../../../tests/WebAnswers/letter-type-warning.json';
import LettersScreen from './letters';
import MyLettersScreen from './my-letters';

const TYPES = [
  { code: 'confirmation', label: { en: 'Confirmation letter', ur: 'تصدیق کا خط' }, needsApproval: true, selfService: false, fields: ['employee.full_name', 'settlement.last_working_day'], eventKinds: [], containsSalary: false, salary: 'none', needsText: false, ownSalaryFields: false, handledBy: 'hr_and_payroll', isActive: true, isSystem: true, itemId: 'i1', rowVersion: 2 },
  { code: 'experience', label: { en: 'Experience letter', ur: 'تجربے کا خط' }, needsApproval: false, selfService: true, fields: [], eventKinds: [], containsSalary: false, salary: 'none', needsText: false, isActive: true, isSystem: true, itemId: 'i2', rowVersion: 1 },
];
const G9 = [
  WARNING, // the server's own answer (R-3441)
  { ...TYPES[0]!, code: 'offer', label: { en: 'Offer letter' }, salary: 'optional', containsSalary: true, handledBy: 'hr_and_payroll', itemId: 'i4', rowVersion: 6 },
  { ...TYPES[1]!, code: 'salary_certificate', label: { en: 'Salary certificate' }, salary: 'required', containsSalary: true, selfService: false, itemId: 'i5' },
  { ...TYPES[1]!, code: 'full_final_letter', label: { en: 'Full and final letter' }, salary: 'required', containsSalary: true, ownSalaryFields: true, itemId: 'i6' },
];
const letter = (o: Record<string, unknown> = {}) => ({
  id: 'l1', employmentId: 'e1', employeeNo: 'E-1', employeeName: 'Ali Khan', letterType: 'confirmation', typeLabel: TYPES[0]!.label, letterNo: null, status: 'draft', language: 'en', containsSalary: false, needsApproval: true,
  issuedAt: null, emailedAt: null, acknowledgedAt: null, cancelledAt: null, cancelReason: null, replacesLetterId: null, workflowInstanceId: null, sourceType: null, createdAt: '2026-11-20T00:00:00Z', rowVersion: 3, ...o,
});
const HR = ['hrm.employee_letters.read', 'hrm.employee_letters.create', 'hrm.employee_letters.update', 'hrm.employee_letters.issue', 'hrm.employee_letters.cancel'];

function serveLetters(items: unknown[]) {
  serve((method, url) => {
    if (url.includes('/api/hrm/letter-types')) return json({ items: [...TYPES, ...G9] });
    if (method === 'GET' && /letters\/l\d+$/.test(url)) return json({ letter: letter(), data: { letter: { text: 'As agreed on Monday.' } } });
    if (url.includes('/api/hrm/letters') && method === 'GET') return json({ items, total: items.length });
    if (url.includes('/api/hrm/employee-list')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', person: { firstName: 'Ali', lastName: 'Khan' } }], next: null });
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

  it('R-3521 of a draft that states a salary the reader may not see offers only to cancel it, and no new draft', async () => {
    serveLetters([letter({ id: 'l5', letterType: 'offer', containsSalary: true, cancelOnly: true, rowVersion: 4 })]);
    show(<LettersScreen />, shell(HR));
    const table = await screen.findByRole('region', { name: 'Letters' });
    expect(within(table).getAllByRole('button').map((b) => b.textContent)).toEqual(['Cancel']);
    await userEvent.click(within(table).getByRole('button', { name: 'Cancel' }));
    expect(await screen.findByText(/states a salary you may not see/)).toBeTruthy();
    expect(screen.queryByRole('checkbox')).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Cancel the letter' }));
    await vi.waitFor(() => expect(sent.find((c) => c.url.endsWith('/l5/cancel'))?.body).toEqual({ reason: '', reissue: false, rowVersion: 4 }));
  });

  it('shows the denied state without the permissions', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell(['hrm.employee_letters.read']));
    expect(await screen.findByText('You do not have access to letters.')).toBeTruthy();
  });
});

describe('G9 FR-HRM-DOC-04 DOC-08 own words and the salary', () => {
  const PAY = [...HR, 'hrm.pay.compensation.read'];
  const pick = async (dialog: HTMLElement, name: string) => {
    await userEvent.click(within(dialog).getByRole('button', { name: /Letter type/ }));
    await userEvent.click(await screen.findByRole('option', { name }));
  };
  const open = async () => {
    await userEvent.click(await screen.findByRole('button', { name: 'Draft a letter' }));
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('combobox', { name: /Employee/ }), 'E-1');
    await userEvent.click(await screen.findByRole('option', { name: /Ali Khan/ }));
    return dialog;
  };
  const make = (dialog: HTMLElement) => within(dialog).getByRole('button', { name: 'Draft' }) as HTMLButtonElement;

  it('B44 sends the words with the draft and says that a warning needs them', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell(HR));
    const dialog = await open();
    await pick(dialog, 'Warning letter');
    expect(within(dialog).getByText(/cannot be sent or issued without your words/)).toBeTruthy();
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Your own words/ }), 'Late on three days.');
    await userEvent.click(make(dialog));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')).toMatchObject({ url: '/api/hrm/letters', body: { employmentId: 'e1', letterType: 'warning', language: 'en', text: 'Late on three days.' } }));
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('A13 says before the draft whether the salary will stand in it, and leaves a certificate to whoever may see salaries', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell(HR));
    let dialog = await open();
    await pick(dialog, 'Offer letter');
    expect(within(dialog).getByText(/made without the amount/)).toBeTruthy();
    expect(make(dialog).disabled).toBe(false);
    await pick(dialog, 'Salary certificate');
    expect(within(dialog).getByText(/which you may not see. Ask payroll/)).toBeTruthy();
    expect(make(dialog).disabled).toBe(true);
    cleanup();

    show(<LettersScreen />, shell(PAY));
    dialog = await open();
    await pick(dialog, 'Salary certificate');
    expect(within(dialog).getByText(/states the salary in force/)).toBeTruthy();
    await pick(dialog, 'Offer letter');
    await userEvent.click(make(dialog)); // the server answers with a letter that states none
    expect(await screen.findByText(/made without the salary/)).toBeTruthy();
  });

  it('B44 changes the words of a draft with the version that was read, and keeps them when the answer is lost', async () => {
    let lose = true;
    serve((method, url) => {
      if (method === 'PUT') { if (lose) throw new TypeError('cut'); return json(letter()); }
      if (url.includes('letter-types')) return json({ items: TYPES });
      return json(/letters\/l1$/.test(url) ? { letter: letter(), data: { letter: { text: 'As agreed on Monday.' } } } : { items: [letter()], total: 1 });
    });
    show(<LettersScreen />, shell(HR));
    await userEvent.click(await screen.findByRole('button', { name: 'Own words' }));
    const box = () => screen.getByRole('textbox', { name: /Your own words/ }) as HTMLTextAreaElement;
    await vi.waitFor(() => expect(box().value).toBe('As agreed on Monday.'));
    await userEvent.type(box(), ' Again.');
    const save = () => screen.getByRole('button', { name: 'Save the words' }) as HTMLButtonElement;
    await userEvent.click(save());
    expect(await screen.findByText(/not known/)).toBeTruthy();
    expect(box().value).toBe('As agreed on Monday. Again.');
    lose = false;
    await vi.waitFor(() => expect(save().disabled).toBe(false));
    await userEvent.click(save());
    await vi.waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent.filter((c) => c.method === 'PUT').at(-1)).toMatchObject({ url: '/api/hrm/letters/l1/text', body: { text: 'As agreed on Monday. Again.', rowVersion: 3 } });
  });

  it('A13 the page of letter types decides whether a type states the salary; the letters of the settlement always do', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell([...HR, 'hrm.letter_types.manage']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Letter types' }));
    const table = await screen.findByRole('region', { name: 'Letter types' });
    expect(within(table).queryByRole('button', { name: /Full and final letter: states the salary/ })).toBeNull();
    await userEvent.click(within(table).getByRole('button', { name: /Offer letter: states the salary/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'Always' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toMatchObject({ url: '/api/hrm/letter-types/offer', body: { needsApproval: true, selfService: false, rowVersion: 6, salary: 'required' } }));
  });

  it('DOC-05 a letter type says who handles it: HR only, or HR and payroll', async () => {
    serveLetters([]);
    show(<LettersScreen />, shell([...HR, 'hrm.letter_types.manage']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Letter types' }));
    const table = await screen.findByRole('region', { name: 'Letter types' });
    expect(within(table).getByRole('button', { name: /Warning letter: handled by/ }).textContent).toContain('HR only');
    expect(within(table).queryByRole('button', { name: /Offer letter: handled by/ })).toBeNull(); // it may state a salary, so payroll belongs to it
    expect(within(table).queryByRole('button', { name: /Warning letter: states the salary/ })).toBeNull();
    await userEvent.click(within(table).getByRole('button', { name: /Confirmation letter: handled by/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'HR only' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')).toMatchObject({ url: '/api/hrm/letter-types/confirmation', body: { needsApproval: true, selfService: false, rowVersion: 2, handledBy: 'hr' } }));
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

  it('G9 R-3001 an acceptance or an issue whose answer never came is told as not known, and the letters are read again', async () => {
    for (const [page, rights, name] of [[<MyLettersScreen key="m" />, ['hrm.employee_letters.read', 'hrm.employee_letters.acknowledge'], 'I have read and accept'], [<LettersScreen key="l" />, HR, 'Issue']] as const) {
      serve((method, url) => {
        if (method === 'POST') throw new TypeError('cut');
        return json(url.includes('letter-types') ? { items: TYPES } : { items: [letter({ status: name === 'Issue' ? 'approved' : 'issued' })], total: 1 });
      });
      show(page, shell([...rights]));
      await userEvent.click(await screen.findByRole('button', { name }));
      expect(await screen.findByText(/not known/)).toBeTruthy();
      const at = sent.findIndex((c) => c.method === 'POST');
      await vi.waitFor(() => expect(sent.slice(at).some((c) => c.method === 'GET' && c.url.includes('/api/hrm/letters'))).toBe(true));
      cleanup();
    }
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
