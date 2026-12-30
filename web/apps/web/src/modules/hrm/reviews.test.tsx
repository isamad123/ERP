// Reviews (slice S1.49b; FR-HRM-PRF-04, FR-HRM-PRF-09, GHR-02, FR-XM-32): the rater's inbox and rate page, the team's reviews, a person's review page with anonymous groups that never name a rater, sign-off,
// acknowledgement, the outcome suggestions and their bands; each state, the server's refusal, Urdu and the logical-properties rule.
import { Suspense } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/reviews.en.json';
import ur from '@erp/i18n/messages/reviews.ur.json';
import BEFORE from '../../../../../../tests/WebAnswers/review-before-signoff.json';
import COLLEAGUE from '../../../../../../tests/WebAnswers/directory-colleague.json';
import OWN_BEFORE from '../../../../../../tests/WebAnswers/review-own-before-signoff.json';
import CALIBRATED from '../../../../../../tests/WebAnswers/review-calibrated.json';
import OUTCOMES from '../../../../../../tests/WebAnswers/review-outcomes.json';
import WAITING_GROUP from '../../../../../../tests/WebAnswers/review-waiting.json';
import WAITING_REVIEWERS from '../../../../../../tests/WebAnswers/review-waiting-reviewers.json';
import { approvalCardFor } from '../kernel/approval-cards';
import '../hrm';
import css from './reviews.css?raw';
import { assignment, cycle as _cycle, inboxItem, json, myCycle, open, posts, problem, released, reviewers, sent, shell, stub } from './reviews-test-kit';
import { show } from './performance-test-kit';

void _cycle;
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const BASE = '/api/hrm/performance';
const RESPOND = ['hrm.review_participants.read', 'hrm.review_assignments.respond'];
const TEAM = ['hrm.review_participants.read', 'hrm.review_assignments.manage'];
/** The real answer before the sign-off while a peer is still asked (R-3571). */
const WAITING = { ...BEFORE, groups: [WAITING_GROUP] };
const never = () => new Promise<Response>(() => undefined) as unknown as Response;

