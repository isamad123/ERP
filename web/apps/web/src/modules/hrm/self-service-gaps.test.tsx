// The pages of the self-service gaps (G14, CR-255): the proof and file controls (FR-HRM-WSP-20, FR-HRM-MOB-101), a sent-back change sent again (FR-HRM-SSP-12), draft polls corrected and
// deleted (FR-HRM-ERL-06), birthdays without a year (FR-HRM-SSP-02) and the Hijri date beside the ordinary one (FR-HRM-SSP-08).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import hijriDates from '../../../../../../tests/WebAnswers/hijri-dates.json';
import { formatDate, DEFAULT_NUMBERS } from '@erp/i18n';
import { COMPANY, json, sent, serve, shell, show } from './leave-test-kit';
import MyRequestsScreen from './me-requests';
import PollsScreen from './polls';
import { Birthdays } from './employee-birthdays';
import { withOwnDates } from './portal-dates';
import { MyChanges } from './me-profile';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const RULES = { kinds: [{ kind: 'address', mode: 'approval' }], contactKinds: [], addressKinds: ['current'], relations: [], maritalStatuses: [] };
const returned = { id: 'ch1', kind: 'address', entityId: null, status: 'submitted', proposed: { kind: 'current', address: { line1: '1 Wrong Road', city: 'Lahore' } }, summary: 'kind: current', createdAt: '2026-11-20T10:00:00Z', instanceId: 'w1', returned: true, returnReason: 'wrong street', canResend: true, rowVersion: 3 };

describe('FR-HRM-SSP-12 a sent-back change', () => {
  it('opens with what was typed and is sent again with the version seen', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/me/change-rules')) return json(RULES);
      if (method === 'PUT') return json({ id: 'ch1', status: 'submitted' }, 202);
      return json({ items: [returned] });
    });
    show(<MyChanges employmentId={undefined} />, shell(['hrm.change_requests.read', 'hrm.change_requests.create']));
    await userEvent.click(await screen.findByRole('button', { name: 'Correct and send again' }));
    const street = await screen.findByRole('textbox', { name: /Address line 1/ });
    expect((street as HTMLInputElement).value).toBe('1 Wrong Road');
    await userEvent.clear(street);
    await userEvent.type(street, '2 Right Road');
    await userEvent.click(screen.getByRole('button', { name: 'Send to HR' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    const put = sent.find((c) => c.method === 'PUT')!;
    expect(put.url).toContain('/api/hrm/me/change-requests/ch1');
    expect(put.body).toMatchObject({ rowVersion: 3, proposed: { address: { line1: '2 Right Road', city: 'Lahore' } } });
  });
});

describe('FR-HRM-MOB-101 files on a request', () => {
  it('lists the files of an HR request only when they are opened and adds one to it', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/me/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-1', companyId: COMPANY, status: 'active', isPrimary: true }] });
      if (url.includes('/api/hrm/me/functions')) return json({});
      if (url.includes('/api/hrm/me/service-kinds')) return json({ items: [{ code: 'other', label: { en: 'Other request' }, isLetter: false }] });
      if (url.includes('/api/hrm/me/service-requests')) return json({ items: [{ id: 's1', requestNo: 'SR-1', kind: 'other', status: 'submitted', note: null, reason: null, letterId: null, createdAt: '2026-11-20T10:00:00Z', canCancel: true, rowVersion: 1 }] });
      if (url.includes('/api/hrm/me/change-requests')) return json({ items: [] });
      if (url.startsWith('/api/doc/attachments') && method === 'POST') return json({ id: 'f2', fileName: 'b.pdf' }, 201);
      if (url.startsWith('/api/doc/attachments')) return json([{ id: 'f1', fileName: 'letter.pdf' }]);
      return json({ items: [] });
    });
    show(<MyRequestsScreen />, shell(['hrm.service_requests.read', 'hrm.service_requests.create']));
    await screen.findByText('SR-1');
    expect(sent.some((c) => c.url.startsWith('/api/doc/attachments'))).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Files of SR-1' }));
    expect(await screen.findByText('letter.pdf')).toBeTruthy();
    await userEvent.upload(screen.getByTestId('record-files-input'), new File(['%PDF-1.7'], 'b.pdf', { type: 'application/pdf' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.startsWith('/api/doc/attachments'))).toBe(true));
    const form = sent.find((c) => c.method === 'POST')!.body as unknown as FormData;
    expect([form.get('OwnerType'), form.get('OwnerId')]).toEqual(['hrm.service_requests', 's1']);
  });
});

