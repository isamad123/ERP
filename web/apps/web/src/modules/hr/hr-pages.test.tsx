// S1.96 web tests (FR-HRM-ONB-10, FR-XM-30, FR-HRM-POS-02, POS-07, ATT-39): each new tab and page sends what was chosen, never a typed id, and shows a refusal in the server's words.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import BuddyPanel from './onboarding-buddy';
import LeaveTransferPanel from './leave-transfer-tab';
import StrengthExceptions from './strength-exceptions';
import JobDialog from './positions-job';
import FieldDutyScreen from '../hrm/tasks-field-duty';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const person = { id: 'e1', employeeNo: 'E-1', personId: 'p1', person: { firstName: 'Sana', lastName: 'Iqbal' } };
const people = () => json({ items: [person], next: null });
const problem = (key: string, status = 409) => new Response(JSON.stringify({ title: key, status }), { status, headers: { 'Content-Type': 'application/problem+json' } });

describe('FR-HRM-ONB-10 buddy', () => {
  it('shows the buddy and ends it with the reason typed', async () => {
    serve((method) => (method === 'POST' ? json({ status: 'ended' }) : json({ items: [{ id: 'b1', buddyEmploymentId: 'e2', buddyEmployeeNo: 'E-2', buddyName: 'Ali Raza', assignedOn: '2026-12-01', endedOn: null, endReason: null, status: 'active' }] })));
    show(<BuddyPanel employmentId="e1" />, shell(['hrm.onboarding_buddies.manage']));
    expect(await screen.findByText('Ali Raza')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Why it ends/ }), 'Moved');
    await userEvent.click(screen.getByRole('button', { name: 'End this buddy' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ reason: 'Moved' }));
    expect(sent.find((c) => c.method === 'POST')?.url).toContain('/employments/e1/buddies/end');
  });
});

describe('FR-XM-30 leave at a transfer', () => {
  it('sends the type chosen for a type that waits', async () => {
    serve((method) => (method === 'POST' ? json({}) : json({ lastDay: '2026-11-30', choice: 'carry', afterLastDay: [], targets: [{ leaveTypeId: 'n1', code: 'ANNUAL-B', unit: 'days' }], items: [{ leaveTypeId: 'o1', code: 'ANNUAL', leaveYear: 2026, balance: 4.5, choice: 'carry', targetTypeId: null, status: 'needs_mapping' }] })));
    show(<LeaveTransferPanel employmentId="e1" />, shell(['hrm.leave_ledger.post']));
    await userEvent.click(await screen.findByRole('button', { name: /Type in the new company for ANNUAL/ }));
    await userEvent.click(await screen.findByRole('option', { name: 'ANNUAL-B' }));
    await userEvent.click(screen.getByRole('button', { name: 'Move these balances' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ maps: [{ fromLeaveTypeId: 'o1', toLeaveTypeId: 'n1' }] }));
  });

  it('says so when there was no transfer', async () => {
    serve(() => problem('errors.hrm.leave.transfer.none'));
    show(<LeaveTransferPanel employmentId="e1" />, shell(['hrm.leave_ledger.read']));
    expect(await screen.findByText('This person has not moved to another company.')).toBeTruthy();
  });
});

describe('FR-HRM-POS-02 exceptions beyond the budget', () => {
  it('lists those recorded with the person by name', async () => {
    serve((_, url) => {
      if (url.includes('strength-exceptions')) return json({ items: [{ id: 'x1', employmentId: 'e1', orgUnitId: 'u1', gradeId: null, positionId: null, effectiveDate: '2027-01-01', reason: 'Cover for a project', status: 'pending_approval' }] });
      if (url.includes('/employee-list')) return people();
      return json({ items: [] });
    });
    show(<StrengthExceptions companyId={COMPANY} positions={false} />, shell(['hrm.strength_exceptions.create', 'hrm.employments.read']));
    expect(await screen.findByText('Sana Iqbal · E-1')).toBeTruthy();
    expect(screen.getByText('Waiting for approval')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Record an exception' })).toBeTruthy();
  });
});

describe('FR-HRM-ATT-39 field duty', () => {
  it('cancels an assignment with the reason and the version read', async () => {
    serve((method, url) => {
      if (method === 'POST') return json({});
      if (url.includes('field-duty')) return json({ items: [{ id: 'd1', employmentId: 'e1', validFrom: '2027-01-01', validTo: null, siteIds: ['s1'], hasArea: false, note: null, status: 'active', cancelReason: null, rowVersion: 2 }] });
      if (url.includes('/sites')) return json({ total: 1, items: [{ id: 's1', status: 'active', locationName: { en: 'Head office' }, locationCode: 'HO' }] });
      return people();
    });
    show(<FieldDutyScreen />, shell(['hrm.field_duty_assignments.read', 'hrm.field_duty_assignments.manage', 'hrm.employments.read']));
    expect(await screen.findByText('Head office')).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: /Cancel the field duty of Sana/ }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Reason/ }), 'Back at the office');
    await userEvent.click(screen.getByRole('button', { name: 'Cancel duty' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ reason: 'Back at the office', rowVersion: 2 }));
  });

  it('shows the denied state without the permission', async () => {
    serve(() => json({ items: [] }));
    show(<FieldDutyScreen />, shell([]));
    expect(await screen.findByText('You may not see field duty assignments.')).toBeTruthy();
  });
});

describe('FR-HRM-POS-07 job versions', () => {
  it('sends only what was changed, against the version read', async () => {
    serve((method) => (method === 'POST' ? json({}, 201) : json({ job: { id: 'j1', companyId: COMPANY, jobCode: 'CLK', status: 'active' }, inForce: null, versions: [{ id: 'v1', versionNo: 1, title: 'Clerk', description: 'Files', responsibilities: null, qualifications: null, competencies: [], changeReason: null, validFrom: '2026-01-01', validTo: null }] })));
    show(<JobDialog id="j1" onClose={() => undefined} />, shell(['hrm.jobs.update']));
    await userEvent.click(await screen.findByRole('button', { name: 'New version' }));
    const starts = screen.getAllByRole('spinbutton');
    await userEvent.type(starts[0]!, '02');
    await userEvent.type(starts[1]!, '01');
    await userEvent.type(starts[2]!, '2031');
    const title = screen.getByRole('textbox', { name: /Job title/ });
    await userEvent.clear(title);
    await userEvent.type(title, 'Senior clerk');
    await userEvent.click(screen.getByRole('button', { name: 'Save the new version' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ effectiveDate: '2031-02-01', expectedVersionNo: 1, title: 'Senior clerk' }));
  });
});