describe('FR-HRM-PRF-04 reviews I am asked to give', () => {
  const inbox = (items: unknown[]) => (u: string) => (u === `${BASE}/my-reviews` ? json({ items }) : undefined);

  it('lists the reviews with their state and opens an answerable one on the rate page', async () => {
    stub((_m, u) => inbox([inboxItem(), inboxItem({ assignmentId: 'a2', status: 'submitted', answerable: false, subject: { employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Team' } })])(u)
      ?? (u === `${BASE}/assignments/a1/form` ? json(assignment()) : undefined));
    open('/performance/reviews', RESPOND);
    const table = await screen.findByRole('table', { name: 'Reviews I am asked to give' });
    expect(within(table).getByText('E-2 Sana Colleague')).toBeTruthy();
    expect(within(table).getByText('E-3 Zain Team')).toBeTruthy();
    expect(within(table).getAllByText('Submitted').length).toBeGreaterThan(0);
    expect(within(table).getAllByRole('button')).toHaveLength(1); // only the answerable one has Open
    await userEvent.setup().click(within(table).getByRole('button', { name: 'Open the Manager review of E-2 Sana Colleague' }));
    expect(await screen.findByRole('heading', { name: 'Give a review' })).toBeTruthy();
    expect(await screen.findByDisplayValue('Good so far')).toBeTruthy();
  });

  it('links my own review of each cycle to its results page', async () => {
    stub((_m, u) => inbox([])(u) ?? (u === `${BASE}/my` ? json({ employments: [], cycles: [myCycle({ participantId: 'p1', participantStatus: 'manager_review' })] }) : undefined));
    open('/performance/reviews', RESPOND);
    const link = await screen.findByRole('link', { name: 'My review in Annual review 2026' });
    expect(link.getAttribute('href')).toBe('/performance/reviews/p1');
    expect(await screen.findByText('Nothing to review')).toBeTruthy();
  });

  it('shows loading, error and permission-denied states', async () => {
    stub(() => never());
    open('/performance/reviews', RESPOND);
    expect((await screen.findAllByRole('status')).length).toBeGreaterThan(0);
    cleanup();
    stub((_m, u) => (u === `${BASE}/my-reviews` ? problem('errors.generic', 500) : undefined));
    open('/performance/reviews', RESPOND);
    expect(await screen.findByText('Your reviews could not be loaded.')).toBeTruthy();
    cleanup();
    stub();
    open('/performance/reviews', ['hrm.review_participants.read']);
    expect(await screen.findByText('No reviews for you')).toBeTruthy();
    cleanup();
    stub();
    open('/performance/reviews', []);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-04 the rate page', () => {
  const at = (a = assignment(), extra?: (m: string, u: string, b: Record<string, unknown> | undefined) => Response | undefined) => {
    stub((m, u, b) => extra?.(m, u, b) ?? (u === `${BASE}/assignments/a1/form` ? json(a) : u === `${BASE}/my-reviews` ? json({ items: [] }) : undefined));
    open('/performance/reviews/rate/a1', RESPOND);
  };

  it('shows only the person reviewed and saves a draft with the row version it read', async () => {
    at(assignment(), (m, u) => (m === 'PUT' && u.endsWith('/answers') ? json({ assignmentId: 'a1', status: 'in_progress', rowVersion: 8 }) : undefined));
    expect(await screen.findByText('E-2 Sana Colleague')).toBeTruthy();
    expect(screen.queryByText('This review is anonymous')).toBeNull();
    const user = userEvent.setup();
    const box = await screen.findByRole('textbox', { name: 'Comments on work' });
    await user.clear(box);
    await user.type(box, 'Reliable');
    await user.click(screen.getByRole('button', { name: 'Save draft' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ method: 'PUT', url: `${BASE}/assignments/a1/answers`, body: { rowVersion: 7, answers: { c1: 'Reliable' } } });
  });

  it('says clearly that an anonymous review never shows the rater\'s name, and offers to decline only a peer review', async () => {
    at(assignment({ reviewType: 'peer', isAnonymous: true }), (m, u) => (m === 'POST' && u.endsWith('/decline') ? json({}) : undefined));
    expect(await screen.findByText('This review is anonymous')).toBeTruthy();
    expect(screen.getByText(/Your name is never shown with your answers/)).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Decline' }));
    const dialog = await screen.findByRole('dialog', { name: 'Decline this review' });
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'I do not know this person');
    await user.click(within(dialog).getByRole('button', { name: 'Decline review' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/assignments/a1/decline`, body: { reason: 'I do not know this person' } });
  });

  it('offers no decline for a manager review', async () => {
    at();
    await screen.findByRole('button', { name: 'Submit review' });
    expect(screen.queryByRole('button', { name: 'Decline' })).toBeNull();
  });

  it('saves and then submits, and shows the server\'s field error beside the answer without submitting', async () => {
    at(assignment(), (m) => (m === 'PUT' ? problem('errors.generic', 400, { q1: ['errors.hrm.performance.review_not_open'] }) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Submit review' }));
    expect(await screen.findByText('Correct the marked answers and try again.')).toBeTruthy();
    expect(screen.getByText('This review is not open for answers now.')).toBeTruthy();
    expect(sent.some((c) => c.url.endsWith('/submit'))).toBe(false);
  });

  it('submits after saving', async () => {
    at(assignment(), (m, u) => (m === 'PUT' ? json({ assignmentId: 'a1', status: 'in_progress', rowVersion: 8 }) : m === 'POST' && u.endsWith('/submit') ? json({}) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Submit review' }));
    await waitFor(() => expect(posts().map((p) => `${p.method} ${p.url}`)).toEqual([`PUT ${BASE}/assignments/a1/answers`, `POST ${BASE}/assignments/a1/submit`]));
  });

  it('is read only when the server says the review cannot be edited', async () => {
    at(assignment({ canEdit: false, status: 'submitted' }));
    expect(await screen.findByText('You have submitted this review. It cannot be changed.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save draft' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Submit review' })).toBeNull();
    expect((await screen.findByRole('textbox', { name: 'Comments on work' })).hasAttribute('disabled')).toBe(true);
  });

  it('shows the not-found, error and denied states', async () => {
    at(assignment(), (_m, u) => (u === `${BASE}/assignments/a1/form` ? problem('errors.hrm.performance.assignment_unknown', 404) : undefined));
    expect(await screen.findByText('Review not found')).toBeTruthy();
    cleanup();
    at(assignment(), (_m, u) => (u === `${BASE}/assignments/a1/form` ? problem('errors.generic', 500) : undefined));
    expect(await screen.findByText('The review could not be loaded.')).toBeTruthy();
    cleanup();
    stub();
    open('/performance/reviews/rate/a1', ['hrm.review_participants.read']);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-09 team reviews', () => {
  const row = (extra: Record<string, unknown> = {}) => ({ participantId: 'p2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', managerName: 'Boss Person', status: 'manager_review', isMine: false, selfSubmitted: true,
    managerSubmitted: false, skipLevelSubmitted: false, peersInvited: 3, proposals: 1, signoffWaiting: true, signedOffAt: null, acknowledgedAt: null, ...extra });
  const head = { id: 'cy1', name: 'Annual review 2026', status: 'in_progress', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', reviewTypes: ['self', 'manager'] };
  const at = (permissions: string[], extra?: (m: string, u: string) => Response | undefined) => {
    stub((m, u) => extra?.(m, u) ?? (u === `${BASE}/cycles/cy1/reviews` ? json({ cycle: head, items: [row(), row({ participantId: 'p3', employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Team', signedOffAt: '2026-11-30T05:00:00Z', signoffWaiting: false })] }) : undefined));
    open('/performance/reviews/team', permissions);
  };

  it('lists the cycle newest first with each review\'s progress and links to the participant', async () => {
    at(TEAM);
    const table = await screen.findByRole('table', { name: 'Reviews of the cycle' });
    const link = within(table).getByRole('link', { name: 'E-2 Sana Colleague' });
    expect(link.getAttribute('href')).toBe('/performance/reviews/p2');
    expect(within(table).getByText('Waiting for sign-off')).toBeTruthy();
    expect(within(table).getByText(/^Signed off/)).toBeTruthy();
    expect(within(table).getAllByText('Not used').length).toBe(4); // the cycle has no skip-level and no peer reviews
    expect(await screen.findByRole('button', { name: /Review cycle/ })).toBeTruthy();
    expect(sent.some((c) => c.url === `${BASE}/cycles/cy1/reviews`)).toBe(true); // the newest cycle is chosen
  });

  it('R-3586 says that the number of peers is not shown instead of leaving the cell empty', async () => {
    at(TEAM, (_m, u) => (u === `${BASE}/cycles/cy1/reviews` ? json({ cycle: { ...head, reviewTypes: [...head.reviewTypes, 'peer'] }, items: [row(), row({ participantId: 'p3', employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Team', peersInvited: null })] }) : undefined));
    const table = await screen.findByRole('table', { name: 'Reviews of the cycle' });
    expect(within(table).getAllByText('Not shown')).toHaveLength(1);
    expect(within(table).getAllByRole('cell').every((c) => c.textContent !== '')).toBe(true);
  });

  it('shows the create button only to a person who manages cycles, and shows what was created', async () => {
    at(TEAM);
    await screen.findByRole('table', { name: 'Reviews of the cycle' });
    expect(screen.queryByRole('button', { name: /Create the self/ })).toBeNull();
    cleanup();
    at([...TEAM, 'hrm.review_cycles.manage'], (m, u) => (m === 'POST' && u === `${BASE}/cycles/cy1/assignments/generate` ? json({ participants: 2, created: { self: 2, manager: 2, skip_level: 0 } }) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Create the self, manager and skip-level reviews' }));
    expect(await screen.findByText('Self reviews: 2. Manager reviews: 2. Skip-level reviews: 0.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: `${BASE}/cycles/cy1/assignments/generate` });
  });

  it('shows the empty, error and denied states', async () => {
    at(TEAM, (_m, u) => (u === `${BASE}/cycles/cy1/reviews` ? json({ cycle: head, items: [] }) : undefined));
    expect(await screen.findByText('No reviews yet')).toBeTruthy();
    cleanup();
    at(TEAM, (_m, u) => (u === `${BASE}/cycles/cy1/reviews` ? problem('errors.generic', 500) : undefined));
    expect(await screen.findByText('The team reviews could not be loaded.')).toBeTruthy();
    cleanup();
    at(TEAM, (_m, u) => (u === `${BASE}/cycles/cy1/reviews` ? problem('errors.iam.forbidden', 403) : undefined));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-PRF-09 a person\'s review page', () => {
  const at = (opts: { rev?: unknown; res?: unknown; perms?: string[] }, extra?: (m: string, u: string) => Response | undefined) => {
    stub((m, u) => extra?.(m, u) ?? (u === `${BASE}/participants/p2/reviews` ? json(opts.rev ?? reviewers()) : u === `${BASE}/participants/p2/results` ? json(opts.res ?? released()) : undefined));
    open('/performance/reviews/p2', opts.perms ?? [...TEAM, 'hrm.review_participants.signoff']);
  };
  const anon = (extra: Record<string, unknown>) => ({ reviewType: 'peer', anonymous: true, invited: 4, minRespondents: 3, ...extra });

  it('FR-HRM-PRF-04 a withheld anonymous group shows only the withheld notice, never a figure or a comment', async () => {
    at({ res: released({ groups: [{ ...anon({ withheld: true, waiting: false }), answered: 2, averageScore: 4.9, comments: [{ blockId: 'c1', text: 'SECRET-COMMENT' }], blocks: [{ blockId: 'q1', kind: 'rating', count: 2, average: 4.9, counts: null }] } as never] }) });
    expect(await screen.findByText(/withheld until at least 3 people have answered/)).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/SECRET-COMMENT/);
    expect(document.body.textContent).not.toMatch(/4\.9/);
    expect(screen.queryByText(/Average score/)).toBeNull();
  });

  it('FR-HRM-PRF-04 a shown anonymous group has the average, the figures by question and the comments with no name', async () => {
    at({ rev: reviewers({ proposals: [] }), res: released({ groups: [anon({ withheld: false, answered: 3, answersHidden: false, averageScore: 4.2,
      blocks: [{ blockId: 'q1', kind: 'rating', count: 3, average: 4.2, counts: null }], comments: [{ blockId: 'c1', text: 'Dependable colleague' }] }) as never] }) });
    expect(await screen.findByText('3 of 4 answered')).toBeTruthy();
    expect(screen.getByText('Average score: 4.2')).toBeTruthy();
    expect(screen.getByText(/Quality of work/)).toBeTruthy();
    expect(screen.getByText('Dependable colleague')).toBeTruthy();
    expect(screen.queryByText(/Pia Proposed|E-7/)).toBeNull();
  });

  it('shows a named group\'s answers read only with each reviewer\'s score, and the final result', async () => {
    at({ res: released({ groups: [{ reviewType: 'manager', anonymous: false, items: [{ assignmentId: 'm1', reviewerEmploymentId: 'e9', name: 'Boss Person', submittedAt: '2026-11-10T05:00:00Z', score: 4.5, answersHidden: false, answers: { q1: 4, c1: 'Strong year' } }] }] }) });
    expect(await screen.findByDisplayValue('Strong year')).toBeTruthy();
    expect((screen.getByDisplayValue('Strong year') as HTMLTextAreaElement).disabled).toBe(true);
    expect(screen.getByText('Boss Person')).toBeTruthy();
    expect(screen.getByText('Final rating: Exceeds')).toBeTruthy();
    expect(screen.getByText('Final score: 4.25')).toBeTruthy();
  });

  it('lists named reviewers but only counts for an anonymous kind, and never asks who a peer is', async () => {
    at({ rev: reviewers({ proposals: [] }) });
    expect(await screen.findByText('E-9 Boss Person')).toBeTruthy();
    expect(screen.getByText('3 invited')).toBeTruthy();
    expect(screen.getByText(/^Not all answers are in yet\./)).toBeTruthy();
    cleanup();
    at({ rev: reviewers({ proposals: [], groups: [{ reviewType: 'peer', anonymous: true, waiting: false, invited: null, answered: null, minRespondents: 3, complete: false }] }) });
    expect(await screen.findByText(/withheld until at least 3 people have answered/)).toBeTruthy();
    expect(screen.queryByText(/invited/)).toBeNull(); // the number would tell how many answered
    expect(screen.queryByRole('button', { name: 'Stop asking' })).toBeNull();
    cleanup();
    at({ rev: reviewers({ proposals: [], groups: [{ reviewType: 'peer', anonymous: true, waiting: false, invited: 3, answered: 3, minRespondents: 3, complete: true }] }) });
    expect(await screen.findByText('3 answered')).toBeTruthy();
    expect(sent.every((c) => c.method === 'GET' ? !/reviewer|rater|peer-?id/i.test(c.url.replace(/\/reviews$/, '')) : true)).toBe(true);
  });

  it('R-3571 while somebody is still asked, the page and the approval say only that not all answers are in', async () => {
    at({ rev: reviewers({ proposals: [], groups: [WAITING_REVIEWERS as never] }), res: WAITING });
    expect(await screen.findAllByText('Not all answers are in yet. The combined result appears once nobody is still being asked.')).toHaveLength(2);
    expect(document.body.textContent).not.toMatch(/of 4 answered|Average score: 3|Words of a peer|at least/);
    cleanup();
    stub((_m, u) => (u === `${BASE}/participants/p2/results` ? json(WAITING) : undefined));
    const Card = approvalCardFor('hrm.review_signoff')!;
    show(<Suspense fallback={null}><Card documentType="hrm.review_signoff" documentId="p2" companyId="c1" instanceId="i1" requesterUserId={null} /></Suspense>, shell(TEAM));
    expect(await screen.findByText(/^Not all answers are in yet\./, undefined, { timeout: 5000 })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Stop asking' })).toBeNull();
  });

  it('R-3571 the manager stops asking the peers, after a question, without anybody being named', async () => {
    at({ rev: reviewers({ proposals: [], groups: [WAITING_REVIEWERS as never] }) }, (m, u) => (m === 'POST' && u.endsWith('/assignments/stop') ? json({ participantId: 'p2', reviewType: 'peer' }) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Stop asking' }));
    const dialog = await screen.findByRole('dialog', { name: 'Stop asking' });
    expect(posts()).toHaveLength(0);
    await user.click(within(dialog).getByRole('button', { name: 'Stop asking' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/participants/p2/assignments/stop`, body: { reviewType: 'peer' } });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    cleanup();
    at({ rev: reviewers({ subjectIsMe: true, canManage: false, canPropose: false, proposals: [], groups: [WAITING_REVIEWERS as never] }), res: OWN_BEFORE });
    expect(await screen.findByText(/^Not all answers are in yet\./)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Stop asking' })).toBeNull();
  });

  it('R-3585 a stop without a clear answer is "not known": the question stays, the page is read again, and nobody is told that it was not done', async () => {
    let asked = 0;
    at({ rev: reviewers({ proposals: [], groups: [WAITING_REVIEWERS as never] }) }, (m, u) => (m === 'POST' && u.endsWith('/assignments/stop') ? (asked++ === 0 ? problem('errors.generic', 502) : json({ participantId: 'p2', reviewType: 'peer' })) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Stop asking' }));
    const dialog = await screen.findByRole('dialog', { name: 'Stop asking' });
    const read = sent.filter((c) => c.method === 'GET' && c.url === `${BASE}/participants/p2/reviews`).length;
    await user.click(within(dialog).getByRole('button', { name: 'Stop asking' }));
    expect(await within(dialog).findByText(/^The server gave no clear answer/)).toBeTruthy();
    await waitFor(() => expect(sent.filter((c) => c.method === 'GET' && c.url === `${BASE}/participants/p2/reviews`).length).toBeGreaterThan(read));
    await user.click(within(dialog).getByRole('button', { name: 'Stop asking' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('approves a proposed peer and rejects another with a reason', async () => {
    at({ rev: reviewers({ proposals: [
      { assignmentId: 'pr1', reviewType: 'peer', reviewerEmploymentId: 'e7', employeeNo: 'E-7', name: 'Pia Proposed', source: 'employee' },
      { assignmentId: 'pr2', reviewType: 'peer', reviewerEmploymentId: 'e8', employeeNo: 'E-8', name: 'Omar Other', source: 'employee' }] }) }, (m, u) => (m === 'POST' && u.includes('/decide') ? json({}) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Approve E-7 Pia Proposed' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/assignments/pr1/decide`, body: { approve: true } });
    await user.click(screen.getByRole('button', { name: 'Reject E-8 Omar Other' }));
    const dialog = await screen.findByRole('dialog', { name: 'Reject E-8 Omar Other' });
    await user.type(within(dialog).getByRole('textbox', { name: 'Reason' }), 'Not a close colleague');
    await user.click(within(dialog).getByRole('button', { name: 'Reject proposal' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]).toMatchObject({ url: `${BASE}/assignments/pr2/decide`, body: { approve: false, reason: 'Not a close colleague' } });
  });

  it('cancels a pending reviewer', async () => {
    at({ rev: reviewers({ proposals: [] }) }, (m, u) => (m === 'POST' && u.endsWith('/cancel') ? json({}) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Cancel the review by E-9 Boss Person' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/assignments/m1/cancel` });
  });

  it('G33 (B157) lets the person reviewed look a colleague up in the staff directory and propose them, as peers only', async () => {
    at({ rev: reviewers({ subjectIsMe: true, canManage: false, canPropose: true, proposals: [] }), res: OWN_BEFORE, perms: ['hrm.review_participants.read', 'hrm.review_assignments.respond'] },
      (m, u) => (u.startsWith('/api/hrm/feedback/colleagues') ? json(COLLEAGUE) : m === 'POST' && u === `${BASE}/participants/p2/assignments` ? json({ id: 'x', reviewType: 'peer', status: 'proposed' }, 201) : undefined));
    const user = userEvent.setup();
    const [colleague] = COLLEAGUE.people;
    await user.type(await screen.findByRole('combobox', { name: /^Reviewer/ }), colleague!.name);
    expect(screen.queryByRole('button', { name: /Approve/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /Review type/ })).toBeNull();
    await user.click(await screen.findByRole('option', { name: new RegExp(colleague!.name) }, { timeout: 3000 }));
    await user.click(screen.getByRole('button', { name: 'Propose peer' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/participants/p2/assignments`, body: { reviewType: 'peer', reviewerEmploymentId: colleague!.employmentId } });
    expect(sent.some((c) => c.url.startsWith('/api/hrm/employments'))).toBe(false);
  });

  it('G33 (B157) says who names the peers when the company keeps no staff directory', async () => {
    at({ rev: reviewers({ subjectIsMe: true, canManage: false, canPropose: true, proposals: [] }), res: OWN_BEFORE, perms: ['hrm.review_participants.read', 'hrm.review_assignments.respond'] },
      (_m, u) => (u.startsWith('/api/hrm/feedback/colleagues') ? json({ ...COLLEAGUE, enabled: false, people: [] }) : undefined));
    expect(await screen.findByText(/Tell your manager or HR whom to ask/)).toBeTruthy();
    expect(screen.queryByRole('combobox')).toBeNull();
  });

  it('G33 (B157) a manager looks a colleague up the same way, and finds the own team when there is no directory', async () => {
    at({ rev: reviewers({ proposals: [] }) }, (_m, u) => (u.startsWith('/api/hrm/feedback/colleagues') ? json(COLLEAGUE) : undefined));
    const user = userEvent.setup();
    await user.type(await screen.findByRole('combobox', { name: /^Reviewer/ }), COLLEAGUE.people[0]!.name);
    expect(await screen.findByRole('option', { name: new RegExp(COLLEAGUE.people[0]!.name) }, { timeout: 3000 })).toBeTruthy();
    cleanup();
    at({ rev: reviewers({ proposals: [] }) }, (_m, u) => (u.startsWith('/api/hrm/feedback/colleagues') ? json({ ...COLLEAGUE, enabled: false, people: [] }) : undefined));
    await user.type(await screen.findByRole('combobox', { name: /^Reviewer/ }), 'E-5');
    expect(await screen.findByRole('option', { name: 'E-5' }, { timeout: 3000 })).toBeTruthy();
  });

  it('G33 (A40) the manager and HR read the answers before the sign-off, marked as not signed off, with nobody named among the peers', async () => {
    at({ res: BEFORE });
    expect(await screen.findByText('Not signed off yet')).toBeTruthy();
    expect(screen.getByText('Manager score: 4.25')).toBeTruthy();
    expect(screen.queryByText(/Final rating/)).toBeNull();
    const results = within(screen.getByRole('region', { name: 'Results' }));
    const manager = results.getByRole('region', { name: 'Manager review' });
    expect(within(manager).getByDisplayValue('Words of the manager')).toBeTruthy();
    expect(within(manager).queryByText('Your notes')).toBeNull(); // the questions put to the person reviewed are not shown empty here
    const own = results.getByRole('region', { name: 'Self review' });
    expect(within(own).getByDisplayValue('My own words')).toBeTruthy();
    expect(within(own).queryByText('Teamwork')).toBeNull();
    const peers = results.getByRole('region', { name: 'Peer review' });
    expect(within(peers).getByText('3 of 3 answered')).toBeTruthy();
    expect(within(peers).getByText('Average score: 3')).toBeTruthy();
    expect(within(peers).getByText('Words of a peer 3')).toBeTruthy();
  });

  it('G33 (A40) says that the sign-off waits, also after the page is opened again, and offers no second request', async () => {
    at({ res: { ...BEFORE, signoff: { ...BEFORE.signoff, waiting: true } } });
    expect(await screen.findByText('The sign-off request is waiting for a decision by HR.')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for sign-off' })).toBeNull();
  });

  it('G33 (A40) the approval of the sign-off shows the same answers', async () => {
    stub((_m, u) => (u === `${BASE}/participants/p2/results` ? json(BEFORE) : undefined));
    const Card = approvalCardFor('hrm.review_signoff')!;
    show(<Suspense fallback={null}><Card documentType="hrm.review_signoff" documentId="p2" companyId="c1" instanceId="i1" requesterUserId={null} /></Suspense>, shell(TEAM));
    expect(await screen.findByDisplayValue('Words of the manager', undefined, { timeout: 5000 })).toBeTruthy();
    expect(screen.getByText('Not signed off yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for sign-off' })).toBeNull();
  });

  it('G33 (B158) without a smallest number the page says that nobody will see the answers, never "at least 0"', async () => {
    at({ rev: reviewers({ proposals: [], groups: [{ reviewType: 'peer', anonymous: true, waiting: true, invited: 3, answered: null, minRespondents: 0, complete: false }] }), res: { ...BEFORE, groups: [{ reviewType: 'peer', anonymous: true, withheld: true, waiting: true, invited: 3, minRespondents: 0 }] } });
    expect(await screen.findAllByText(/shown to nobody, because your company has not set how many people must answer/)).toHaveLength(2);
    expect(document.body.textContent).not.toMatch(/at least 0/);
  });

  it('R-3557 offers the kinds of the round only, and not one whose combined result is shown', async () => {
    const shown = { reviewType: 'peer' as const, anonymous: true as const, waiting: false, invited: 3, answered: 3, minRespondents: 3, complete: true };
    const own = { reviewType: 'self' as const, anonymous: false as const, reviewers: [] };
    const hr = [...TEAM, 'hrm.review_cycles.manage'];
    at({ rev: reviewers({ proposals: [], groups: [own, ...reviewers().groups.slice(0, 1), shown] }), perms: hr });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Review type/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Manager review']);
    cleanup();
    at({ rev: reviewers({ proposals: [], groups: [own, shown] }), perms: hr });
    expect(await screen.findByText('3 answered')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Add reviewer' })).toBeNull();
  });

  it('lets HR add a reviewer of a chosen type', async () => {
    at({ rev: reviewers({ proposals: [], groups: [...reviewers().groups, { reviewType: 'skip_level', anonymous: false, reviewers: [] }] }), perms: [...TEAM, 'hrm.review_cycles.manage'] }, (m, u) => (m === 'POST' && u === `${BASE}/participants/p2/assignments` ? json({ id: 'x', reviewType: 'skip_level', status: 'pending' }, 201) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Review type/ }));
    await user.click(await screen.findByRole('option', { name: 'Skip-level review' }));
    await user.type(screen.getByRole('combobox', { name: /^Reviewer/ }), 'E-6');
    await user.click(await screen.findByRole('option', { name: 'E-6' }, { timeout: 3000 }));
    await user.click(screen.getByRole('button', { name: 'Add reviewer' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ body: { reviewType: 'skip_level', reviewerEmploymentId: 'e6' } });
  });

  it('G34 FR-HRM-PRF-05 (B162) the person sees the rating in force after a calibration beside the rating of the review', async () => {
    at({ res: CALIBRATED, perms: ['hrm.review_participants.read'] });
    expect(await screen.findByText('Final rating: 4')).toBeTruthy();
    expect(screen.getByText('Rating in force after calibration: 3')).toBeTruthy();
    cleanup();
    at({ res: { ...CALIBRATED, final: { ...CALIBRATED.final, inForce: '4' } }, perms: ['hrm.review_participants.read'] });
    expect(await screen.findByText('Final rating: 4')).toBeTruthy();
    expect(screen.queryByText(/after calibration/)).toBeNull();
  });

  it('tells the person reviewed that the review is not released yet', async () => {
    at({ rev: reviewers({ subjectIsMe: true, canManage: false, proposals: [] }), res: { participantId: 'p2', released: false, status: 'manager_review', cycle: { id: 'cy1', name: 'Annual review 2026' }, subject: { employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me' }, subjectIsMe: true }, perms: ['hrm.review_participants.read', 'hrm.review_participants.acknowledge'] });
    expect(await screen.findByText('Your review is not released yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Ask for sign-off' })).toBeNull();
  });

  it('asks for sign-off and shows that it waits for HR when the answer is 202', async () => {
    at({}, (m, u) => (m === 'POST' && u.endsWith('/signoff-request') ? new Response(JSON.stringify({ participantId: 'p2', instanceId: 'i1' }), { status: 202, headers: { 'Content-Type': 'application/json' } }) : undefined));
    // a review that is not signed off yet
    cleanup();
    at({ res: released({ status: 'manager_review' }) }, (m, u) => (m === 'POST' && u.endsWith('/signoff-request') ? new Response(JSON.stringify({ participantId: 'p2', instanceId: 'i1' }), { status: 202, headers: { 'Content-Type': 'application/json' } }) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Ask for sign-off' }));
    expect(await screen.findByText('The sign-off request is waiting for a decision by HR.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: `${BASE}/participants/p2/signoff-request` });
    expect(screen.queryByRole('button', { name: 'Ask for sign-off' })).toBeNull();
  });

  it('acknowledges a signed-off review with an optional comment', async () => {
    at({ rev: reviewers({ subjectIsMe: true, canManage: false, proposals: [] }), res: released({ subjectIsMe: true, signoff: { requestedAt: null, waiting: false, signedOffAt: '2026-11-30T05:00:00Z', acknowledgedAt: null, comment: null, rowVersion: 2 } }),
      perms: ['hrm.review_participants.read', 'hrm.review_participants.acknowledge'] }, (m, u) => (m === 'POST' && u.endsWith('/acknowledge') ? json({}) : undefined));
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: /Your comment/ }), 'Thank you');
    await user.click(screen.getByRole('button', { name: 'Acknowledge' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: `${BASE}/participants/p2/acknowledge`, body: { comment: 'Thank you' } });
  });

  it('shows the server\'s refusal of a decision', async () => {
    at({}, (m, u) => (m === 'POST' && u.includes('/decide') ? problem('errors.hrm.performance.own_proposal_decision', 409) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Approve E-7 Pia Proposed' }));
    expect(await screen.findByText(/own proposal|your own/i)).toBeTruthy();
  });

  it('shows the error, not-found and denied states', async () => {
    at({}, (_m, u) => (u.endsWith('/results') ? problem('errors.generic', 500) : undefined));
    expect(await screen.findByText('The results could not be loaded.')).toBeTruthy();
    cleanup();
    at({}, () => problem('errors.hrm.performance.participant_unknown', 404));
    expect(await screen.findByText('Review not found')).toBeTruthy();
    cleanup();
    at({ perms: [] });
    expect(await screen.findByText('You may not see this')).toBeTruthy();
    cleanup();
    at({}, (_m, u) => (u.endsWith('/reviews') ? never() : undefined));
    expect((await screen.findAllByRole('status')).length).toBeGreaterThan(0);
  });
});

describe('FR-HRM-PRF-09 outcomes', () => {
  const OUT = ['hrm.review_participants.read', 'hrm.review_participants.outcomes'];
  const outcomes = (extra: Record<string, unknown> = {}) => ({ cycle: { id: 'cy1', name: 'Annual review 2026', status: 'in_progress', cycleType: 'annual', periodStart: '2026-01-01', periodEnd: '2026-12-31', reviewTypes: [] }, rulesSet: true,
    bands: [{ minScore: 4, maxScore: 5, suggestion: 'increment' }], items: [
      { participantId: 'p2', employmentId: 'e2', finalRating: 'Exceeds', finalScore: 4.25, suggestion: 'increment', eligible: true, notEligibleReason: null, signedOffAt: '2026-11-30T05:00:00Z' },
      { participantId: 'p3', employmentId: 'e3', finalRating: 'Meets', finalScore: 3, suggestion: null, eligible: false, notEligibleReason: 'errors.hrm.performance.outcome_no_suggestion', signedOffAt: null }], ...extra });
  const at = (permissions: string[], extra?: (m: string, u: string) => Response | undefined) => {
    stub((m, u) => extra?.(m, u) ?? (u === `${BASE}/cycles/cy1/outcomes` ? json(outcomes()) : u === `${BASE}/cycles/cy1/reviews` ? json({ cycle: outcomes().cycle, items: [
      { participantId: 'p2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague' }, { participantId: 'p3', employmentId: 'e3', employeeNo: 'E-3', name: 'Zain Team' }] }) : undefined));
    open('/performance/reviews/outcomes', permissions);
  };

  it('G34 FR-HRM-PRF-09 (B162) shows the rating the suggestion is read at beside the rating of the review', async () => {
    at(OUT, (_m, u) => (u === `${BASE}/cycles/cy1/outcomes` ? json(OUTCOMES) : undefined));
    const table = await screen.findByRole('table', { name: 'Outcome suggestions' });
    const row = within(table).getByText('Rating in force after calibration: 3').closest('tr') as HTMLElement;
    expect(within(row).getByText('4')).toBeTruthy();
  });

  it('lists the suggestions with the person\'s name, says they are suggestions only and edits the bands', async () => {
    at([...OUT, 'hrm.review_cycles.manage'], (m, u) => (m === 'PUT' && u === `${BASE}/cycles/cy1/outcome-rules` ? json({}) : undefined));
    const table = await screen.findByRole('table', { name: 'Outcome suggestions' });
    expect(screen.getByText(/suggestions only\. They change no pay/)).toBeTruthy();
    await waitFor(() => expect(within(table).getByRole('link', { name: 'E-2 Sana Colleague' })).toBeTruthy());
    expect(within(table).getByText('Increment')).toBeTruthy();
    expect(within(table).getByText('4.25')).toBeTruthy();
    expect(within(table).getByText('No suggestion')).toBeTruthy();
    const user = userEvent.setup();
    const max = await screen.findByRole('textbox', { name: 'Highest score' });
    await user.clear(max);
    await user.type(max, '4.5');
    await user.click(screen.getByRole('button', { name: 'Add a band' }));
    const second = screen.getByRole('group', { name: 'Band 2' });
    await user.type(within(second).getByRole('textbox', { name: 'Lowest score' }), '4.6');
    await user.type(within(second).getByRole('textbox', { name: 'Highest score' }), '5');
    await user.click(within(second).getByRole('button', { name: /Suggestion/ }));
    await user.click(await screen.findByRole('option', { name: 'Promotion' }));
    await user.click(screen.getByRole('button', { name: 'Save bands' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ method: 'PUT', body: { rules: [{ minScore: 4, maxScore: 4.5, suggestion: 'increment' }, { minScore: 4.6, maxScore: 5, suggestion: 'promotion' }] } });
    expect(await screen.findByText('The bands were saved.')).toBeTruthy();
  });

  it('shows the server\'s refusal of the bands', async () => {
    at([...OUT, 'hrm.review_cycles.manage'], (m, u) => (m === 'PUT' && u.endsWith('/outcome-rules') ? problem('errors.hrm.performance.outcome_rules_invalid', 400) : undefined));
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Save bands' }));
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect((await screen.findAllByRole('alert')).some((a) => /band|score/i.test(a.textContent ?? ''))).toBe(true);
  });

  it('offers no editor to someone who may only read, and denies a person without the outcomes permission', async () => {
    at(OUT);
    await screen.findByRole('table', { name: 'Outcome suggestions' });
    expect(screen.queryByRole('button', { name: 'Save bands' })).toBeNull();
    cleanup();
    at(['hrm.review_participants.read']);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Outcomes' })).toBeNull();
  });

  it('shows the empty and error states', async () => {
    at(OUT, (_m, u) => (u === `${BASE}/cycles/cy1/outcomes` ? json(outcomes({ items: [], rulesSet: false, bands: [] })) : undefined));
    expect(await screen.findByText('No outcomes')).toBeTruthy();
    expect(screen.getByText(/No outcome bands are set/)).toBeTruthy();
    cleanup();
    at(OUT, (_m, u) => (u === `${BASE}/cycles/cy1/outcomes` ? problem('errors.generic', 500) : undefined));
    expect(await screen.findByText('The outcomes could not be loaded.')).toBeTruthy();
  });
});

describe('GHR-02 texts and layout', () => {
  it('has the same keys in English and Urdu, with no empty text', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => v.length > 0)).toBe(true);
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    stub((_m, u) => (u === `${BASE}/my-reviews` ? json({ items: [inboxItem()] }) : undefined));
    open('/performance/reviews', RESPOND, 'ur');
    expect(await screen.findByRole('table', { name: ur['rev.inbox.title'] })).toBeTruthy();
  });

  it('uses only logical CSS properties', () => {
    expect(css).not.toMatch(/(^|[\s;{])(left|right|margin-left|margin-right|padding-left|padding-right|border-left|border-right|text-align:\s*(left|right))\b/m);
  });
});
