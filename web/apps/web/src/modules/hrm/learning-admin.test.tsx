// Sessions, the roster with its results form, the manager's team view and the courses (slice S1.50a; FR-HRM-LND-01 to LND-03, FR-XM-32): the key flow of each and every state.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router';
import CoursesScreen from './learning-courses';
import SessionsScreen from './learning-sessions';
import TeamScreen from './learning-team';
import ROSTER from '../../../../../../tests/WebAnswers/session-roster-feedback.json';
import type { SessionView } from '../../api/learning';
import { check, COMPANY, course, courseRow, json, posts, problem, sent, serve, session, sessionView, shell, show } from './learning-test-kit';

const READ = ['hrm.course_sessions.read', 'hrm.courses.read'];
const MANAGE = [...READ, 'hrm.course_sessions.manage'];
const never = () => new Promise<Response>(() => undefined) as unknown as Response;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const sessionsAt = (path: string, permissions: string[], handler: (method: string, url: string) => Response | undefined) => {
  serve((method, url) => handler(method, url) ?? json({}));
  show(<Routes><Route path="/learning/sessions/*" element={<SessionsScreen />} /></Routes>, shell(permissions), path);
};
const row = (extra: object = {}) => ({ session: session(), courseCode: 'SAFE-1', courseName: { en: 'Workplace safety', ur: 'حفاظت' }, ...extra });

/** Somebody of the team without a seat or a record, as the employee list answers. */
const FOUND = { id: 'e7', companyId: COMPANY, personId: 'p7', employeeNo: 'E-7', employeeType: 'permanent', joiningDate: '2024-01-01', separationDate: null, status: 'active', isPrimary: true, rowVersion: 1, asOf: '2026-12-01', person: { firstName: 'Nadia', lastName: 'New' } };

