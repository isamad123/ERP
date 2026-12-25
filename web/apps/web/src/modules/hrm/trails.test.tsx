// Work trails, the screens of others (slice S1.81d, CR-199 Part B; R-1930 to R-1949, R-2210 to R-2213): a supervisor sees only what the answer holds and nothing is asked
// until Show; HR accepts the acceptable use and gives a reason; assignments with the check, the second person and the refusal of oneself; the rules with who sees what;
// the switch with the legal review; the notice; Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import TrailsScreen from './trails';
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
  companyId: COMPANY, enabled: false, missing: 'errors.hrm.trail.switch.notice_missing', changeWaiting: false,
  rules: { id: 'p1', versionNo: 2, sampleIntervalMinutes: 5, minMovementM: 50, accuracyCeilingM: 40, maxPointsPerDay: 200, maxMinutesPerDay: 600, graceMinutes: 30, retentionDays: 60, displayDelayMinutes: 15, batteryFloorPercent: null,
    pauseAllowed: false, pausesPerDay: null, pauseMaxMinutes: null, approvalAbove: 5, protectedEmploymentIds: [], viewers: [{ role: 'line_manager', reach: 'direct', periods: true, route: true, times: true, text: { en: 'Your direct manager can see where you were and when.' } }] },
};

function server(answers: { team?: () => Response; person?: (url: string) => Response; assignments?: TrailAssignment[]; preview?: object; save?: Response; policy?: TrailPolicy; setting?: string } = {}) {
  serve((method, url) => {
    if (url.includes('/trails/people')) return json({ date: '2027-03-10', total: 1, people: [PERSON] });
    if (url.includes('/trails/team')) return answers.team?.() ?? json(team());
    if (url.includes('/trails/person')) return answers.person?.(url) ?? json({ employmentId: 'e1', employeeNo: 'E-101', date: '2027-03-10', map: MAP, sessions: [] });
    if (url.includes('/trails/use/acknowledge')) return json({ version: 1, acknowledged: true }, 201);
    if (url.includes('/trails/use')) return json({ version: 1, acknowledged: false, acknowledgedAt: null });
    if (url.endsWith('/assignments/preview')) return json({ total: 1, notShown: 0, includesYou: false, includesProtected: false, needsSecondPerson: false, people: [PERSON], ...answers.preview });
    if (method === 'POST' && url.includes('/trails/assignments')) return answers.save ?? json({ id: 'a2' }, 201);
    if (url.includes('/trails/assignments')) return json({ today: '2027-03-10', earliest: '2027-03-11', approvalAbove: null, truncated: false, items: answers.assignments ?? [], people: [PERSON] });
    if (method === 'POST' && url.endsWith('/trails/policy')) return json({ status: 'pending', requestId: 'r1' }, 202);
    if (url.includes('/trails/policy')) return json(answers.policy ?? RULES);
    if (url.includes('/trails/notices')) return method === 'GET' ? json({ noticeAfter: null, versions: [{ versionNo: 1, status: 'draft', publishedAt: null, whoSees: null, accepted: 0, declined: 0, withdrawn: 0, texts: [{ language: 'en', title: 'Work trail', body: 'What we record' }] }] }) : json({ versionNo: 1 });
    if (url.includes('/api/cfg/settings/')) return method === 'PUT' ? json({ outcome: url.includes('enabled') ? 'pending' : 'done', id: null, requestId: null }) : json({ setting: { value: answers.setting ?? '' }, layers: [] });
    if (url.includes('/api/hrm/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-101' }, { id: 'e2', employeeNo: 'E-102' }] });
    return json({ items: [] });
  });
}

async function choose(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /Employee/ }));
  await user.click(await screen.findByRole('option', { name: 'E-101 · Sana Stop (accepted)' }));
}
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
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('A second person must approve it in the approvals screen.')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]!.body).toEqual({ companyId: COMPANY, targetKind: 'employees', employmentIds: ['e2'], validFrom: '2027-03-11', validTo: '2027-05-01', reason: 'Meter round' });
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
