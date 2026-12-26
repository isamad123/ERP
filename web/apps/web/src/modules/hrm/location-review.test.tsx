// Location exceptions in the exception queue and the location counts of the live dashboard (slice S1.64c; FR-HRM-ATT-56, -59, -61, -68, OFF-08; R-984): a location exception
// shows its distance, severity and review route; the evidence opens for holders of the evidence right only; HR accepts an open one, and a refusal (its review still runs)
// is shown in the server's words; the dashboard's three location counts open the people behind them.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import ExceptionsScreen from './exceptions';
import DashboardScreen from './dashboard';
import { COMPANY, evidence, json, posts, problem, serve, shell, show } from './location-test-kit';
import { DASHBOARD, PERSON, orgAnswer } from './live-test-support';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const ROW = {
  id: 'x1', companyId: COMPANY, employmentId: 'e1', employeeNo: 'E-101', workDate: '2027-03-10', kind: 'outside_fence', status: 'open', attendanceDayId: null, createdAt: '2027-03-10T04:05:00Z',
  ageDays: 2, rowVersion: 3, eventId: 'ev1', severity: 'high', review: 'hr', distanceM: 1250.5, instanceId: null,
};
const QUEUE = { status: 'open', items: [ROW], more: false, groups: { byKind: [], bySite: [] }, unmapped: null };

describe('Location exceptions and counts', () => {
  it('FR_HRM_ATT_61 shows the distance, severity and review route, and opens the evidence for the evidence right', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-evidence/ev1')) return json(evidence({ position: { latitude: 24.865, longitude: 67.015, accuracyM: 12 } }));
      return json(QUEUE);
    });
    show(<ExceptionsScreen />, shell(['hrm.attendance_exceptions.read', 'hrm.location_evidence.read']), '/time/exceptions');
    const table = await screen.findByRole('table');
    expect(within(table).getByText('Punch outside the site boundary')).toBeTruthy();
    expect(within(table).getByText('1,251 m')).toBeTruthy();
    expect(within(table).getByText('High')).toBeTruthy();
    expect(within(table).getByText('HR')).toBeTruthy();
    expect(within(table).queryByRole('button', { name: 'Accept' })).toBeNull();
    const user = userEvent.setup();
    await user.click(within(table).getByRole('button', { name: 'Evidence of E-101' }));
    const drawer = await screen.findByRole('dialog', { name: 'Evidence of a phone punch' });
    expect(await within(drawer).findByText(/24\.865000, 67\.015000/)).toBeTruthy();
    cleanup();

    serve(() => json(QUEUE));
    show(<ExceptionsScreen />, shell(['hrm.attendance_exceptions.read']), '/time/exceptions');
    const plain = await screen.findByRole('table');
    expect(within(plain).queryByRole('button', { name: /Evidence/ })).toBeNull();
    cleanup();

    // R-2284: the server keeps the metres to readers of the evidence; everybody else sees how far in words.
    serve(() => json({ ...QUEUE, items: [{ ...ROW, distanceM: null, distanceBand: 'high' }] }));
    show(<ExceptionsScreen />, shell(['hrm.attendance_exceptions.read']), '/time/exceptions');
    const banded = await screen.findByRole('table');
    expect(within(banded).getByText('Large')).toBeTruthy();
    expect(within(banded).queryByText(/ m$/)).toBeNull();
  });

  it('FR_HRM_ATT_59 HR accepts an open location exception and sees a refusal in the server words', async () => {
    let refuse = true;
    serve((method, url) => {
      if (method === 'POST' && url.includes('/location-exceptions/x1/decide')) {
        if (refuse) { refuse = false; return problem('errors.hrm.location.review_running', 409); }
        return json({ id: 'x1', status: 'accepted', decidedAt: '2027-03-12T05:00:00Z', rowVersion: 4 });
      }
      return json(QUEUE);
    });
    show(<ExceptionsScreen />, shell(['hrm.attendance_exceptions.read', 'hrm.attendance_exceptions.decide']), '/time/exceptions');
    const table = await screen.findByRole('table');
    const user = userEvent.setup();
    await user.click(within(table).getByRole('button', { name: 'Accept' }));
    expect(await screen.findByText("This exception's review is still running; it is decided in the reviewer's task.")).toBeTruthy();
    await user.click(within(table).getByRole('button', { name: 'Accept' }));
    expect(await screen.findByText('The exception was accepted.')).toBeTruthy();
    expect(posts().map((c) => c.body)).toEqual([{ decision: 'accept', rowVersion: 3 }, { decision: 'accept', rowVersion: 3 }]);
  });

  it('FR_HRM_ATT_68_OFF_08 the dashboard shows the remote, field-duty and sent-later counts and opens the people behind one', async () => {
    serve((_method, url) => {
      const org = orgAnswer(url);
      if (org) return org;
      if (url.includes('/dashboard/location-people')) return json({ flag: 'synced_later', total: 1, more: false, items: [{ ...PERSON, remote: false, fieldDuty: false, syncedLater: true }] });
      if (url.includes('/attendance/dashboard')) return json({ ...DASHBOARD, totals: { ...DASHBOARD.totals, remote: 3, fieldDuty: 2, syncedLater: 1 } });
      return json({});
    });
    show(<DashboardScreen />, shell(['hrm.attendance_dashboard.read']));
    const group = await screen.findByRole('group', { name: 'Phone punches today' });
    expect(within(group).getByRole('button', { name: /^3\s*Remote$/ })).toBeTruthy();
    expect(within(group).getByRole('button', { name: /^2\s*Field duty$/ })).toBeTruthy();
    await userEvent.click(within(group).getByRole('button', { name: /^1\s*Sent later$/ }));
    expect(await screen.findByRole('heading', { name: 'People: Sent later' })).toBeTruthy();
    expect(await screen.findByText('Amna Khan')).toBeTruthy();
    expect(screen.getAllByText('Sent later').length).toBeGreaterThan(1);
  });
});
