// The person's own work trail (slice S1.81d, CR-199 Part B; R-1936, R-1949): why they are or are not recorded, the notice with who sees it, accept, decline and
// withdraw, their own day with its gaps, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import MyTrailsScreen from './my-trails';
import type { MyTrail } from '../../api/trails';
import { COMPANY, json, posts, serve, shell, show } from './expense-test-kit';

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

  it('CR_199 asks nothing without the right to record attendance, and reads in Urdu', async () => {
    server(mine());
    show(<MyTrailsScreen />, shell([]), '/me/trails', 'ur');
    expect(await screen.findByText('آپ کو کام کے راستوں تک رسائی نہیں۔')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });
});