describe('FR-HRM-ERL-06 draft polls', () => {
  const draft = { id: 'p1', companyId: COMPANY, question: 'Teh canteen?', status: 'draft', multiple: false, anonymous: true, closesOn: '2026-12-31', openedAt: null, audienceRule: {}, rowVersion: 2, options: [{ code: 'o1', text: 'Yes' }, { code: 'o2', text: 'No' }] };

  it('corrects a draft with the version seen and deletes it only after asking', async () => {
    serve((method, url) => {
      if (url.includes('/api/hrm/engagement/polls') && method === 'GET') return json([draft]);
      return json(draft);
    });
    show(<PollsScreen />, shell(['hrm.polls.manage']), '/polls');
    await userEvent.click(await screen.findByRole('button', { name: 'Edit' }));
    const question = screen.getByRole('textbox', { name: /Question/ });
    expect((question as HTMLInputElement).value).toBe('Teh canteen?');
    await userEvent.clear(question);
    await userEvent.type(question, 'The canteen?');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toMatchObject({ question: 'The canteen?', rowVersion: 2 }));
    await userEvent.click(await screen.findByRole('button', { name: 'Delete' }));
    const dialog = await screen.findByRole('alertdialog');
    expect(sent.some((c) => c.method === 'DELETE')).toBe(false);
    await userEvent.click(within(dialog).getByRole('button', { name: 'Delete' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'DELETE')?.url).toContain('/polls/p1?rowVersion=2'));
  });
});

describe('FR-HRM-SSP-02 birthdays', () => {
  it('shows name, day and month and nothing when the company switched them off', async () => {
    serve(() => json({ enabled: true, from: '2026-12-29', items: [{ employmentId: 'e2', name: 'Sara Khan', date: '2027-01-03', monthDay: '01-03', team: true }] }));
    show(<Birthdays />, shell(['hrm.employments.read']));
    expect(await screen.findByText('Sara Khan')).toBeTruthy();
    expect(screen.getByRole('region', { name: 'Birthdays in the next 30 days' }).textContent).toMatch(/3 January(?!.*\d{4})/);
    cleanup();
    serve(() => json({ enabled: false, from: '2026-12-29', items: [] }));
    show(<Birthdays />, shell(['hrm.employments.read']));
    await vi.waitFor(() => expect(sent).toHaveLength(1));
    expect(screen.queryByRole('region', { name: 'Birthdays in the next 30 days' })).toBeNull();
  });
});

describe('FR-HRM-SSP-08 Hijri dates', () => {
  it('follows the ordinary date with the Hijri one only when switched on, moved by the company correction', () => {
    const at = new Date('2026-03-20T07:00:00Z');
    expect(formatDate(at, 'en', 'Asia/Karachi')).toBe('20 March 2026');
    const shown = formatDate(at, 'en', 'Asia/Karachi', { ...DEFAULT_NUMBERS, hijri: { offsetDays: 0, method: 'umm_al_qura' } });
    expect(shown).toMatch(/^20 March 2026 \(1 Shawwal 1447/);
    expect(formatDate(at, 'en', 'Asia/Karachi', { ...DEFAULT_NUMBERS, hijri: { offsetDays: -1, method: 'umm_al_qura' } })).toMatch(/\(29|30 Ramadan 1447/);
  });

  it('shows the day the server works out, by each calendar method (R-3752)', () => {
    for (const row of hijriDates) {
      const shown = formatDate(row.day, 'en', 'Asia/Karachi', { ...DEFAULT_NUMBERS, hijri: { offsetDays: 0, method: row.method as 'umm_al_qura' | 'tabular' } });
      expect(shown, `${row.method} ${row.day}`).toMatch(new RegExp(`\\(${row.dayOfMonth} \\D+${row.year}`));
    }
  });

  it('puts the switch of the person on their own pages', async () => {
    serve((_method, url) => json(url.includes('date-display') ? { hijri: true, offsetDays: 0, method: 'umm_al_qura' } : {}));
    const Own = withOwnDates(() => <p>own page</p>);
    show(<Own />, shell(['hrm.employments.read']));
    expect(await screen.findByText('own page')).toBeTruthy();
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/api/hrm/me/date-display'))).toBe(true));
  });
});
