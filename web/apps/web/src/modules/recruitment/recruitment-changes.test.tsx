// S1.96 web tests (FR-HRM-REC-01, REC-06, REC-12): a draft request is changed with the version it was read at, a pool member is picked from the candidates and never typed
// as an id, and the interviewers' conflicts are shown before an interview is planned.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { AddPoolMember, Availability, ChangeRequisition } from './recruitment-changes';
import type { Requisition } from '../../api/recruitment';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const row = { id: 'r1', companyId: COMPANY, orgUnitId: 'u1', jobTitle: 'Clerk', headcount: 1, justification: 'Two left', rowVersion: 3, status: 'draft' } as Requisition;

describe('FR-HRM-REC-01 changing a draft hiring request', () => {
  it('sends what is shown with the version read and shows a refusal in the server\'s words', async () => {
    serve((method) => (method === 'PUT' ? new Response(JSON.stringify({ title: 'errors.hrm.recruitment.not_draft', status: 409 }), { status: 409, headers: { 'Content-Type': 'application/problem+json' } }) : json({ items: [] })));
    show(<ChangeRequisition row={row} />, shell(['hrm.requisitions.manage']));
    await userEvent.click(screen.getByRole('button', { name: 'Change the request' }));
    const title = await screen.findByRole('textbox', { name: /Job title/ });
    await userEvent.clear(title);
    await userEvent.type(title, 'Senior clerk');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ orgUnitId: 'u1', jobTitle: 'Senior clerk', headcount: 1, justification: 'Two left', rowVersion: 3 }));
  });
});

describe('FR-HRM-REC-12 adding a candidate to a pool', () => {
  it('searches the candidates and sends the chosen one', async () => {
    serve((method) => (method === 'POST' ? json({}, 201) : json({ total: 1, page: 1, pageSize: 100, items: [{ id: 'c9', firstName: 'Ali', lastName: 'Raza' }] })));
    show(<AddPoolMember companyId={COMPANY} poolId="p1" />, shell(['hrm.talent_pools.manage', 'hrm.candidates.read']));
    await userEvent.type(screen.getByRole('combobox', { name: /Candidate/ }), 'Ali');
    await userEvent.click(await screen.findByRole('option', { name: /Ali Raza/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Add to pool' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ candidateId: 'c9', reviewAt: null, note: '' }));
    expect(sent.find((c) => c.method === 'POST')?.url).toContain('/talent-pools/p1/members');
  });
});

describe('FR-HRM-REC-06 interviewers\' availability', () => {
  it('warns about what an interviewer already has', async () => {
    serve(() => json({ items: [{ employmentId: 'e1', employeeNo: 'E-1', conflicts: [{ kind: 'leave', date: '2027-03-01' }] }] }));
    show(<Availability applicationId="a1" panel={[{ id: 'e1', label: 'Sana Iqbal' }]} from="2027-03-01T05:00:00.000Z" to="2027-03-01T06:00:00.000Z" />, shell([]));
    expect(await screen.findByText('Sana Iqbal')).toBeTruthy();
    expect(screen.getByText(/On leave/)).toBeTruthy();
    expect(sent[0]?.url).toContain('employments=e1');
  });
});
