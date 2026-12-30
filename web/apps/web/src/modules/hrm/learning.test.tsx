// The catalogue, the enrolment dialog and My learning (slice S1.50a; FR-HRM-LND-01 to LND-03, GHR-09, FR-XM-32): the key flow of each and every state (loading, empty, error, denied), in English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import CatalogueScreen from './learning-catalogue';
import MyLearningScreen from './learning-my';
import { hrmScreens } from '../hrm';
import SEAT from '../../../../../../tests/WebAnswers/my-learning-feedback.json';
import type { MyEnrolment } from '../../api/learning';
import { check, course, json, mine, myEnrolment, posts, problem, record, serve, session, shell, show } from './learning-test-kit';

const READ = ['hrm.courses.read', 'hrm.course_sessions.read'];
const ENROL = [...READ, 'hrm.session_enrollments.request'];
const MY = ['hrm.learning_records.read'];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const never = () => new Promise<Response>(() => undefined) as unknown as Response;

describe('FR-HRM-LND-01 the declared screens', () => {
  it('declares the learning screens under the learning licence feature, each with its permission', () => {
    const learning = hrmScreens.filter((s) => s.path.startsWith('/learning'));
    expect(learning.map((s) => s.id)).toEqual(['learning-catalogue', 'learning-my', 'learning-team', 'learning-sessions', 'learning-compliance', 'learning-enrolment', 'learning-courses']);
    expect(new Set(learning.map((s) => s.feature))).toEqual(new Set(['hrm.learning']));
    expect(learning.every((s) => s.permission && s.component)).toBe(true);
  });
});

