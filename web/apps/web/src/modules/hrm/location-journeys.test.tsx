// Field journeys (slice S1.81a, CR-199 Part A; R-1915 to R-1922): the stops of an assigned person's day in time order with site, task and verdict and no position for a viewer without the evidence
// permission; the acceptable use and the purpose before a position; nobody assigned, no permission; HR's assignments with the check before saving, the second person, the refusal of oneself, a
// change and an end; Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import FieldJourneysScreen from './location-journeys';
import type { Journey, JourneyAssignment, JourneyStop } from '../../api/location-journeys';
import { COMPANY, SITE, USE, json, posts, problem, sent, serve, shell, show } from './location-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const READ = ['hrm.field_journeys.read'];
const HR = [...READ, 'hrm.field_journeys.manage', 'hrm.location_evidence.read'];
const PERSON = { employmentId: 'e1', employeeNo: 'E-101', name: 'Sana Stop' };

const stop = (extra: Partial<JourneyStop> = {}): JourneyStop => ({
  eventId: 'v1', kind: 'punch', event: 'in', workDate: '2027-03-10', capturedAt: '2027-03-10T04:05:00Z', result: 'inside', siteId: 's1', syncedLater: false, taskNo: null, taskTitle: null,
  distanceM: null, latitude: null, longitude: null, accuracyM: null, cell: null, ...extra,
});
const journey = (extra: Partial<Journey> = {}): Journey => ({
  employmentId: 'e1', employeeNo: 'E-101', from: '2027-03-10', to: '2027-03-10', precision: 'site', evidence: false, truncated: false, days: [{ date: '2027-03-10', assigned: true }], sites: [SITE],
  map: { tileUrl: null, attribution: null },
  stops: [stop(), stop({ eventId: 'v2', kind: 'task', event: 'start', taskNo: 'TSK-7', taskTitle: 'Read the meter' }), stop({ eventId: 'v3', event: 'out', result: 'outside' })], ...extra,
});
const assignment = (extra: Partial<JourneyAssignment> = {}): JourneyAssignment => ({
  id: 'j1', seriesId: 'j1', versionNo: 1, targetKind: 'employees', employmentIds: ['e1'], rule: null, ruleWords: [], orgUnitId: null, unitName: null, includeSubUnits: false, peopleCount: 1, note: 'Meter readers',
  validFrom: '2027-03-01', validTo: null, state: 'active', current: true, changeWaiting: false, rowVersion: 3, ...extra,
});

function server(answers: { people?: unknown[]; journey?: (url: string) => Response; assignments?: JourneyAssignment[]; preview?: object; save?: Response; end?: Response } = {}) {
  serve((method, url) => {
    if (url.includes('/journeys/people')) { const people = answers.people ?? [PERSON]; return json({ date: '2027-03-10', total: people.length, people }); }
    if (url.includes('/journeys?')) return answers.journey?.(url) ?? json(journey());
    if (url.endsWith('/journey-assignments/preview')) return json({ total: 1, notShown: 0, includesYou: false, needsSecondPerson: false, people: [PERSON], ...answers.preview });
    if (method === 'POST' && url.endsWith('/end')) return answers.end ?? json({ state: 'active' });
    if (method === 'POST' && url.includes('/journey-assignments')) return answers.save ?? json({ id: 'j2' }, 201);
    if (url.includes('/journey-assignments')) return json({ today: '2027-03-10', approvalAbove: null, truncated: false, items: answers.assignments ?? [], people: [PERSON] });
    if (url.includes('/location-use/acknowledge')) return json({ version: 1, acknowledged: true }, 201);
    if (url.includes('/location-use')) return json(USE);
    if (url.includes('/api/hrm/employments')) return json({ items: [{ id: 'e1', employeeNo: 'E-101' }, { id: 'e2', employeeNo: 'E-102' }] });
    return json({ items: [] });
  });
}

async function choosePerson(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: /Employee/ }));
  await user.click(await screen.findByRole('option', { name: 'E-101 · Sana Stop' }));
}

async function openAssignments(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('tab', { name: 'Who has journeys' }));
}

