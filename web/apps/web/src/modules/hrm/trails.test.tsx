// Work trails, the screens of others (slice S1.81d, CR-199 Part B; R-1930 to R-1949, R-2210 to R-2213): a supervisor sees only what the answer holds and nothing is asked
// until Show; HR accepts the acceptable use and gives a reason; assignments with the check, the second person and the refusal of oneself; the rules with who sees what;
// the switch with the legal review; the notice; Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, focusManager } from '@tanstack/react-query';
import TrailsScreen from './trails';
import { stretchesOf } from './trail-parts';
import menu from '../../../../../../src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/menu.json';
import type { TeamTrail, TrailAssignment, TrailPolicy } from '../../api/trails';
import { COMPANY, json, posts, problem, sent, serve, shell, show } from './expense-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const PERSON = { employmentId: 'e1', employeeNo: 'E-101', name: 'Sana Stop', state: 'accepted' };
const MAP = { tileUrl: null, attribution: null };
const team = (extra: Partial<TeamTrail> = {}): TeamTrail => ({
  employmentId: 'e1', employeeNo: 'E-101', from: '2027-03-10', to: '2027-03-10', shows: { periods: true, route: false, times: false }, map: MAP,
  sessions: [{ date: '2027-03-10', sessionId: 's1', openedAt: '2027-03-10T04:00:00Z', closedAt: '2027-03-10T12:00:00Z', gaps: [{ from: '2027-03-10T06:00:00Z', to: '2027-03-10T06:30:00Z' }] }], ...extra,
});
const assignment = (extra: Partial<TrailAssignment> = {}): TrailAssignment => ({
  id: 'a1', seriesId: 'a1', targetKind: 'employees', employmentIds: ['e1'], rule: null, orgUnitId: null, unitName: null, includeSubUnits: false, peopleCount: 1, reason: 'Meter readers',
  validFrom: '2027-03-01', validTo: '2027-04-01', state: 'active', current: true, changeWaiting: false, rowVersion: 3, ...extra,
});
const RULES: TrailPolicy = {
  companyId: COMPANY, enabled: false, missing: 'errors.hrm.trail.switch.notice_missing', changeWaiting: false, protectedPeople: [],
  rules: { id: 'p1', versionNo: 2, sampleIntervalMinutes: 5, minMovementM: 50, accuracyCeilingM: 40, maxPointsPerDay: 200, maxMinutesPerDay: 600, graceMinutes: 30, retentionDays: 60, displayDelayMinutes: 15, batteryFloorPercent: null,
    pauseAllowed: false, pausesPerDay: null, pauseMaxMinutes: null, approvalAbove: 5, protectedEmploymentIds: [], viewers: [{ role: 'line_manager', reach: 'direct', periods: true, route: true, times: true, text: { en: 'Your direct manager can see where you were and when.' } }] },
};

const STAFF = [{ id: 'e1', employeeNo: 'E-101' }, { id: 'e2', employeeNo: 'E-102' }, { id: 'e250', employeeNo: 'E-0250' }];
/** The people of an answer as the server names them: those the viewer may read. */
const named = (ids: readonly string[], staff = STAFF) => staff.filter((r) => ids.includes(r.id)).map((r) => ({ employmentId: r.id, employeeNo: r.employeeNo }));