describe('FR-HRM-LND-01 the catalogue', () => {
  const screenAt = () => <CatalogueScreen />;

  it('shows a loading state first', () => {
    serve(never);
    show(screenAt(), shell(READ));
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
  });

  it('lists each course with its facts, prerequisites, competencies and upcoming session with seats left', async () => {
    serve((_m, url) => (url.startsWith('/api/hrm/learning/catalogue') ? json({ items: [course({ url: 'https://example.org/learn' })] }) : json({})));
    show(screenAt(), shell(READ));
    expect(await screen.findByRole('heading', { name: /Workplace safety/ })).toBeTruthy();
    expect(screen.getByText('Safety Institute')).toBeTruthy();
    expect(screen.getByText('Classroom')).toBeTruthy();
    expect(screen.getByText('INTRO-0')).toBeTruthy();
    expect(screen.getByText('SAFETY')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Open the course link' }).getAttribute('href')).toBe('https://example.org/learn');
    const table = screen.getByRole('table', { name: /Sessions of Workplace safety/ });
    expect(within(table).getByText('6 seats left')).toBeTruthy();
    expect(within(table).getByText('Room 1')).toBeTruthy();
    expect(within(table).getByText('Ayesha Khan')).toBeTruthy();
    expect(screen.getByRole('region', { name: /Sessions of Workplace safety/ })).toBeTruthy();
  });

  it('says "full - waitlist" with the number waiting, and offers no Enrol button without the permission', async () => {
    serve(() => json({ items: [course({ sessions: [session({ seatsLeft: 0, waitlisted: 2 })] })] }));
    show(screenAt(), shell(READ));
    expect(await screen.findByText(/Full - waitlist/)).toBeTruthy();
    expect(screen.getByText(/2 waiting/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Enrol/ })).toBeNull();
  });

  it('does not offer a seat in a session that is not open', async () => {
    serve(() => json({ items: [course({ sessions: [session({ status: 'planned' })] })] }));
    show(screenAt(), shell(ENROL));
    await screen.findByRole('heading', { name: /Workplace safety/ });
    expect(screen.queryByRole('button', { name: /Enrol/ })).toBeNull();
  });

  it('searches by code or name', async () => {
    const urls: string[] = [];
    serve((_m, url) => { urls.push(url); return json({ items: [] }); });
    show(screenAt(), shell(READ));
    const user = userEvent.setup();
    expect(await screen.findByText('No courses found')).toBeTruthy();
    await user.type(screen.getByRole('searchbox', { name: 'Search courses' }), 'safe');
    await waitFor(() => expect(urls.some((u) => u.includes('search=safe'))).toBe(true));
    expect(await screen.findByText(/No course matches your search/)).toBeTruthy();
  });

  it('shows the empty, error and denied states', async () => {
    serve(() => json({ items: [] }));
    show(screenAt(), shell(READ));
    expect(await screen.findByText('HR has not published any course yet.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.generic', 500));
    show(screenAt(), shell(READ));
    expect(await screen.findByText('The catalogue could not be loaded.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
    cleanup();
    serve(() => json({}));
    show(screenAt(), shell([]));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('shows the server as denied when it answers 403', async () => {
    serve(() => problem('errors.iam.forbidden', 403));
    show(screenAt(), shell(READ));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads right to left in Urdu with the Urdu texts', async () => {
    serve(() => json({ items: [course()] }));
    show(screenAt(), shell(ENROL), '/', 'ur');
    expect(await screen.findByRole('heading', { name: /کام کی جگہ کی حفاظت/ })).toBeTruthy();
    expect(screen.getByRole('searchbox', { name: 'کورس تلاش کریں' })).toBeTruthy();
    expect(screen.getByText('6 نشستیں باقی')).toBeTruthy();
  });
});

describe('FR-HRM-LND-02 asking for a seat', () => {
  function catalogueWith(checkAnswer: object, enrolAnswer?: () => Response) {
    serve((method, url) => {
      if (url.startsWith('/api/hrm/learning/catalogue')) return json({ items: [course()] });
      if (url.includes('/enrolment-check')) return json(checkAnswer);
      if (method === 'POST' && url === '/api/hrm/learning/enrolments') return enrolAnswer ? enrolAnswer() : json({ id: 'n9', sessionId: 's1', employmentId: 'e1', status: 'nominated', instanceId: 'w1', overBudget: false, onBehalf: false }, 202);
      return json({});
    });
    show(<CatalogueScreen />, shell(ENROL));
  }
  const openDialog = async () => {
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Enrol in Workplace safety/ }));
    return { user, dialog: await screen.findByRole('dialog') };
  };

  it('shows the check (cost, budget) and sends the request; the confirmation says it waits for approval and points to My learning', async () => {
    catalogueWith(check());
    const { user, dialog } = await openDialog();
    expect(await within(dialog).findByText(/The request goes to your approver/)).toBeTruthy();
    expect(within(dialog).getByText(/15,000/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Ask for a seat' }));
    expect(await within(dialog).findByText('Request sent')).toBeTruthy();
    expect(within(dialog).getByText(/waiting for approval/)).toBeTruthy();
    expect(within(dialog).getByRole('link', { name: 'Follow it under My learning' }).getAttribute('href')).toBe('/learning/my');
    const call = posts()[0] as { url: string; body: Record<string, unknown> };
    expect(call.url).toBe('/api/hrm/learning/enrolments');
    expect(call.body).toEqual({ sessionId: 's1' });
  });

  it('lists the missing prerequisites and the server reason, and does not let the request go', async () => {
    catalogueWith(check({ allowed: false, reasons: ['errors.hrm.learning.prerequisites_missing'], missingPrerequisites: ['INTRO-0'] }));
    const { dialog } = await openDialog();
    expect(await within(dialog).findByText('A seat cannot be requested')).toBeTruthy();
    expect(within(dialog).getByText('The prerequisite courses are not yet completed.')).toBeTruthy();
    expect(within(dialog).getByText('INTRO-0')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Ask for a seat' }).hasAttribute('disabled')).toBe(true);
    expect(posts()).toHaveLength(0);
  });

  it('warns about the over-budget case ("needs HR approval") and about the waitlist', async () => {
    catalogueWith(check({ overBudget: true, willWaitlist: true, seatsLeft: 0 }));
    const { dialog } = await openDialog();
    expect(await within(dialog).findByText('Over the training budget')).toBeTruthy();
    expect(within(dialog).getByText(/needs HR approval/)).toBeTruthy();
    expect(within(dialog).getByText(/You will be put on the waitlist/)).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Ask for a seat' }).hasAttribute('disabled')).toBe(false);
  });

  it('nominates another person when the page is opened with ?employmentId= (the manager link): the check and the request name that person', async () => {
    serve((method, url) => {
      if (url.startsWith('/api/hrm/learning/catalogue')) return json({ items: [course()] });
      if (url.includes('/enrolment-check')) return json(check({ employmentId: 'e7', employeeNo: 'E-7' }));
      if (method === 'POST') return json({ id: 'n9', sessionId: 's1', employmentId: 'e7', status: 'nominated', instanceId: 'w1', overBudget: false, onBehalf: true }, 202);
      return json({});
    });
    show(<CatalogueScreen />, shell(ENROL), '/learning/catalogue?employmentId=e7');
    const user = userEvent.setup();
    expect(await screen.findByText('You are choosing a course for someone else')).toBeTruthy();
    await user.click(await screen.findByRole('button', { name: /Enrol in Workplace safety/ }));
    const dialog = await screen.findByRole('dialog', { name: 'Nominate E-7' });
    await user.click(await within(dialog).findByRole('button', { name: 'Nominate' }));
    expect(await within(dialog).findByText(/The nomination is waiting for approval/)).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/learning/enrolments', body: { sessionId: 's1', employmentId: 'e7' } });
  });

  it('shows the words for a refusal of the request', async () => {
    catalogueWith(check(), () => problem('errors.hrm.learning.already_enrolled', 409));
    const { user, dialog } = await openDialog();
    await user.click(await within(dialog).findByRole('button', { name: 'Ask for a seat' }));
    expect(await within(dialog).findByText('This person is already enrolled, waiting or asked for.')).toBeTruthy();
  });

  it('shows an error when the check cannot be done', async () => {
    serve((_method, url) => (url.startsWith('/api/hrm/learning/catalogue') ? json({ items: [course()] }) : problem('errors.hrm.learning.not_open', 409)));
    show(<CatalogueScreen />, shell(ENROL));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /Enrol in Workplace safety/ }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText('The enrolment check could not be done.')).toBeTruthy();
    expect(within(dialog).getByText('The session is not open for enrolment.')).toBeTruthy();
  });
});

describe('FR-HRM-LND-02 My learning', () => {
  const at = (data: unknown, permissions = MY, path = '/learning/my', extra?: (m: string, u: string) => Response | undefined) => {
    serve((method, url) => extra?.(method, url) ?? (url.startsWith('/api/hrm/learning/my') ? json(data) : url.startsWith('/api/doc/attachments') ? json([{ id: 'f1', fileName: 'safety.pdf' }]) : json({})));
    show(<Routes><Route path="/learning/my" element={<MyLearningScreen />} /></Routes>, shell(permissions), path);
  };

  it('shows loading, then the enrolments with their status words and the records', async () => {
    serve(never);
    show(<MyLearningScreen />, shell(MY));
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
    cleanup();
    at(mine({ enrolments: [myEnrolment(), myEnrolment({ id: 'n2', status: 'waitlisted', canWithdraw: true }), myEnrolment({ id: 'n3', status: 'nominated', canWithdraw: false, overBudget: true })] }));
    expect(await screen.findByRole('table', { name: 'Enrolments' })).toBeTruthy();
    expect(screen.getByText('Enrolled')).toBeTruthy();
    expect(screen.getByText('Waitlisted')).toBeTruthy();
    expect(screen.getByText(/All seats are taken\. You are on the waitlist/)).toBeTruthy();
    expect(screen.getByText('Waiting for approval')).toBeTruthy();
    expect(screen.getByText(/Over the training budget: HR approval is needed/)).toBeTruthy();
    expect(screen.getByRole('link', { name: 'See in approvals' }).getAttribute('href')).toBe('/approvals');
    expect(screen.getByRole('region', { name: 'Enrolments' })).toBeTruthy();
    const records = screen.getByRole('table', { name: 'Learning records' });
    expect(within(records).getByText('Workplace safety')).toBeTruthy();
    expect(within(records).getByText('Passed')).toBeTruthy();
    expect(within(records).getByText(/attended 90%/)).toBeTruthy();
    expect(await within(records).findByRole('button', { name: 'safety.pdf' })).toBeTruthy();
  });

  it('withdraws an enrolment that may be withdrawn', async () => {
    at(mine(), MY, '/learning/my', (m, u) => (m === 'POST' && u === '/api/hrm/learning/enrolments/n1/withdraw' ? json({}) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Withdraw' }));
    await waitFor(() => expect(posts().map((p) => p.url)).toContain('/api/hrm/learning/enrolments/n1/withdraw'));
    expect(await screen.findByText('The enrolment was withdrawn.')).toBeTruthy();
  });

  it('shows the refusal of a withdrawal in words', async () => {
    at(mine(), MY, '/learning/my', (m) => (m === 'POST' ? problem('errors.hrm.learning.not_withdrawable', 409) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Withdraw' }));
    expect(await screen.findByText('This enrolment can no longer be withdrawn.')).toBeTruthy();
  });

  it('shows a record a correction replaced struck through and marked corrected, and the correction marked as such', async () => {
    at(mine({ records: [record({ id: 'r1', replaced: true, title: 'Old title' }), record({ id: 'r2', title: 'New title', correctsRecordId: 'r1' })] }));
    const row = (await screen.findByText('Old title')).closest('tr') as HTMLElement;
    expect(row.classList.contains('erp-lrn-replaced')).toBe(true);
    expect(within(row).getByText('(corrected)')).toBeTruthy();
    const next = screen.getByText('New title').closest('tr') as HTMLElement;
    expect(next.classList.contains('erp-lrn-replaced')).toBe(false);
    expect(within(next).getByText('(correction)')).toBeTruthy();
  });

  it('G34 FR-HRM-LND-03 (B164) says who reads the feedback, asks for a rating, sends it and shows what was said', async () => {
    const seat = { ...SEAT, feedback: null };
    let given: unknown = null;
    at(mine({ enrolments: [seat as unknown as MyEnrolment] }), MY, '/learning/my', (m, u) => {
      if (m === 'POST' && u === `/api/hrm/learning/enrolments/${SEAT.id}/feedback`) { given = SEAT.feedback; return json({ id: SEAT.id, feedback: given }); }
      return u.startsWith('/api/hrm/learning/my') && given ? json(mine({ enrolments: [SEAT as unknown as MyEnrolment] })) : undefined;
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Give feedback: Course' }));
    const dialog = await screen.findByRole('dialog', { name: 'What did you think of Course?' });
    expect(within(dialog).getByText(/HR reads this with your name/)).toBeTruthy();
    const send = within(dialog).getByRole('button', { name: 'Send feedback' }) as HTMLButtonElement;
    expect(send.disabled).toBe(true);
    await user.click(within(dialog).getByRole('button', { name: /Rating/ }));
    await user.click(await screen.findByRole('option', { name: '5' }));
    await user.type(within(dialog).getByRole('textbox', { name: /In your words/ }), ' Useful ');
    await user.click(send);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(posts()[0]).toMatchObject({ body: { rating: 5, comment: 'Useful' } });
    expect(await screen.findByText(SEAT.feedback.comment)).toBeTruthy();
    expect(screen.getByText(/5 of 5/)).toBeTruthy();
  });

  it('G34 FR-HRM-LND-03 (B164) keeps the text when the server refuses, and offers nothing before the session is over', async () => {
    at(mine({ enrolments: [{ ...SEAT, feedback: null } as unknown as MyEnrolment] }), MY, '/learning/my', (m, u) => (m === 'POST' && u.endsWith('/feedback') ? problem('errors.hrm.learning.feedback_not_open', 409) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Give feedback: Course' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: /Rating/ }));
    await user.click(await screen.findByRole('option', { name: '2' }));
    await user.type(within(dialog).getByRole('textbox', { name: /In your words/ }), 'Too long');
    await user.click(within(dialog).getByRole('button', { name: 'Send feedback' }));
    expect(await within(dialog).findByText(/session is over/)).toBeTruthy();
    expect((within(dialog).getByRole('textbox', { name: /In your words/ }) as HTMLTextAreaElement).value).toBe('Too long');
    cleanup();
    at(mine());
    await screen.findByText('SAFE-1');
    expect(screen.queryByRole('button', { name: /Give feedback/ })).toBeNull();
  });

  it('shows the empty states', async () => {
    at(mine({ enrolments: [], records: [] }));
    expect(await screen.findByText('No enrolments')).toBeTruthy();
    expect(screen.getByText('No learning records')).toBeTruthy();
  });

  it('shows the error with a retry, no employment, and denied', async () => {
    serve(() => problem('errors.generic', 500));
    show(<MyLearningScreen />, shell(MY));
    expect(await screen.findByText('The learning record could not be loaded.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.hrm.learning.not_found', 404));
    show(<MyLearningScreen />, shell(MY));
    expect(await screen.findByText('No employment found')).toBeTruthy();
    cleanup();
    serve(() => json({}));
    show(<MyLearningScreen />, shell([]));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('reads another person with ?employmentId= and links back to the team view', async () => {
    const urls: string[] = [];
    at(mine({ employmentId: 'e7', employeeNo: 'E-7', name: 'Hina Team' }), MY, '/learning/my?employmentId=e7', (_m, u) => { urls.push(u); return undefined; });
    expect(await screen.findByRole('heading', { name: 'Learning of E-7 Hina Team' })).toBeTruthy();
    expect(urls.some((u) => u.includes('/api/hrm/learning/my?employmentId=e7'))).toBe(true);
    expect(screen.getByRole('link', { name: 'Back to the team view' }).getAttribute('href')).toBe('/learning/team');
  });

  it('offers no add or correct buttons unless the server says canRecord', async () => {
    at(mine({ canRecord: false }));
    await screen.findByRole('table', { name: 'Learning records' });
    expect(screen.queryByRole('button', { name: 'Add external learning' })).toBeNull();
    expect(screen.queryByRole('button', { name: /Correct the record/ })).toBeNull();
  });

  it('adds external learning: checks first, then sends the person, the outcome and the uploaded certificate', async () => {
    at(mine({ canRecord: true, employmentId: 'e7' }), [...MY, 'hrm.courses.read'], '/learning/my?employmentId=e7', (m, u) => {
      if (u.startsWith('/api/hrm/courses')) return json({ items: [] });
      if (m === 'POST' && u === '/api/doc/attachments') return json({ id: 'f9', fileName: 'cert.pdf' });
      if (m === 'POST' && u === '/api/hrm/learning/records') return json({ id: 'r9' }, 201);
      return undefined;
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add external learning' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Add record' }));
    expect(await within(dialog).findByText('Enter a title.')).toBeTruthy();
    expect(posts().filter((p) => p.url === '/api/hrm/learning/records')).toHaveLength(0);
    await user.type(within(dialog).getByRole('textbox', { name: /Title/ }), 'First aid course');
    const group = within(dialog).getByRole('group', { name: /Completed on/ });
    const [month, day, year] = within(group).getAllByRole('spinbutton') as HTMLElement[];
    await user.type(month!, '11'); await user.type(day!, '05'); await user.type(year!, '2026');
    await user.click(within(dialog).getByRole('button', { name: /Outcome/ }));
    await user.click(await screen.findByRole('option', { name: 'Passed' }));
    await user.type(within(dialog).getByRole('textbox', { name: /Hours/ }), '6');
    await user.upload(within(dialog).getByTestId('certificate-input'), new File(['x'], 'cert.pdf', { type: 'application/pdf' }));
    expect(await within(dialog).findByText('cert.pdf')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Add record' }));
    await waitFor(() => expect(posts().some((p) => p.url === '/api/hrm/learning/records')).toBe(true));
    const call = posts().find((p) => p.url === '/api/hrm/learning/records') as { body: Record<string, unknown>; text?: string };
    expect(call.body).toEqual({ employmentId: 'e7', title: 'First aid course', completedOn: '2026-11-05', outcome: 'passed', hours: 6, certificateFileId: 'f9' });
    expect(call.text).toContain('"hours":6');
  });

  it('corrects a record with the whole corrected record', async () => {
    at(mine({ canRecord: true }), MY, '/learning/my', (m, u) => (m === 'POST' && u === '/api/hrm/learning/records/r1/correct' ? json({ id: 'r2' }, 201) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Correct the record Workplace safety' }));
    const dialog = await screen.findByRole('dialog');
    const title = within(dialog).getByRole('textbox', { name: /Title/ });
    expect(title.getAttribute('value')).toBe('Workplace safety');
    expect(within(dialog).getByRole('textbox', { name: /Attendance/ }).getAttribute('value')).toBe('90');
    await user.clear(within(dialog).getByRole('textbox', { name: /Score/ }));
    await user.type(within(dialog).getByRole('textbox', { name: /Score/ }), '92.5');
    await user.click(within(dialog).getByRole('button', { name: 'Save correction' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    const call = posts()[0] as { body: Record<string, unknown>; text?: string };
    expect(call.body).toMatchObject({ title: 'Workplace safety', completedOn: '2026-02-10', outcome: 'passed', hours: 8, score: 92.5, attendancePct: 0.9, certificateFileId: 'f1', expiresOn: '2028-02-10' });
    expect(call.text).toContain('"score":92.5');
  });

  it('shows why a correction was refused', async () => {
    at(mine({ canRecord: true }), MY, '/learning/my', (m) => (m === 'POST' ? problem('errors.hrm.learning.already_corrected', 409) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Correct the record Workplace safety' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Save correction' }));
    expect(await within(dialog).findByText('This record was corrected already. Correct the latest one.')).toBeTruthy();
  });
});