describe('FR-HRM-LND-02 the sessions list', () => {
  it('shows loading, then each session with seats taken, left and waitlisted, and its status', async () => {
    serve(never);
    show(<Routes><Route path="/learning/sessions/*" element={<SessionsScreen />} /></Routes>, shell(READ), '/learning/sessions');
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
    cleanup();
    sessionsAt('/learning/sessions', MANAGE, (_m, u) => (u.startsWith('/api/hrm/learning/sessions') ? json({ canManage: true, items: [row({ session: session({ waitlisted: 2, seatsLeft: 0, seatsTaken: 10 }) })] }) : undefined));
    const table = await screen.findByRole('table', { name: 'Training sessions' });
    expect(within(table).getByRole('link', { name: /SAFE-1 Workplace safety/ }).getAttribute('href')).toBe('/learning/sessions/s1');
    expect(within(table).getByText('Open for enrolment')).toBeTruthy();
    expect(within(table).getAllByText('10').length).toBeGreaterThan(0);
    expect(screen.getByRole('region', { name: 'Training sessions' })).toBeTruthy();
    expect(screen.getByRole('button', { name: 'New session' })).toBeTruthy();
  });

  it('filters by status', async () => {
    const urls: string[] = [];
    sessionsAt('/learning/sessions', MANAGE, (_m, u) => { urls.push(u); return json({ canManage: true, items: [] }); });
    const user = userEvent.setup();
    expect(await screen.findByText('No sessions')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: /Show sessions/ }));
    await user.click(await screen.findByRole('option', { name: 'Planned' }));
    await waitFor(() => expect(urls.some((u) => u.includes('status=planned'))).toBe(true));
  });

  it('opens a planned session with its row version', async () => {
    sessionsAt('/learning/sessions', MANAGE, (m, u) => {
      if (m === 'POST' && u.endsWith('/open')) return json(session());
      return u.startsWith('/api/hrm/learning/sessions') ? json({ canManage: true, items: [row({ session: session({ status: 'planned', rowVersion: 7 }) })] }) : undefined;
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /^Open Workplace safety/ }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0] as { url: string; body: unknown }).url).toBe('/api/hrm/learning/sessions/s1/open');
    expect((posts()[0] as { body: unknown }).body).toEqual({ rowVersion: 7 });
  });

  it('asks for a reason before it cancels and warns that everyone is told', async () => {
    sessionsAt('/learning/sessions', MANAGE, (m, u) => {
      if (m === 'POST' && u.endsWith('/cancel')) return json({ session: session({ status: 'cancelled' }), notified: 5 });
      return u.startsWith('/api/hrm/learning/sessions') ? json({ canManage: true, items: [row()] }) : undefined;
    });
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /^Cancel session Workplace safety/ }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText(/will be told that it is cancelled/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Cancel the session' }));
    expect(await within(dialog).findByText('Give a reason.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Trainer unavailable');
    await user.click(within(dialog).getByRole('button', { name: 'Cancel the session' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0] as { body: unknown }).body).toEqual({ reason: 'Trainer unavailable', rowVersion: 3 });
    expect(await screen.findByText(/5 people were told/)).toBeTruthy();
  });

  it('offers no actions without the manage permission', async () => {
    sessionsAt('/learning/sessions', READ, (_m, u) => (u.startsWith('/api/hrm/learning/sessions') ? json({ canManage: false, items: [row()] }) : undefined));
    await screen.findByRole('table', { name: 'Training sessions' });
    expect(screen.queryByRole('button', { name: 'New session' })).toBeNull();
    expect(screen.queryByRole('button', { name: /^Cancel / })).toBeNull();
  });

  it('shows the error, empty and denied states', async () => {
    sessionsAt('/learning/sessions', READ, () => problem('errors.generic', 500));
    expect(await screen.findByText('The sessions could not be loaded.')).toBeTruthy();
    cleanup();
    sessionsAt('/learning/sessions', [], () => json({}));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-LND-02 the session form', () => {
  const rig = (extra?: (m: string, u: string) => Response | undefined) => sessionsAt('/learning/sessions/new', MANAGE, (m, u) => {
    const own = extra?.(m, u);
    if (own) return own;
    if (u.startsWith('/api/hrm/courses')) return json({ items: [courseRow(), courseRow({ id: 'co2', code: 'OLD', isActive: false })] });
    return undefined;
  });

  it('checks the fields first, then sends the instants in the company zone and goes to the roster', async () => {
    rig((m, u) => (m === 'POST' && u === '/api/hrm/learning/sessions' ? json(session({ id: 's9' }), 201) : (u.startsWith('/api/hrm/learning/sessions/s9') ? json(sessionView()) : undefined)));
    const user = userEvent.setup();
    await screen.findByRole('heading', { name: 'New session' });
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Choose a course.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.click(screen.getByRole('button', { name: /Course/ }));
    expect(screen.queryByRole('option', { name: /OLD/ })).toBeNull();
    await user.click(await screen.findByRole('option', { name: /SAFE-1/ }));
    await user.type(screen.getByRole('textbox', { name: /Seats \(capacity\)/ }), '12');
    await user.type(screen.getByRole('textbox', { name: 'Venue' }), 'Room 2');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    const call = posts()[0] as { url: string; body: Record<string, unknown> };
    expect(call.url).toBe('/api/hrm/learning/sessions');
    expect(call.body).toMatchObject({ courseId: 'co1', venue: 'Room 2', trainer: '', capacity: 12 });
    expect(call.body.startAt).toMatch(/T04:00:00Z$/);
    expect(call.body.endAt).toMatch(/T12:00:00Z$/);
    expect(await screen.findByText('The session was scheduled.')).toBeTruthy();
  });

  it('refuses an end before the start without asking the server', async () => {
    rig();
    const user = userEvent.setup();
    await screen.findByRole('heading', { name: 'New session' });
    await user.click(screen.getByRole('button', { name: /Course/ }));
    await user.click(await screen.findByRole('option', { name: /SAFE-1/ }));
    const end = screen.getByRole('textbox', { name: /End time/ });
    await user.clear(end);
    await user.type(end, '06:00');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findAllByText('The end must be after the start.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });

  it('shows the words of a refusal', async () => {
    rig((m) => (m === 'POST' ? problem('errors.hrm.learning.capacity_below_seats', 409) : undefined));
    const user = userEvent.setup();
    await screen.findByRole('heading', { name: 'New session' });
    await user.click(screen.getByRole('button', { name: /Course/ }));
    await user.click(await screen.findByRole('option', { name: /SAFE-1/ }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('The seats cannot be fewer than the seats already taken.')).toBeTruthy();
  });

  it('opens an existing session for change with its times in the company zone and sends the row version', async () => {
    sessionsAt('/learning/sessions/s1/edit', MANAGE, (m, u) => {
      if (m === 'PUT') return json(session());
      if (u === '/api/hrm/learning/sessions/s1') return json(sessionView());
      if (u.startsWith('/api/hrm/courses')) return json({ items: [courseRow()] });
      return undefined;
    });
    const user = userEvent.setup();
    expect(await screen.findByRole('heading', { name: 'Change session' })).toBeTruthy();
    await waitFor(() => expect((screen.getByRole('textbox', { name: /Start time/ }) as HTMLInputElement).value).toBe('09:30'));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0] as { url: string }).url).toBe('/api/hrm/learning/sessions/s1');
    expect((posts()[0] as { body: Record<string, unknown> }).body).toMatchObject({ rowVersion: 3, courseId: 'co1', startAt: '2099-03-02T04:30:00Z', capacity: 10 });
  });

  it('is denied without the manage permission', async () => {
    sessionsAt('/learning/sessions/new', READ, () => json({}));
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-LND-03 the roster and the results form', () => {
  const pastView = (extra: object = {}) => sessionView({ session: session({ startAt: '2020-03-02T04:30:00Z', endAt: '2020-03-02T12:30:00Z' }), ...extra });
  const rosterAt = (view: unknown, permissions = MANAGE, extra?: (m: string, u: string) => Response | undefined) => sessionsAt('/learning/sessions/s1', permissions, (m, u) => {
    const own = extra?.(m, u);
    if (own) return own;
    if (u === '/api/hrm/learning/sessions/s1') return json(view);
    if (u.startsWith('/api/doc/attachments')) return json([]);
    return undefined;
  });

  it('shows the session facts and the roster with waitlist place, nominated and over-budget markers', async () => {
    rosterAt(sessionView());
    const table = await screen.findByRole('table', { name: 'Roster' });
    const waiting = within(table).getByText('Zain Waiting').closest('tr') as HTMLElement;
    expect(within(waiting).getByText('Waitlisted')).toBeTruthy();
    expect(within(waiting).getByText('Number 1')).toBeTruthy();
    expect(within(waiting).getByText('Nominated')).toBeTruthy();
    expect(within(waiting).getByText('Over budget')).toBeTruthy();
    expect(screen.getByText('Ayesha Khan')).toBeTruthy();
    expect(screen.getByText(/4 of 10 taken/)).toBeTruthy();
    expect(screen.queryByRole('group', { name: /Result of/ })).toBeNull();
    expect(screen.getByText('Results can be recorded once the session has begun.')).toBeTruthy();
  });

  it('G34 FR-HRM-LND-03 (B164) shows who runs the courses what a participant said, and a reader no such column', async () => {
    rosterAt(ROSTER as unknown as SessionView);
    const table = await screen.findByRole('table', { name: 'Roster' });
    expect(within(table).getByRole('columnheader', { name: 'Feedback' })).toBeTruthy();
    expect(within(table).getByText(ROSTER.roster[0]!.feedback!.comment)).toBeTruthy();
    cleanup();
    rosterAt(sessionView({ canManage: false }));
    expect(within(await screen.findByRole('table', { name: 'Roster' })).queryByRole('columnheader', { name: 'Feedback' })).toBeNull();
  });

  it('records a result for every person who holds a seat, in one request, once the session has begun', async () => {
    rosterAt(pastView(), MANAGE, (m, u) => (m === 'POST' && u.endsWith('/results') ? json({}) : undefined));
    const user = userEvent.setup();
    const first = await screen.findByRole('group', { name: 'Result of E-1 Mona Me' });
    expect(screen.queryByRole('group', { name: /Zain/ })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save results' }));
    expect((await screen.findAllByText('Choose an outcome.')).length).toBe(2);
    expect(posts()).toHaveLength(0);
    await user.click(within(first).getByRole('button', { name: /Outcome/ }));
    await user.click(await screen.findByRole('option', { name: 'Passed' }));
    await user.type(within(first).getByRole('textbox', { name: /Attendance/ }), '95');
    await user.type(within(first).getByRole('textbox', { name: /Score/ }), '88.5');
    const second = screen.getByRole('group', { name: 'Result of E-2 Sana Colleague' });
    await user.click(within(second).getByRole('button', { name: /Outcome/ }));
    await user.click(await screen.findByRole('option', { name: 'Did not come' }));
    await user.click(screen.getByRole('button', { name: 'Save results' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    const call = posts()[0] as { url: string; body: { results: unknown[]; rowVersion: number }; text?: string };
    expect(call.url).toBe('/api/hrm/learning/sessions/s1/results');
    expect(call.body.results).toEqual([{ enrolmentId: 'n1', outcome: 'passed', attendancePct: 0.95, score: 88.5 }, { enrolmentId: 'n2', outcome: 'no_show' }]);
    expect(call.body.rowVersion).toBe(3);
    expect(call.text).toContain('"attendancePct":0.95');
    expect(await screen.findByText('The results were saved.')).toBeTruthy();
  });

  it('shows the server words when not everyone was named', async () => {
    rosterAt(pastView(), MANAGE, (m, u) => (m === 'POST' && u.endsWith('/results') ? problem('errors.hrm.learning.participants_missing', 409) : undefined));
    const user = userEvent.setup();
    for (const person of ['Result of E-1 Mona Me', 'Result of E-2 Sana Colleague']) {
      await user.click(within(await screen.findByRole('group', { name: person })).getByRole('button', { name: /Outcome/ }));
      await user.click(await screen.findByRole('option', { name: 'Attended' }));
    }
    await user.click(screen.getByRole('button', { name: 'Save results' }));
    expect(await screen.findByText('Every enrolled person needs a result.')).toBeTruthy();
  });

  it('shows no results form to a reader who cannot manage', async () => {
    rosterAt(pastView({ canManage: false }), READ);
    await screen.findByRole('table', { name: 'Roster' });
    expect(screen.queryByRole('button', { name: 'Save results' })).toBeNull();
    expect(screen.queryByRole('button', { name: /^Edit / })).toBeNull();
  });

  it('shows missing, error and empty states', async () => {
    rosterAt(null, MANAGE, () => problem('errors.hrm.learning.session_unknown', 404));
    expect(await screen.findByText('This session was not found')).toBeTruthy();
    cleanup();
    rosterAt(null, MANAGE, () => problem('errors.generic', 500));
    expect(await screen.findByText('The sessions could not be loaded.')).toBeTruthy();
    cleanup();
    rosterAt(sessionView({ roster: [] }));
    expect(await screen.findByText('Nobody enrolled yet')).toBeTruthy();
  });
});

describe('FR-HRM-LND-02 the manager team view', () => {
  const TEAM = ['hrm.session_enrollments.read', 'hrm.session_enrollments.request', 'hrm.course_sessions.read'];
  const teamAnswer = {
    enrolments: [
      { id: 'n1', employmentId: 'e1', employeeNo: 'E-1', name: 'Mona Me', status: 'nominated', overBudget: true, sessionId: 's1', courseCode: 'SAFE-1', courseName: { en: 'Workplace safety' }, startAt: '2099-03-02T04:30:00Z', instanceId: 'w1' },
      { id: 'n2', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', status: 'waitlisted', overBudget: false, sessionId: 's1', courseCode: 'SAFE-1', courseName: { en: 'Workplace safety' }, startAt: '2099-03-02T04:30:00Z', instanceId: null },
    ],
    recentRecords: [{ id: 'r1', employmentId: 'e2', employeeNo: 'E-2', name: 'Sana Colleague', title: 'First aid', completedOn: '2026-10-01', outcome: 'passed', expiresOn: '2028-10-01' }],
  };
  const at = (permissions = TEAM, extra?: (m: string, u: string) => Response | undefined) => {
    serve((m, u) => {
      const own = extra?.(m, u);
      if (own) return own;
      if (u.startsWith('/api/hrm/learning/team')) return json(teamAnswer);
      if (u.startsWith('/api/hrm/learning/sessions?status=open')) return json({ canManage: false, items: [row(), row({ session: session({ id: 's2', startAt: '2020-01-01T00:00:00Z' }) })] });
      if (u.includes('/enrolment-check')) return json(check({ employmentId: 'e2', employeeNo: 'E-2' }));
      if (m === 'POST' && u === '/api/hrm/learning/enrolments') return json({ id: 'n9', sessionId: 's1', employmentId: 'e2', status: 'nominated', instanceId: 'w2', overBudget: false, onBehalf: true }, 202);
      return json({});
    });
    show(<TeamScreen />, shell(permissions));
  };

  it('lists the team enrolments with status, over-budget marker and a link to each person, and the recent records', async () => {
    at();
    const table = await screen.findByRole('table', { name: 'Enrolments' });
    expect(within(table).getByRole('link', { name: 'E-1 Mona Me' }).getAttribute('href')).toBe('/learning/my?employmentId=e1');
    expect(within(table).getByText('Waiting for approval')).toBeTruthy();
    expect(within(table).getByText('Waitlisted')).toBeTruthy();
    expect(within(within(table).getByRole('link', { name: 'E-1 Mona Me' }).closest('tr') as HTMLElement).getByText('Over budget')).toBeTruthy();
    expect(within(table).getByRole('link', { name: 'See in approvals' })).toBeTruthy();
    const records = screen.getByRole('table', { name: 'Recent learning records' });
    expect(within(records).getByText('First aid')).toBeTruthy();
    expect(within(records).getByText('Passed')).toBeTruthy();
  });

  it('nominates a person: picks an open session that has not begun, runs the check for that person and requests the seat for them', async () => {
    at();
    const user = userEvent.setup();
    await user.click((await screen.findAllByRole('button', { name: 'Nominate for a course: E-2 Sana Colleague' }))[0] as HTMLElement);
    const pick = await screen.findByRole('dialog');
    await user.click(within(pick).getByRole('button', { name: /Session/ }));
    expect(screen.queryAllByRole('option')).toHaveLength(1);
    await user.click(await screen.findByRole('option', { name: /SAFE-1 Workplace safety/ }));
    await user.click(within(pick).getByRole('button', { name: 'Continue' }));
    const dialog = await screen.findByRole('dialog', { name: 'Nominate E-2 Sana Colleague' });
    expect(await within(dialog).findByText(/The request goes to your approver/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Nominate' }));
    expect(await within(dialog).findByText('Request sent')).toBeTruthy();
    expect(within(dialog).getByText(/The nomination is waiting for approval/)).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/learning/enrolments', body: { sessionId: 's1', employmentId: 'e2' } });
  });

  it('G34 FR-HRM-LND-02 (B163) nominates anybody the server finds for the caller, also with an empty team page', async () => {
    at(TEAM, (_m, u) => (u.startsWith('/api/hrm/learning/team') ? json({ enrolments: [], recentRecords: [] }) : u.includes('/employee-list') ? json({ items: [FOUND], next: null, asOf: '2026-12-01' }) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Nominate for a course' }));
    const pick = await screen.findByRole('dialog', { name: 'Nominate for a course' });
    await user.type(within(pick).getByRole('combobox', { name: /Employee/ }), 'Nadia');
    await user.click(await screen.findByRole('option', { name: /Nadia New/ }));
    await user.click(within(pick).getByRole('button', { name: 'Continue' }));
    expect(await screen.findByRole('dialog', { name: /E-7 Nadia New/ })).toBeTruthy();
    expect(sent.some((c) => c.url.includes('employee-list') && c.url.includes('search=Nadia'))).toBe(true);
  });

  it('G34 FR-HRM-LND-03 (B163) enters an outside certificate for somebody without any seat; nothing is offered without the right', async () => {
    at([...TEAM, 'hrm.learning_records.record'], (_m, u) => (u.includes('/employee-list') ? json({ items: [FOUND], next: null, asOf: '2026-12-01' }) : undefined));
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add external learning' }));
    const pick = await screen.findByRole('dialog', { name: 'Add external learning' });
    await user.type(within(pick).getByRole('combobox', { name: /Employee/ }), 'Nadia');
    await user.click(await screen.findByRole('option', { name: /Nadia New/ }));
    await user.click(within(pick).getByRole('button', { name: 'Continue' }));
    const form = await screen.findByRole('dialog');
    expect(within(form).getByText(/E-7 Nadia New/)).toBeTruthy();
    expect(within(form).getByRole('textbox', { name: /Title/ })).toBeTruthy();
    cleanup(); at();
    await screen.findByRole('table', { name: 'Enrolments' });
    expect(screen.queryByRole('button', { name: 'Add external learning' })).toBeNull();
  });

  it('offers no nominate button without the request permission', async () => {
    at(['hrm.session_enrollments.read']);
    await screen.findByRole('table', { name: 'Enrolments' });
    expect(screen.queryByRole('button', { name: /Nominate/ })).toBeNull();
  });

  it('shows loading, empty, error and denied states', async () => {
    serve(never);
    show(<TeamScreen />, shell(TEAM));
    expect(screen.getByRole('status', { name: /./ })).toBeTruthy();
    cleanup();
    at(TEAM, (_m, u) => (u.startsWith('/api/hrm/learning/team') ? json({ enrolments: [], recentRecords: [] }) : undefined));
    expect(await screen.findByText('Nobody in your team is enrolled or waiting.')).toBeTruthy();
    expect(screen.getByText('No recent records')).toBeTruthy();
    cleanup();
    at(TEAM, (_m, u) => (u.startsWith('/api/hrm/learning/team') ? problem('errors.generic', 500) : undefined));
    expect(await screen.findByText('The team view could not be loaded.')).toBeTruthy();
    cleanup();
    at([]);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });
});

describe('FR-HRM-LND-01 the courses', () => {
  const COURSES = ['hrm.courses.read', 'hrm.courses.create', 'hrm.courses.update'];
  const at = (path: string, permissions = COURSES, extra?: (m: string, u: string) => Response | undefined) => {
    serve((m, u) => extra?.(m, u) ?? (u === '/api/hrm/courses/co1' ? json(courseRow()) : u.startsWith('/api/hrm/courses') ? json({ items: [courseRow()] }) : json({})));
    show(<Routes><Route path="/learning/courses/*" element={<CoursesScreen />} /></Routes>, shell(permissions), path);
  };

  it('lists the courses with delivery, cost and whether they are offered', async () => {
    at('/learning/courses');
    const table = await screen.findByRole('table', { name: 'Courses' });
    expect(within(table).getByRole('link', { name: 'SAFE-1' }).getAttribute('href')).toBe('/learning/courses/co1');
    expect(within(table).getByText('Classroom')).toBeTruthy();
    expect(within(table).getByText('Offered')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'New course' })).toBeTruthy();
  });

  it('shows empty, error and denied states', async () => {
    at('/learning/courses', COURSES, () => json({ items: [] }));
    expect(await screen.findByText('No courses')).toBeTruthy();
    cleanup();
    at('/learning/courses', COURSES, () => problem('errors.generic', 500));
    expect(await screen.findByText('The courses could not be loaded.')).toBeTruthy();
    cleanup();
    at('/learning/courses', []);
    expect(await screen.findByText('You may not see this')).toBeTruthy();
  });

  it('creates a course: checks first, then sends the code lists as arrays and the cost as an exact number', async () => {
    at('/learning/courses/new', COURSES, (m, u) => (m === 'POST' && u === '/api/hrm/courses' ? json(courseRow(), 201) : undefined));
    const user = userEvent.setup();
    await screen.findByRole('heading', { name: 'New course' });
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Enter the name in English.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(screen.getByRole('textbox', { name: /^Code/ }), 'FA-1');
    await user.type(screen.getByRole('textbox', { name: /Name in English/ }), 'First aid');
    await user.type(screen.getByRole('textbox', { name: /Cost per person/ }), '15000.50');
    await user.type(screen.getByRole('textbox', { name: /Currency/ }), 'pkr');
    await user.type(screen.getByRole('textbox', { name: 'Prerequisites' }), 'INTRO-0, SAFE-1');
    await user.type(screen.getByRole('textbox', { name: 'Competencies' }), 'FIRSTAID');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    const call = posts()[0] as { url: string; body: Record<string, unknown>; text?: string };
    expect(call.body).toMatchObject({ companyId: COMPANY, code: 'FA-1', nameI18n: { en: 'First aid' }, delivery: 'classroom', currencyCode: 'PKR', prerequisiteCodes: ['INTRO-0', 'SAFE-1'], competencies: ['FIRSTAID'], isActive: true });
    expect(call.text).toContain('"costPerParticipant":15000.50');
    expect(await screen.findByText('Course FA-1 was added.')).toBeTruthy();
  });

  it('opens a course with its codes as text and saves a change with the row version', async () => {
    at('/learning/courses/co1', COURSES, (m, u) => (m === 'PUT' && u === '/api/hrm/courses/co1' ? json(courseRow()) : undefined));
    const user = userEvent.setup();
    await waitFor(() => expect((screen.getByRole('textbox', { name: 'Prerequisites' }) as HTMLInputElement).value).toBe('INTRO-0'));
    expect((screen.getByRole('textbox', { name: /^Code/ }) as HTMLInputElement).disabled).toBe(true);
    await user.type(screen.getByRole('textbox', { name: 'Competencies' }), ', LEAD');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0] as { body: Record<string, unknown> }).body).toMatchObject({ competencies: ['SAFETY', 'LEAD'], rowVersion: 2, prerequisiteCodes: ['INTRO-0'] });
  });

  it('shows the words of a refusal such as a course that is in use', async () => {
    at('/learning/courses/co1', COURSES, (m) => (m === 'PUT' ? problem('errors.hrm.learning.course_locked', 409) : undefined));
    const user = userEvent.setup();
    await waitFor(() => expect((screen.getByRole('textbox', { name: 'Prerequisites' }) as HTMLInputElement).value).toBe('INTRO-0'));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('The course cannot be changed once people are enrolled.')).toBeTruthy();
  });

  it('keeps the catalogue fixture honest (a course in the catalogue has the lists the form edits)', () => {
    expect(course().prerequisites).toEqual(['INTRO-0']);
  });
});