function server(answers: { staff?: { id: string; employeeNo: string }[]; people?: (url: string) => Response; team?: () => Response; person?: (url: string) => Response; assignments?: TrailAssignment[]; preview?: object; save?: Response; policy?: TrailPolicy; setting?: string } = {}) {
  serve((method, url) => {
    if (url.includes('/trails/people')) return answers.people?.(url) ?? json({ date: '2027-03-10', total: 1, people: [PERSON] });
    if (url.includes('/trails/team')) return answers.team?.() ?? json(team());
    if (url.includes('/trails/person')) return answers.person?.(url) ?? json({ employmentId: 'e1', employeeNo: 'E-101', date: '2027-03-10', map: MAP, sessions: [] });
    if (url.includes('/trails/use/acknowledge')) return json({ version: 1, acknowledged: true }, 201);
    if (url.includes('/trails/use')) return json({ version: 1, acknowledged: false, acknowledgedAt: null });
    if (url.endsWith('/assignments/preview')) return json({ total: 1, notShown: 0, includesYou: false, includesProtected: false, needsSecondPerson: false, people: [PERSON], ...answers.preview });
    if (method === 'POST' && url.includes('/trails/assignments')) return answers.save ?? json({ id: 'a2' }, 201);
    if (url.includes('/trails/assignments')) return json({ today: '2027-03-10', earliest: '2027-03-11', approvalAbove: null, truncated: false, items: answers.assignments ?? [], people: [PERSON], numbers: named((answers.assignments ?? []).flatMap((a) => a.employmentIds), answers.staff) });
    if (method === 'POST' && url.endsWith('/trails/policy')) return json({ status: 'pending', requestId: 'r1' }, 202);
    if (url.includes('/trails/policy')) return json(answers.policy ?? RULES);
    if (url.includes('/trails/notices')) return method === 'GET' ? json({ noticeAfter: null, versions: [{ versionNo: 1, status: 'draft', publishedAt: null, whoSees: null, accepted: 0, declined: 0, withdrawn: 0, texts: [{ language: 'en', title: 'Work trail', body: 'What we record' }] }] }) : json({ versionNo: 1 });
    if (url.includes('/api/cfg/settings/')) return method === 'PUT' ? json({ outcome: url.includes('enabled') ? 'pending' : 'done', id: null, requestId: null }) : json({ setting: { value: answers.setting ?? '' }, layers: [] });
    if (url.includes('/api/hrm/employee-list')) {
      const wanted = new URL(url, 'http://x').searchParams.get('employeeNo')!.toLowerCase();
      return json({ items: (answers.staff ?? STAFF).filter((r) => r.employeeNo.toLowerCase().includes(wanted)), next: null, asOf: '2027-03-10' });
    }
    if (url.includes('/api/hrm/employments/')) {
      const row = (answers.staff ?? STAFF).find((r) => url.endsWith(`/${r.id}`));
      return row ? json(row) : problem('errors.not_found', 404);
    }
    return json({ items: [] });
  });
}

async function choose(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /Employee/ }));
  await user.click(await screen.findByRole('option', { name: 'E-101 · Sana Stop (accepted)' }));
}
/** Requests for one person's own record. */
const perPerson = () => sent.filter((c) => c.url.includes('/api/hrm/employments/'));
const looks = () => sent.filter((c) => c.url.includes('/trails/team') || c.url.includes('/trails/person?'));

