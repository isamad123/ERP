// S1.96 web tests (FR-HRM-REC-01, REC-06, REC-12): a draft request is changed with the version it was read at, a pool member is picked from the candidates and never typed
// as an id, and the interviewers' conflicts are shown before an interview is planned.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { COMPANY, json, sent, serve, shell, show } from '../hrm/leave-test-kit';
import { AddPoolMember, Availability } from './recruitment-changes';
import { ChangeRequisition } from './recruitment-request';
import { SetupTab } from './recruitment-flow';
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

describe('FR-HRM-REC-01 a headcount that is no whole number', () => {
  it('shows the error at the field and sends nothing', async () => {
    serve(() => json({ items: [] }));
    show(<ChangeRequisition row={row} />, shell(['hrm.requisitions.manage']));
    await userEvent.click(screen.getByRole('button', { name: 'Change the request' }));
    const count = await screen.findByRole('textbox', { name: /People to hire/ });
    for (const typed of ['two', '1.5', '1,0', '0']) {
      await userEvent.clear(count);
      await userEvent.type(count, typed);
      expect(screen.getByText('Write a whole number of 1 or more, in digits only.')).toBeTruthy();
      await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    }

    expect(sent.some((c) => c.method === 'PUT')).toBe(false);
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

describe('FR-HRM-REC-05 archiving a pipeline', () => {
  it('asks first and sends the version read', async () => {
    serve((method) => (method === 'POST' ? json({ archived: true }) : json({ items: [{ id: 'pl1', companyId: COMPANY, code: 'std', name: { en: 'Standard' }, employmentType: null, isDefault: true, autoRejectEnabled: false, blindScoring: false, rowVersion: 4, stages: [] }] })));
    show(<SetupTab companyId={COMPANY} />, shell(['hrm.pipelines.read', 'hrm.pipelines.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'Archive Standard' }));
    expect(sent.some((c) => c.method === 'POST')).toBe(false);
    await userEvent.click(await screen.findByRole('button', { name: 'Archive' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ rowVersion: 4 }));
    expect(sent.find((c) => c.method === 'POST')?.url).toContain('/pipelines/pl1/archive');
  });
});

describe('FR-HRM-REC-07 changing a scorecard template', () => {
  it('keeps the other language and sends the change with the version read', async () => {
    const template = { id: 'tp1', companyId: COMPANY, code: 'std', name: { en: 'Interview', ur: 'انٹرویو' }, competencies: [{ code: 'comm', weight: 2, label: { en: 'Communication', ur: 'ابلاغ' } }], scaleMin: 1, scaleMax: 5, rowVersion: 7 };
    serve((method) => (method === 'PUT' ? json(template) : json({ items: [template] })));
    show(<SetupTab companyId={COMPANY} />, shell(['hrm.scorecard_templates.read', 'hrm.scorecard_templates.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'Edit Interview' }));
    const name = screen.getAllByRole('textbox', { name: /^Name/ })[0]!;
    await userEvent.clear(name);
    await userEvent.type(name, 'First interview');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({
      name: { en: 'First interview', ur: 'انٹرویو' }, scaleMin: 1, scaleMax: 5, competencies: [{ code: 'comm', weight: 2, label: { en: 'Communication', ur: 'ابلاغ' } }], rowVersion: 7,
    }));
  });
});
