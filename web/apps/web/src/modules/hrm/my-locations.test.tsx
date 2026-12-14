// My punch locations (slice S1.64c; FR-HRM-ATT-63, -79, OFF-08): the person's own phone punches with the verdict, their own kept position and "sent later"; their location
// exceptions with the state of each review; a review sent back is answered with a new reason; empty, error and denied states.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import MyLocationsScreen from './my-locations';
import { json, ownException, ownLocation, posts, problem, sent, serve, shell, show } from './location-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const PUNCH = ['hrm.attendance.punch'];

describe('My punch locations', () => {
  it('FR_HRM_ATT_79_OFF_08 lists my punches with the verdict, my own position and when a punch sent later arrived', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/my-locations')) return json({ employmentId: 'e1', from: '2027-03-01', to: '2027-03-10', items: [ownLocation(), ownLocation({ eventId: 'ev2', position: null, syncedLater: false, result: 'inside', exception: null, distanceM: 0 })] });
      return json({ employmentId: 'e1', items: [] });
    });
    show(<MyLocationsScreen />, shell(PUNCH), '/me/locations');
    const table = await screen.findByRole('table', { name: 'My phone punches' });
    expect(within(table).getByText('Outside the site')).toBeTruthy();
    expect(within(table).getByText('Inside the site')).toBeTruthy();
    expect(within(table).getByText(/24\.865000, 67\.015000/)).toBeTruthy();
    expect(within(table).getByText('Not kept')).toBeTruthy();
    expect(within(table).getByText(/^Yes, received/)).toBeTruthy();
    expect(screen.getByText('You have no location exceptions.')).toBeTruthy();
    expect(sent.every((c) => !c.url.includes('employmentId'))).toBe(true);
  });

  it('FR_HRM_ATT_63 answers a review sent back with a new reason', async () => {
    serve((_method, url) => {
      if (url.includes('/location-exceptions/x1/resubmit')) return json({ id: 'x1', status: 'open', reviewStatus: 'running', rowVersion: 5 }, 202);
      if (url.startsWith('/api/hrm/attendance/my-location-exceptions')) return json({ employmentId: 'e1', items: [ownException(), ownException({ id: 'x2', reviewStatus: 'running' })] });
      return json({ employmentId: 'e1', from: '2027-03-01', to: '2027-03-10', items: [] });
    });
    show(<MyLocationsScreen />, shell(PUNCH), '/me/locations');
    const table = await screen.findByRole('table', { name: 'My location exceptions' });
    expect(within(table).getByText('Sent back to you')).toBeTruthy();
    expect(within(table).getByText('Under review')).toBeTruthy();
    expect(within(table).getAllByRole('button', { name: 'Answer' })).toHaveLength(1);
    const user = userEvent.setup();
    await user.click(within(table).getByRole('button', { name: 'Answer' }));
    const dialog = await screen.findByRole('dialog', { name: 'Answer the review' });
    const reason = within(dialog).getByRole('textbox', { name: /Employee's reason/ });
    await user.clear(reason);
    await user.type(reason, 'The main gate was closed for repairs');
    await user.click(within(dialog).getByRole('button', { name: 'Send' }));
    expect(await screen.findByText('Your answer was sent to the reviewer.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/attendance/location-exceptions/x1/resubmit', body: { reason: 'The main gate was closed for repairs', rowVersion: 4 } });
  });

  it('FR_HRM_ATT_79 shows the empty, error and denied states', async () => {
    serve((_method, url) => (url.startsWith('/api/hrm/attendance/my-locations') ? problem('errors.data.boom', 500) : json({ employmentId: 'e1', items: [] })));
    show(<MyLocationsScreen />, shell(PUNCH), '/me/locations');
    expect(await screen.findByText('Your punches could not be loaded')).toBeTruthy();
    cleanup();

    serve((_method, url) => (url.startsWith('/api/hrm/attendance/my-locations') ? json({ employmentId: 'e1', from: '2027-03-01', to: '2027-03-10', items: [] }) : json({ employmentId: 'e1', items: [] })));
    show(<MyLocationsScreen />, shell(PUNCH), '/me/locations');
    expect(await screen.findByText('No phone punches')).toBeTruthy();
    cleanup();

    serve(() => json({}));
    show(<MyLocationsScreen />, shell([]), '/me/locations');
    expect(screen.getByText('You do not punch attendance, so there is nothing to show.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});
