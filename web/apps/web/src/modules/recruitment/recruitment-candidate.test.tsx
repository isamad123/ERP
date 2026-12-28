// S1.100 item 2 (FR-HRM-REC-09, REC-12, BR-12): the consents of a candidate: to what, which notice, when and how given, until when, when withdrawn.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import { json, problem, sent, serve, shell, show } from '../hrm/leave-test-kit';
import CandidateDialog, { consentLines } from './recruitment-candidate';

const given = (kind: string, at: string, o: Record<string, unknown> = {}) => ({ kind, action: 'given', noticeVersion: 'v1', givenAt: at, expiresAt: null, channel: 'careers_page', ...o });
const RECORDS = [
  given('process_application', '2026-01-05T06:00:00Z'),
  given('talent_pool', '2026-01-05T06:00:00Z', { expiresAt: '2027-01-05T06:00:00Z' }),
  given('talent_pool', '2026-02-01T06:00:00Z', { noticeVersion: 'v2', expiresAt: '2027-02-01T06:00:00Z' }),
  { ...given('talent_pool', '2026-03-01T06:00:00Z'), action: 'withdrawn' },
  given('talent_pool', '2026-04-01T06:00:00Z', { noticeVersion: 'v3' }),
  given('reference_check', '2026-04-02T06:00:00Z', { channel: 'recruiter', noticeVersion: 'recorded' }),
];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-REC-12 BR-12 the consents of a candidate', () => {
  it('a withdrawal ends every earlier consent of its kind and none given later or of another kind', () => {
    const lines = consentLines(RECORDS);
    expect(lines.map((l) => [l.kind, l.version, l.withdrawnAt?.slice(0, 10) ?? null])).toEqual([
      ['reference_check', null, null], ['talent_pool', 'v3', null], ['talent_pool', 'v2', '2026-03-01'], ['talent_pool', 'v1', '2026-03-01'], ['process_application', 'v1', null],
    ]);
    // A withdrawal recorded without a consent before it is not hidden.
    expect(consentLines([{ ...given('reference_check', '2026-05-01T06:00:00Z'), action: 'withdrawn' }])).toEqual([{ kind: 'reference_check', version: null, channel: null, givenAt: null, expiresAt: null, withdrawnAt: '2026-05-01T06:00:00Z' }]);
  });

  it('shows them on the page of the candidate, read once', async () => {
    serve(() => json({ id: 'c1', firstName: 'Ali', lastName: 'Raza', email: 'ali@example.test', source: 'careers_page', lastAppliedAt: null, applicationsInView: [{ id: 'a1', postingId: 'p1', postingTitle: 'Clerk', status: 'active', submittedAt: '2026-01-05T06:00:00Z', reviewNeeded: false }], consents: RECORDS }));
    show(<CandidateDialog id="c1" onClose={() => undefined} />, shell(['hrm.candidates.read']));
    const rows = within(await screen.findByRole('list', { name: 'Consents' })).getAllByRole('listitem');
    expect(rows).toHaveLength(5);
    expect(rows[0]!.textContent).toContain('None was published');
    expect(rows[0]!.textContent).toContain('recorded by a recruiter');
    expect(rows[0]!.textContent).toMatch(/WithdrawnNo$/);
    expect(rows[2]!.textContent).toContain('v2');
    expect(rows[2]!.textContent).toMatch(/Withdrawn1 March 2026/);
    expect(screen.getByText('Ali Raza')).toBeTruthy();
    expect(screen.getByText('Clerk')).toBeTruthy();
    expect(sent.map((c) => c.url)).toEqual(['/api/hrm/recruitment/candidates/c1']);
  });

  it('says that none is recorded, and a refusal in words with a way to read again', async () => {
    serve(() => json({ id: 'c1', source: null, lastAppliedAt: null, consents: [] }));
    show(<CandidateDialog id="c1" onClose={() => undefined} />, shell(['hrm.candidates.read']));
    expect(await screen.findByText('No consent is recorded.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.data.not_found', 404));
    show(<CandidateDialog id="c1" onClose={() => undefined} />, shell(['hrm.candidates.read']));
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('R-3167 a refusal without a text of its own is told in words that fit reading', async () => {
    serve(() => problem('errors.hrm.candidate.brand_new_rule', 403));
    show(<CandidateDialog id="c1" onClose={() => undefined} />, shell(['hrm.candidates.read']));
    expect(await screen.findByText('The server refused to show this candidate (errors.hrm.candidate.brand_new_rule).')).toBeTruthy();
    expect(screen.queryByText(/change was refused/)).toBeNull();
  });
});