describe('Work trails: looking', () => {
  it('CR_199_R_1949 a supervisor sees only the parts the company rules show, and nothing is asked until Show', async () => {
    server();
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.read_team']), '/time/trails');
    await choose(user);
    expect(looks()).toHaveLength(0);
    await user.click(screen.getByRole('button', { name: 'Show' }));
    await screen.findByText('The company’s rules show you: when recording ran and stopped.');
    expect(screen.getByRole('table', { name: 'Times when nothing was recorded' })).toBeTruthy();
    expect(screen.queryByRole('columnheader', { name: 'Why' })).toBeNull();
    expect(screen.queryByRole('img')).toBeNull();
    expect(screen.queryByRole('button', { name: /Export/ })).toBeNull();
    expect(looks()).toHaveLength(1);
    expect(looks()[0]!.url).toBe('/api/hrm/trails/team?employmentId=e1&from=2027-03-10&to=2027-03-10');
  });

  it('CR_199_R_1949 shows the route and the time at each place when the answer holds them, and forgets them when a choice changes', async () => {
    server({ team: () => json(team({ shows: { periods: false, route: true, times: true }, sessions: [{ date: '2027-03-10', line: [[[24.86, 67.0], [24.861, 67.001]]], places: [{ at: '2027-03-10T04:05:00Z', place: [24.86, 67.0] }] }] })) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.read_team']), '/time/trails');
    await choose(user);
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByRole('table', { name: 'Times and places of recording 1' })).toBeTruthy();
    expect(screen.getByRole('img', { name: /Trail of E-101/ })).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'What the map shows' })).getByRole('row', { name: /Route/ })).toBeTruthy();
    await user.type(screen.getByRole('textbox', { name: 'Reason (optional)' }), 'x');
    expect(screen.queryByRole('table', { name: 'Times and places of recording 1' })).toBeNull();
  });

  it('CR_199_R_1949 says nothing about a person the rules do not show', async () => {
    server({ team: () => problem('errors.not_found', 404) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.read_team']), '/time/trails');
    await choose(user);
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByText('The company’s rules show you nothing for this person.')).toBeTruthy();
  });

  it('CR_199_R_1942 makes HR give a reason and accept the acceptable use, then shows the day', async () => {
    let asked = 0;
    server({ person: () => (asked++ === 0 ? problem('errors.hrm.trail.use_not_acknowledged', 409) : json({ employmentId: 'e1', employeeNo: 'E-101', date: '2027-03-10', map: MAP, sessions: [{
      sessionId: 's1', openedAt: '2027-03-10T04:00:00Z', closedAt: '2027-03-10T12:00:00Z', closeReason: 'check_out', forgotten: false, pointsCount: 2, refusedCount: 1, gaps: [{ kind: 'battery', from: '2027-03-10T06:00:00Z', to: '2027-03-10T07:00:00Z' }],
      points: [{ capturedAt: '2027-03-10T05:00:00Z', latitude: 24.86, longitude: 67.0, accuracyM: 8, mock: false, deviceRisk: false }, { capturedAt: '2027-03-10T08:00:00Z', latitude: 24.87, longitude: 67.01, accuracyM: 9, mock: true, deviceRisk: false }] }] })) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.read_person']), '/time/trails');
    await choose(user);
    expect(screen.getByRole('button', { name: 'Show' }).hasAttribute('disabled')).toBe(true);
    await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), 'Complaint 12');
    await user.click(screen.getByRole('button', { name: 'Show' }));
    await user.click(await screen.findByRole('button', { name: 'I accept and will follow this' }));
    const points = await screen.findByRole('table', { name: 'Points of recording 1' });
    expect(within(points).getByText('Mock location reported')).toBeTruthy();
    expect(screen.getByText('Battery too low')).toBeTruthy();
    // a gap is not drawn over: two stretches, not one
    expect(within(screen.getByRole('table', { name: 'What the map shows' })).getAllByRole('row', { name: /Route/ })).toHaveLength(2);
    expect(looks().map((c) => c.url)).toEqual([1, 2].map(() => '/api/hrm/trails/person?employmentId=e1&date=2027-03-10&purpose=Complaint%2012'));
  });

  it('CR_199 gives no tab and asks nothing without a trail right', () => {
    server();
    show(<TrailsScreen />, shell([]), '/time/trails');
    expect(screen.getByText('You do not have access to work trails.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});

describe('Work trails: setting up', () => {
  it('CR_199_R_1930 makes an assignment after checking whom it covers, with the last day sent as the day after', async () => {
    server({ preview: { needsSecondPerson: true } });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.assign']), '/time/trails');
    await user.click(await screen.findByRole('button', { name: 'New assignment' }));
    const dialog = await screen.findByRole('dialog');
    await user.type(within(dialog).getByRole('textbox', { name: 'Employee numbers' }), 'E-102');
    await user.type(within(dialog).getByRole('textbox', { name: 'Reason' }), 'Meter round');
    const last = within(dialog).getByRole('group', { name: 'Last day' });
    for (const [name, text] of [['month', '04'], ['day', '30'], ['year', '2027']] as const) {
      await user.click(within(last).getByRole('spinbutton', { name: new RegExp(`^${name},`, 'i') }));
      await user.keyboard(text);
    }
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Check who this covers' }).hasAttribute('disabled')).toBe(false));
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('A second person must approve it in the approvals screen.')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]!.body).toEqual({ companyId: COMPANY, targetKind: 'employees', employmentIds: ['e2'], validFrom: '2027-03-11', validTo: '2027-05-01', reason: 'Meter round' });
  });

  it('CR_247_R_3334_R_3335 says how many people the maker would have assigned in all, and who waits since they joined', async () => {
    server({ assignments: [assignment({ waitingPeople: 1 })], preview: { needsSecondPerson: true, inAll: 6 } });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.assign']), '/time/trails');
    expect(await screen.findByText('Not approved yet: 1')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Check who this covers' }).hasAttribute('disabled')).toBe(false));
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('All your assignments: 6')).toBeTruthy();
  });

  it('CR_199_R_1932 does not let a person save an assignment that names them', async () => {
    server({ preview: { includesYou: true }, assignments: [assignment()] });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.assign']), '/time/trails');
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('It names you. Nobody assigns themselves.')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Save' }).hasAttribute('disabled')).toBe(true);
  });

  it('CR_199_R_1949 saves rules with a line per role and says they wait for a second person', async () => {
    server();
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    expect(await screen.findByText('Your direct manager can see where you were and when.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Save the rules' }));
    await screen.findByText('Sent for a second person to approve');
    expect(posts()[0]!.body).toMatchObject({ companyId: COMPANY, basedOn: 2, retentionDays: 60, approvalAbove: 5, pauseAllowed: false, protectedEmploymentIds: [], viewers: [{ role: 'line_manager', reach: 'direct', periods: true, route: true, times: true }] });
  });

  it('CR_199_R_1935 shows what keeps the switch off, records the legal review and asks to switch on for a second person', async () => {
    server();
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    await user.click(await screen.findByRole('tab', { name: 'Switch' }));
    expect(await screen.findByText(/notice/i, { selector: '.erp-banner *' })).toBeTruthy();
    await user.type(await screen.findByRole('textbox', { name: 'Who confirmed the legal review' }), 'Counsel A');
    await user.type(screen.getByRole('textbox', { name: 'Reason for the change' }), 'Opinion received');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]!.url).toContain('hrm.trail.legal_review_by');
    expect(posts()[0]!.body).toEqual({ layer: 'company', scopeId: COMPANY, value: 'Counsel A', reason: 'Opinion received' });
    await user.click(screen.getByRole('button', { name: 'Switch on' }));
    const dialog = await screen.findByRole('alertdialog');
    await user.type(within(dialog).getByRole('textbox'), 'Ready');
    await user.click(within(dialog).getByRole('button', { name: 'Switch on' }));
    await screen.findByText('Sent for a second person to approve');
    expect(posts()[1]!.body).toEqual({ layer: 'company', scopeId: COMPANY, value: true, reason: 'Ready' });
  });

  it('CR_199_R_1936 publishes a draft notice after a confirmation', async () => {
    server();
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    await user.click(await screen.findByRole('tab', { name: 'Notice' }));
    await user.click(await screen.findByRole('button', { name: 'Publish' }));
    await user.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Publish' }));
    await waitFor(() => expect(posts()[0]!.url).toBe('/api/hrm/trails/notices/publish'));
    expect(posts()[0]!.body).toEqual({ companyId: COMPANY, versionNo: 1 });
  });

  it('CR_199 reads right to left in Urdu', async () => {
    server();
    show(<TrailsScreen />, shell(['hrm.trails.read_team']), '/time/trails', 'ur');
    expect(await screen.findByRole('heading', { name: 'کام کے راستے' })).toBeTruthy();
    expect(await screen.findByRole('button', { name: 'دکھائیں' })).toBeTruthy();
  });
});