describe('Field journeys', () => {
  it('CR_199_R_1919 shows a manager the stops in order with site, task and verdict, no position and no way to ask for one', async () => {
    server();
    show(<FieldJourneysScreen />, shell(READ), '/time/journeys');
    await choosePerson(userEvent.setup());
    const table = await screen.findByRole('table', { name: /Stops of E-101/ });
    const rows = within(table).getAllByRole('row').slice(1).map((r) => r.textContent);
    expect(rows).toHaveLength(3);
    expect(rows[0]).toMatch(/In.*Karachi factory.*Inside/);
    expect(rows[1]).toMatch(/Task started.*TSK-7 · Read the meter/);
    expect(rows[2]).toMatch(/Out.*Outside/);
    expect(within(table).queryByRole('columnheader', { name: 'Position' })).toBeNull();
    expect(screen.queryByRole('radiogroup')).toBeNull();
    expect(screen.queryByRole('tab')).toBeNull();
    expect(screen.getByText('Each stop is a separate moment. Nothing is recorded between stops.')).toBeTruthy();
    expect(sent.find((c) => c.url.includes('/journeys?'))?.url).toBe('/api/hrm/attendance/journeys?employmentId=e1&date=2027-03-10');
  });

  it('FR_HRM_ROL_03 S1.81c offers the map cell but no exact position to a role that hides restricted fields', async () => {
    server({ journey: () => json(journey({ precision: 'grid', evidence: true, exact: false })) });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    await choosePerson(userEvent.setup());
    const choice = await screen.findByRole('radiogroup', { name: 'Show positions' });
    expect(within(choice).getAllByRole('radio')).toHaveLength(2);
    expect(within(choice).queryByRole('radio', { name: 'Exact position' })).toBeNull();
  });

  it('CR_199_R_1920 asks for the acceptable use and the purpose before a position, and shows the map cell after', async () => {
    let acknowledged = false;
    server({ journey: (url) => {
      if (!acknowledged) { acknowledged = true; return problem('errors.hrm.location.use_not_acknowledged', 409); }
      return url.includes('purpose=') ? json(journey({ precision: 'grid', evidence: true, stops: [stop({ latitude: 24.86, longitude: 67.01, cell: '24.86,67.01', distanceM: 4 })] }))
        : problem('errors.data.invalid_request', 400, { purpose: ['errors.hrm.location.purpose_required'] });
    } });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await choosePerson(user);
    await user.click(await screen.findByRole('button', { name: 'I have read this and will follow it' }));
    await user.type(await screen.findByRole('textbox', { name: /^Reason/ }), 'Complaint 214');
    await user.click(screen.getByRole('button', { name: 'Continue' }));
    expect(await screen.findByText('24.86,67.01')).toBeTruthy();
    expect(sent.some((c) => c.url.includes('purpose=Complaint%20214'))).toBe(true);
  });

  it('CR_199 says when nobody was assigned, when a day has no stops, and when the page is not for this person', async () => {
    server({ people: [] });
    show(<FieldJourneysScreen />, shell(READ), '/time/journeys');
    expect(await screen.findByText('Nobody had a field journey on this day')).toBeTruthy();
    cleanup();
    server({ journey: () => json(journey({ stops: [] })) });
    show(<FieldJourneysScreen />, shell(READ), '/time/journeys');
    await choosePerson(userEvent.setup());
    expect(await screen.findByText('No stops on this day')).toBeTruthy();
    cleanup();
    show(<FieldJourneysScreen />, shell(['hrm.location_map.read']), '/time/journeys');
    expect(screen.getByText('You may not see field journeys.')).toBeTruthy();
  });

  it('CR_199_R_1918 checks who an assignment covers before it is saved and says that it waits for a second person', async () => {
    server({ preview: { needsSecondPerson: true }, save: json({ status: 'pending', requestId: 'r1' }, 202) });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    expect(await screen.findByText(/Every assignment waits for a second person/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'New assignment' }));
    const dialog = await screen.findByRole('dialog', { name: 'New assignment' });
    await user.type(within(dialog).getByRole('textbox', { name: /Employee numbers/ }), 'E-999');
    expect(await within(dialog).findByText('No current employee has this number. (E-999)')).toBeTruthy();
    await user.clear(within(dialog).getByRole('textbox', { name: /Employee numbers/ }));
    await user.type(within(dialog).getByRole('textbox', { name: /Employee numbers/ }), 'e-101');
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true); // first the check
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('Covers 1 person on the first day')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText('Sent. It starts once a second person has approved it.')).toBeTruthy();
    expect(posts().at(-1)).toMatchObject({ url: '/api/hrm/attendance/journey-assignments', body: { companyId: COMPANY, targetKind: 'employees', employmentIds: ['e1'], validFrom: '2027-03-11', validTo: null } });
  });

  it('CR_199_R_1917 does not let a person save an assignment that covers them', async () => {
    server({ preview: { includesYou: true } });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    await user.click(await screen.findByRole('button', { name: 'New assignment' }));
    const dialog = await screen.findByRole('dialog', { name: 'New assignment' });
    await waitFor(() => expect(sent.some((c) => c.url.includes('/api/hrm/employments'))).toBe(true));
    await user.type(within(dialog).getByRole('textbox', { name: /Employee numbers/ }), 'E-101');
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText(/You are one of them/)).toBeTruthy();
    expect((within(dialog).getByRole('button', { name: 'Save' }) as HTMLButtonElement).disabled).toBe(true);
  });

  it('CR_199_R_1916 ends an assignment with the day after its last day and shows a refusal in the server\'s words', async () => {
    server({ assignments: [assignment(), assignment({ id: 'j0', state: 'ended', current: false, validTo: '2027-03-05' })], end: problem('errors.data.invalid_request', 400, { validTo: ['errors.hrm.field_journey.too_early'] }) });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    const table = await screen.findByRole('table', { name: 'Who has journeys' });
    expect(within(table).getAllByText('E-101 · Sana Stop')).toHaveLength(2);
    expect(within(table).getAllByRole('button', { name: 'End after today' })).toHaveLength(1); // only the version in hand
    await user.click(within(table).getByRole('button', { name: 'End after today' }));
    await waitFor(() => expect(posts().at(-1)).toMatchObject({ url: '/api/hrm/attendance/journey-assignments/j1/end', body: { validTo: '2027-03-11', rowVersion: 3 } }));
    expect(await screen.findByRole('alert')).toBeTruthy();
  });

  it('CR_247_R_3334_R_3335 says how many people the maker would have assigned in all, and who waits since they joined', async () => {
    server({ assignments: [assignment({ waitingPeople: 2, changeWaiting: true })], preview: { needsSecondPerson: true, inAll: 7 } });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    const table = await screen.findByRole('table', { name: 'Who has journeys' });
    expect(within(table).getByText(/2 people who joined since wait for a second person/)).toBeTruthy();
    await user.click(within(table).getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change' });
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    expect(await within(dialog).findByText('With your other assignments you would have assigned 7 people.')).toBeTruthy();
  });

  it('CR_199_R_1995 M3 shows what a rule says in the list and opens the change with its conditions', async () => {
    const rule = { conditions: [{ attribute: 'employee_type', operator: 'in', values: ['contract', 'permanent'] }] };
    server({ assignments: [assignment({ targetKind: 'rule', employmentIds: [], rule, ruleWords: [{ label: 'hrm.field_journey.rule.employee_type.in', names: { en: 'Contract, Permanent' } }] })] });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    const table = await screen.findByRole('table', { name: 'Who has journeys' });
    expect(within(table).getByRole('rowheader').textContent).toContain('Contract, Permanent');
    await user.click(within(table).getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change' });
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts().at(-1)).toMatchObject({ url: '/api/hrm/attendance/journey-assignments/j1/change', body: { targetKind: 'rule', rule, rowVersion: 3 } }));
  });

  it('CR_199_R_1995 L1 keeps the people of an assignment the list did not name and says how many there are', async () => {
    server({ assignments: [assignment({ employmentIds: ['e1', 'e7', 'e8'], peopleCount: 3 })] });
    show(<FieldJourneysScreen />, shell(HR), '/time/journeys');
    const user = userEvent.setup();
    await openAssignments(user);
    await user.click(within(await screen.findByRole('table', { name: 'Who has journeys' })).getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change' });
    expect(within(dialog).getByText(/2 more people are in this assignment/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Check who this covers' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts().at(-1)).toMatchObject({ url: '/api/hrm/attendance/journey-assignments/j1/change', body: { targetKind: 'employees', employmentIds: ['e1', 'e7', 'e8'] } }));
  });

  it('CR_199 reads in Urdu', async () => {
    server();
    show(<FieldJourneysScreen />, shell(READ), '/time/journeys', 'ur');
    expect(await screen.findByRole('heading', { name: 'فیلڈ سفر' })).toBeTruthy();
  });
});
