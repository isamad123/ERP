// The person's own work trail (slice S1.81d, CR-199 Part B; R-1936, R-1949): why they are or are not recorded, the notice with who sees it, accept, decline and
// withdraw, their own day with its gaps, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient } from '@tanstack/react-query';
import MyTrailsScreen from './my-trails';
import type { MyTrail } from '../../api/trails';
import { COMPANY, json, posts, problem, serve, shell, show } from './expense-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const mine = (extra: Partial<MyTrail> = {}): MyTrail => ({
  employmentId: 'e1', companyId: COMPANY, recorded: false, why: 'not_answered', assigned: true, assignedUntil: '2027-03-31',
  notice: { versionNo: 2, language: 'en', title: 'Your work trail', body: 'We record your way during work.', whoSees: { en: 'Your direct manager (role: Line Manager) can see where you were.', ur: 'آپ کا مینیجر دیکھ سکتا ہے۔' }, publishedAt: '2027-03-01T05:00:00Z' },
  viewers: [], decision: null, decidedAt: null, rules: { sampleIntervalMinutes: 5, minMovementM: 50, accuracyCeilingM: 40, retentionDays: 60, batteryFloorPercent: null, pauseAllowed: true, pausesPerDay: 2, pauseMaxMinutes: 15 }, session: null, ...extra,
});

function server(data: MyTrail) {
  serve((method, url) => {
    if (url.includes('/trails/my/day')) return json({ employmentId: 'e1', date: '2027-03-10', map: { tileUrl: null, attribution: null }, sessions: [] });
    if (method === 'POST') return json({ decision: 'accepted' }, 201);
    if (url.includes('/trails/my')) return json(data);
    return json({ items: [] });
  });
}

describe('My work trail', () => {
  it('CR_199_R_1936 shows why nothing is recorded, the notice with who sees it, and records the answer to the version shown', async () => {
    server(mine());
    const user = userEvent.setup();
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails');
    expect(await screen.findByText('Nothing is recorded until you accept the current notice.')).toBeTruthy();
    expect(screen.getByRole('heading', { name: 'Who sees this' })).toBeTruthy();
    expect(screen.getByText(/direct manager \(role: Line Manager\)/)).toBeTruthy();
    expect(await screen.findByText('No trail to show for these days')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Accept' }));
    await waitFor(() => expect(posts()[0]!.body).toEqual({ companyId: COMPANY, versionNo: 2, language: 'en', decision: 'accepted' }));
  });

  it('CR_199_R_1936 offers only to withdraw once accepted, and asks first', async () => {
    server(mine({ decision: 'accepted', decidedAt: '2027-03-02T05:00:00Z', why: null, recorded: true }));
    const user = userEvent.setup();
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails');
    await user.click(await screen.findByRole('button', { name: 'Withdraw my agreement' }));
    expect(screen.queryByRole('button', { name: 'Accept' })).toBeNull();
    const dialog = await screen.findByRole('alertdialog');
    await user.click(within(dialog).getByRole('button', { name: 'Withdraw my agreement' }));
    await waitFor(() => expect(posts()[0]!.body).toMatchObject({ decision: 'withdrawn' }));
  });

  it('CR_199_L11 shows no day while one is typed only in part: not today and not another day', async () => {
    server(mine());
    const user = userEvent.setup();
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails');
    expect(await screen.findByText('No trail to show for these days')).toBeTruthy();
    const day = screen.getByRole('group', { name: 'Day' });
    await user.click(within(day).getByRole('spinbutton', { name: /^month,/i }));
    await user.keyboard('02');
    expect(screen.queryByText('No trail to show for these days')).toBeNull();
    await user.click(within(day).getByRole('spinbutton', { name: /^month,/i }));
    await user.keyboard('{Backspace}');
    expect(await screen.findByText('No trail to show for these days')).toBeTruthy();
  });

  it('CR_199_L1_L4 reads the new notice when the one shown was replaced, says who sees the answer, records a decline and keeps buttons off when read-only', async () => {
    let version = 2;
    serve((method, url) => {
      if (url.includes('/trails/my/day')) return json({ employmentId: 'e1', date: '2027-03-10', map: { tileUrl: null, attribution: null }, sessions: [] });
      if (method === 'POST') { if (version === 2) { version = 3; return problem('errors.hrm.trail.notice.not_current', 409); } return json({ decision: 'declined' }, 201); }
      return json(mine({ notice: { ...mine().notice!, versionNo: version, title: `Notice ${version}` } }));
    });
    const user = userEvent.setup();
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails');
    expect(await screen.findByText(/Your manager and HR see your answer as one word/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Accept' }));
    expect(await screen.findByRole('heading', { name: 'Notice 3' })).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Decline' }));
    await waitFor(() => expect(posts().at(-1)!.body).toMatchObject({ versionNo: 3, decision: 'declined' }));
    cleanup();
    server(mine());
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch'], false), '/me/trails');
    expect((await screen.findByRole('button', { name: 'Accept' })).hasAttribute('disabled')).toBe(true);
    expect(screen.getByRole('button', { name: 'Decline' }).hasAttribute('disabled')).toBe(true);
  });

  it('CR_199_L6 keeps the person’s own day nowhere after the page is left', async () => {
    server(mine());
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const page = show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails', 'en', client);
    expect(await screen.findByText('No trail to show for these days')).toBeTruthy();
    page.unmount();
    await waitFor(() => expect(client.getQueryCache().findAll({ queryKey: ['hrm', 'trails', 'my-day'] })).toHaveLength(0));
  });

  it('CR_199_L8 says inside the dialog that a withdrawal failed', async () => {
    serve((method, url) => {
      if (url.includes('/trails/my/day')) return json({ employmentId: 'e1', date: '2027-03-10', map: { tileUrl: null, attribution: null }, sessions: [] });
      if (method === 'POST') return problem('errors.hrm.trail.notice.nothing_to_withdraw', 409);
      return json(mine({ decision: 'accepted', decidedAt: '2027-03-02T05:00:00Z', why: null, recorded: true }));
    });
    const user = userEvent.setup();
    show(<MyTrailsScreen />, shell(['hrm.attendance.punch']), '/me/trails');
    await user.click(await screen.findByRole('button', { name: 'Withdraw my agreement' }));
    const dialog = await screen.findByRole('alertdialog');
    await user.click(within(dialog).getByRole('button', { name: 'Withdraw my agreement' }));
    expect((await within(dialog).findByRole('alert')).textContent).toBeTruthy();
  });

  it('CR_199 asks nothing without the right to record attendance, and reads in Urdu', async () => {
    server(mine());
    show(<MyTrailsScreen />, shell([]), '/me/trails', 'ur');
    expect(await screen.findByText('آپ کو کام کے راستوں تک رسائی نہیں۔')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });
});