// The fresh review of the privacy-bearing views (docs/reviews/S1.81d-review.md): the findings and the protections it found no test for.
describe('Work trails: review findings', () => {
  const ROW = (employmentId: string, employeeNo: string) => ({ employmentId, employeeNo, name: null, state: 'accepted' });

  it('CR_199_M2 never asks for a person the list no longer names after the day changes', async () => {
    server({ people: (url) => json({ date: '2027-03-10', total: 1, people: [url.includes('date=2027') ? ROW('e9', 'E-900') : PERSON] }) });
    const user = userEvent.setup();
    for (const [tab, permission] of [['team', 'hrm.trails.read_team'], ['hr', 'hrm.trails.read_person']] as const) {
      show(<TrailsScreen />, shell([permission]), '/time/trails');
      await choose(user);
      if (tab === 'hr') await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), 'x');
      expect(screen.getByRole('button', { name: 'Show' }).hasAttribute('disabled')).toBe(false);
      await typeDate(user, screen.getByRole('group', { name: tab === 'team' ? 'From' : 'Day' }));
      await waitFor(() => expect(screen.getByRole('button', { name: /Employee/ }).textContent).toContain('Choose'));
      expect(screen.getByRole('button', { name: 'Show' }).hasAttribute('disabled')).toBe(true);
      expect(looks()).toHaveLength(0);
      cleanup();
    }
  });

  it('CR_199_M1 finds somebody beyond the first list by their number, and says the list is not complete', async () => {
    server({ people: () => json({ date: '2027-03-10', total: 250, people: [PERSON] }) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.read_team']), '/time/trails');
    expect(await screen.findByText(/Only the first 1 of 250 people/)).toBeTruthy();
    await user.type(screen.getByRole('textbox', { name: 'Employee number of somebody not listed' }), 'E-0250');
    await waitFor(() => expect(screen.getByRole('button', { name: 'Show' }).hasAttribute('disabled')).toBe(false));
    await user.click(screen.getByRole('button', { name: 'Show' }));
    await waitFor(() => expect(looks()).toHaveLength(1));
    expect(looks()[0]!.url).toContain('employmentId=e250');
  });

  const guarded = (ids: string[]): TrailPolicy => ({ ...RULES, rules: { ...RULES.rules!, protectedEmploymentIds: ids }, protectedPeople: named(ids) });

  it('CR_199_M1 protects the 250th employee and keeps a protected person the viewer may not read, saying so', async () => {
    server({ policy: guarded(['e250', 'hidden-1']) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    const field = await screen.findByRole('textbox', { name: 'Protected employees (numbers)' });
    await waitFor(() => expect((field as HTMLInputElement).value).toBe('E-0250'));
    expect(perPerson()).toHaveLength(0); // R-2332: the answer names them, nobody is asked for one by one
    expect(screen.getByText('1 protected person you may not see stays on the list.')).toBeTruthy();
    await user.type(field, ' E-102');
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save the rules' }).hasAttribute('disabled')).toBe(false));
    await user.click(screen.getByRole('button', { name: 'Save the rules' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect((posts()[0]!.body as { protectedEmploymentIds: string[] }).protectedEmploymentIds).toEqual(['e250', 'e2', 'hidden-1']);
  });

  it('CR_199_M1 does not save while the numbers are not looked up, and says what is unknown', async () => {
    server({ policy: guarded([]) });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    await user.type(await screen.findByRole('textbox', { name: 'Protected employees (numbers)' }), 'E-102');
    // typed, not yet answered: the button is off
    expect(screen.getByRole('button', { name: 'Save the rules' }).hasAttribute('disabled')).toBe(true);
    await waitFor(() => expect(screen.getByRole('button', { name: 'Save the rules' }).hasAttribute('disabled')).toBe(false));
    await user.type(screen.getByRole('textbox', { name: 'Protected employees (numbers)' }), ' Z-1');
    expect(await screen.findByText('Unknown employee number: Z-1')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Save the rules' }).hasAttribute('disabled')).toBe(true);
  });

  it('CR_199_M1 keeps a named person the viewer may not read in an assignment, and asks the check again when its people change', async () => {
    server({ assignments: [assignment({ employmentIds: ['e1', 'hidden-9'] })] });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.assign']), '/time/trails');
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    const save = () => within(dialog).getByRole('button', { name: 'Save' });
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Check who this covers' }).hasAttribute('disabled')).toBe(false));
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    await waitFor(() => expect(save().hasAttribute('disabled')).toBe(false));
    await user.type(within(dialog).getByRole('textbox', { name: 'Employee numbers' }), ' E-102');
    expect(save().hasAttribute('disabled')).toBe(true);
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Check who this covers' }).hasAttribute('disabled')).toBe(false));
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    await waitFor(() => expect(save().hasAttribute('disabled')).toBe(false));
    await user.click(save());
    await waitFor(() => expect(posts().at(-1)!.url).toContain('/a1/change'));
    expect((posts().at(-1)!.body as { employmentIds: string[] }).employmentIds).toEqual(['e1', 'e2', 'hidden-9']);
    expect(perPerson()).toHaveLength(0); // R-2332
  });

  it('CR_199_L6 drops HR’s answer when the person or day changes, keeps nothing after leaving, and asks nothing when the window gets the focus', async () => {
    const day = () => json({ employmentId: 'e1', employeeNo: 'E-101', date: '2027-03-10', map: MAP, sessions: [{ sessionId: 's1', openedAt: '2027-03-10T04:00:00Z', closedAt: '2027-03-10T12:00:00Z', closeReason: 'check_out', forgotten: false,
      pointsCount: 1, refusedCount: 0, gaps: [], points: [{ capturedAt: '2027-03-10T05:00:00Z', latitude: 24.86, longitude: 67.0, accuracyM: 8, mock: false, deviceRisk: false }] }] });
    server({ person: day });
    const user = userEvent.setup();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const page = show(<TrailsScreen />, shell(['hrm.trails.read_person']), '/time/trails', 'en', client);
    await choose(user);
    await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), 'Case');
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByRole('table', { name: 'Points of recording 1' })).toBeTruthy();
    const asked = sent.length;
    focusManager.setFocused(false);
    focusManager.setFocused(true);
    await new Promise((r) => setTimeout(r, 30));
    expect(sent).toHaveLength(asked);
    await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), '2');
    expect(screen.queryByRole('table', { name: 'Points of recording 1' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByRole('table', { name: 'Points of recording 1' })).toBeTruthy();
    page.unmount();
    await waitFor(() => expect(client.getMutationCache().getAll()).toHaveLength(0));
    focusManager.setFocused(undefined);
  });

  it('CR_199_L3 says that wider rules stop recording, hides the sentence of a changed line and goes back to the rules in force after they were sent', async () => {
    server();
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.configure']), '/time/trails');
    expect(await screen.findByText(/stop recording for everybody until a new notice/)).toBeTruthy();
    expect(screen.getByText('Your direct manager can see where you were and when.')).toBeTruthy();
    await user.click(screen.getByRole('checkbox', { name: 'The time at each place' }));
    expect(screen.queryByText('Your direct manager can see where you were and when.')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Save the rules' }));
    await waitFor(() => expect(screen.getByRole('checkbox', { name: 'The time at each place' })).toHaveProperty('checked', true));
  });

  it('CR_199_L6 buttons are off while the system is read-only', async () => {
    server({ assignments: [assignment()] });
    const user = userEvent.setup();
    show(<TrailsScreen />, shell(['hrm.trails.assign', 'hrm.trails.configure'], false), '/time/trails');
    for (const name of ['New assignment', 'Change', 'End now']) expect((await screen.findByRole('button', { name })).hasAttribute('disabled')).toBe(true);
    await user.click(screen.getByRole('tab', { name: 'Rules' }));
    expect((await screen.findByRole('button', { name: 'Save the rules' })).hasAttribute('disabled')).toBe(true);
    await user.click(screen.getByRole('tab', { name: 'Notice' }));
    expect((await screen.findByRole('button', { name: 'Publish' })).hasAttribute('disabled')).toBe(true);
    await user.click(screen.getByRole('tab', { name: 'Switch' }));
    expect((await screen.findByRole('button', { name: 'Switch on' })).hasAttribute('disabled')).toBe(true);
  });

  it('CR_199_L6 both menu entries of the trails need the licence', () => {
    const entries = (menu as { screens: { id: string; feature?: string }[] }).screens.filter((s) => s.id === 'trails' || s.id === 'my-trails');
    expect(entries.map((s) => s.feature)).toEqual(['hrm.field_trails', 'hrm.field_trails']);
  });
});

async function typeDate(user: ReturnType<typeof userEvent.setup>, group: HTMLElement, year = '2027') {
  for (const [name, text] of [['month', '04'], ['day', '30'], ['year', year]] as const) {
    await user.click(within(group).getByRole('spinbutton', { name: new RegExp(`^${name},`, 'i') }));
    await user.keyboard(text);
  }
}

describe('Work trails: re-check findings', () => {
  const show_ = (permission: string) => show(<TrailsScreen />, shell([permission]), '/time/trails');
  const disabled = (name: string) => screen.getByRole('button', { name }).hasAttribute('disabled');

  it('CR_199_M3 asks nothing for a day with a two-digit year, on both tabs: it is not today', async () => {
    server();
    const user = userEvent.setup();
    for (const [permission, group] of [['hrm.trails.read_person', 'Day'], ['hrm.trails.read_team', 'From']] as const) {
      show_(permission);
      await choose(user);
      if (group === 'Day') await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), 'x');
      expect(disabled('Show')).toBe(false);
      await typeDate(user, screen.getByRole('group', { name: group }), '27');
      expect(disabled('Show')).toBe(true);
      await new Promise((r) => setTimeout(r, 30));
      expect(sent.some((c) => /date=00|from=00|to=00/.test(c.url))).toBe(false);
      expect(looks()).toHaveLength(0);
      cleanup();
    }
  });

  it('CR_199_L11 asks nothing for a day typed only in part, on both tabs: it is neither today nor another day', async () => {
    server();
    const user = userEvent.setup();
    const part = (group: string, name: string) => within(screen.getByRole('group', { name: group })).getByRole('spinbutton', { name: new RegExp(`^${name},`, 'i') });
    for (const [permission, group] of [['hrm.trails.read_person', 'Day'], ['hrm.trails.read_team', 'From'], ['hrm.trails.read_team', 'To']] as const) {
      sent.length = 0;
      show_(permission);
      await choose(user);
      if (group === 'Day') await user.type(screen.getByRole('textbox', { name: 'Why are you looking?' }), 'x');
      // the day and the month without a year are not today
      for (const [name, text] of [['month', '02'], ['day', '15']] as const) {
        await user.click(part(group, name));
        await user.keyboard(text);
      }
      expect(disabled('Show')).toBe(true);
      expect(screen.queryByText(/today/i)).toBeNull();
      await user.click(part(group, 'year'));
      await user.keyboard('2027');
      await waitFor(() => expect(disabled('Show')).toBe(false));
      // the day taken out again is not the first of the month
      await user.click(part(group, 'day'));
      await user.keyboard('{Backspace}{Backspace}');
      expect(disabled('Show')).toBe(true);
      // 30 February is no day: the last whole one must not be asked in its place
      await user.keyboard('30');
      expect(disabled('Show')).toBe(true);
      expect(looks()).toHaveLength(0);
      cleanup();
    }
  });

  it('CR_199_L11 does not check an assignment whose last day is typed only in part', async () => {
    server({ assignments: [assignment()] });
    const user = userEvent.setup();
    show_('hrm.trails.assign');
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const last = await screen.findByRole('group', { name: /Last day/ });
    await waitFor(() => expect(disabled('Check who this covers')).toBe(false));
    await user.click(within(last).getByRole('spinbutton', { name: /^day,/i }));
    await user.keyboard('{Backspace}{Backspace}');
    expect(disabled('Check who this covers')).toBe(true);
    await user.keyboard('20');
    expect(disabled('Check who this covers')).toBe(false);
  });

  it('CR_199_L9_L10 keeps one person named: a number empties the choice, two numbers name nobody, the answer is dropped when the number changes, and only a whole number matches', async () => {
    server({ people: () => json({ date: '2027-03-10', total: 250, people: [PERSON] }) });
    const user = userEvent.setup();
    show_('hrm.trails.read_team');
    await choose(user);
    const number = await screen.findByRole('textbox', { name: 'Employee number of somebody not listed' });
    await user.type(number, 'E-0250');
    expect(screen.getByRole('button', { name: /Employee/ }).textContent).toContain('Choose');
    // still being looked up: no look can be asked
    expect(disabled('Show')).toBe(true);
    await waitFor(() => expect(disabled('Show')).toBe(false));
    await user.click(screen.getByRole('button', { name: 'Show' }));
    expect(await screen.findByText(/company’s rules show you/)).toBeTruthy();
    await user.type(number, ' E-102');
    expect(screen.queryByText(/company’s rules show you/)).toBeNull();
    expect(await screen.findByText('Type one employee number.')).toBeTruthy();
    expect(disabled('Show')).toBe(true);
    await user.clear(number);
    await user.type(number, 'E-10');
    expect(await screen.findByText('Unknown employee number: E-10')).toBeTruthy();
    expect(disabled('Show')).toBe(true);
    await choose(user);
    expect((number as HTMLInputElement).value).toBe('');
    expect(looks()).toHaveLength(1);
  });

  const guarded: TrailPolicy = { ...RULES, rules: { ...RULES.rules!, protectedEmploymentIds: ['e250'] }, protectedPeople: named(['e250']) };

  it('CR_199_L10 R_2332 has every protected number there from the first moment, and does not save after a failed look-up', async () => {
    serve((method, url) => {
      if (url.includes('/trails/policy')) return method === 'GET' ? json(guarded) : json({ status: 'done' });
      if (url.includes('/api/hrm/employee-list')) return problem('errors.access.forbidden', 500);
      return json({ items: [] });
    });
    const user = userEvent.setup();
    show_('hrm.trails.configure');
    const field = await screen.findByRole('textbox', { name: 'Protected employees (numbers)' });
    expect((field as HTMLInputElement).value).toBe('E-0250');
    expect(disabled('Save the rules')).toBe(false);
    expect(sent.filter((c) => c.url.includes('/api/hrm/employ'))).toHaveLength(0);
    await user.type(field, ' E-777');
    await waitFor(() => expect(disabled('Save the rules')).toBe(true));
    await new Promise((r) => setTimeout(r, 400));
    expect(disabled('Save the rules')).toBe(true);
    expect(posts()).toHaveLength(0);
  });

  it('S185_R_2216_R_2333 says whose number is in the way when the server refuses somebody newly protected', async () => {
    serve((method, url) => {
      if (url.includes('/trails/policy')) {
        return method === 'GET' ? json(guarded)
          : json({ title: 'errors.data.invalid_request', status: 400, errors: { protectedEmploymentIds: ['errors.hrm.trail.employee_unknown'] }, employees: ['E-102'] }, 400);
      }
      if (url.includes('/api/hrm/employee-list')) return json({ items: [STAFF[1]], next: null, asOf: '2027-03-10' });
      return json({ items: [] });
    });
    const user = userEvent.setup();
    show_('hrm.trails.configure');
    await user.type(await screen.findByRole('textbox', { name: 'Protected employees (numbers)' }), ' E-102');
    await waitFor(() => expect(disabled('Save the rules')).toBe(false));
    await user.click(screen.getByRole('button', { name: 'Save the rules' }));
    expect(await screen.findByText(/ E-102$/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: 'Protected employees (numbers)' }) as HTMLInputElement).value).toBe('E-0250 E-102');
  });

  it('CR_199_L10 wants the check of an assignment again after the new numbers are found', async () => {
    server({ assignments: [assignment()] });
    const user = userEvent.setup();
    show_('hrm.trails.assign');
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    const check = () => within(dialog).getByRole('button', { name: 'Check who this covers' });
    await waitFor(() => expect(check().hasAttribute('disabled')).toBe(false));
    await user.click(check());
    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' }).hasAttribute('disabled')).toBe(false));
    await user.type(within(dialog).getByRole('textbox', { name: 'Employee numbers' }), ' E-102');
    await waitFor(() => expect(check().hasAttribute('disabled')).toBe(false));
    expect(within(dialog).getByRole('button', { name: 'Save' }).hasAttribute('disabled')).toBe(true);
  });

  it('S192_R_2335 says who of the named people has left when the server refuses an assignment', async () => {
    serve((method, url) => {
      if (url.includes('/trails/assignments/preview')) {
        return json({ title: 'errors.data.invalid_request', status: 400, errors: { employmentIds: ['errors.hrm.trail.employee_unknown'] }, employees: ['E-0777'] }, 400);
      }
      if (url.includes('/trails/assignments') && method === 'GET') return json({ items: [assignment()], numbers: [{ employmentId: 'e1', employeeNo: 'E-101' }], earliest: '2027-03-11' });
      return json({ items: [] });
    });
    const user = userEvent.setup();
    show_('hrm.trails.assign');
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog');
    const check = within(dialog).getByRole('button', { name: 'Check who this covers' });
    await waitFor(() => expect(check.hasAttribute('disabled')).toBe(false));
    await user.click(check);
    expect(await within(dialog).findByText('E-0777')).toBeTruthy();
  });

  it('CR_199_L5 does not break the route at the edge of a gap, as the server', () => {
    const point = (at: string) => ({ capturedAt: `2027-03-10T${at}:00Z`, latitude: 24.8, longitude: 67, accuracyM: 5, mock: false, deviceRisk: false });
    const gap = { from: '2027-03-10T10:00:00Z', to: '2027-03-10T10:30:00Z' };
    expect(stretchesOf([point('10:30'), point('10:35'), point('10:40')], [gap])).toHaveLength(1);
    expect(stretchesOf([point('09:55'), point('10:35')], [gap])).toHaveLength(2);
  });
});
