// Attendance map (slice S1.64c; FR-HRM-ATT-67 to -73, ROL-03, WSP-30): positions are shown only after the acceptable use is acknowledged and, when the company asks, a purpose
// is given; a viewer without the evidence permission sees punches by site with no precision switch; the table alternative says the same as the map; each punch's evidence
// opens in a drawer; refusals are shown in words; no permission, no screen; the executive tab follows its own permission.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import SMALL from '../../../../../../tests/WebAnswers/location-summary-small.json';
import userEvent from '@testing-library/user-event';
import LocationMapScreen from './location-map';
import { evidence, json, mapAnswer, point, posts, problem, sent, serve, shell, show, USE } from './location-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const READ = ['hrm.location_map.read'];
const HR = ['hrm.location_map.read', 'hrm.location_evidence.read'];

describe('Attendance map', () => {
  it('FR_HRM_ATT_72_ROL_03 asks for the acceptable use first, then shows the point on the map and in words, and opens its evidence', async () => {
    let acknowledged = false;
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-use/acknowledge')) { acknowledged = true; return json({ version: 1, acknowledged: true }, 201); }
      if (url.startsWith('/api/hrm/attendance/location-use')) return json(USE);
      if (url.startsWith('/api/hrm/attendance/location-map')) return acknowledged ? json(mapAnswer()) : problem('errors.hrm.location.use_not_acknowledged', 409);
      if (url.startsWith('/api/hrm/attendance/location-evidence/ev1')) return json(evidence());
      return json({ items: [] });
    });
    show(<LocationMapScreen />, shell(HR), '/time/map');
    const dialog = await screen.findByRole('dialog', { name: 'Before you see positions' });
    expect(await within(dialog).findByText('Acceptable use of punch locations')).toBeTruthy();
    expect(within(dialog).getByText(/Look at them only to review attendance/)).toBeTruthy();
    const user = userEvent.setup();
    await user.click(within(dialog).getByRole('button', { name: 'I have read this and will follow it' }));
    expect(posts()[0]!.body).toEqual({ version: 1, language: 'en' });
    expect(await screen.findByRole('img', { name: /Map of phone punches/ })).toBeTruthy();
    expect(document.querySelectorAll('svg image')).toHaveLength(0); // no tile address: nothing fetched from another host
    const table = screen.getByRole('table', { name: 'Punches in words' });
    expect(within(table).getByText('E-101')).toBeTruthy();
    expect(within(table).getByText('Outside the site')).toBeTruthy();
    expect(within(table).getByText('Karachi factory')).toBeTruthy();
    expect(within(table).getByText('24.86,67.01')).toBeTruthy();
    expect(within(table).getByText('420 m')).toBeTruthy();
    expect(screen.getByRole('radiogroup', { name: 'Show positions' })).toBeTruthy();
    await user.click(within(table).getByRole('button', { name: 'Evidence of E-101' }));
    const drawer = await screen.findByRole('dialog', { name: 'Evidence of a phone punch' });
    expect(await within(drawer).findByText('Gate 2 was closed')).toBeTruthy();
    expect(within(drawer).getByText("The phone's clock differs from the server's")).toBeTruthy();
    expect(within(drawer).getByText('Not kept')).toBeTruthy();
    expect(within(drawer).getByText('B: at a site, others reviewed')).toBeTruthy();
  });

  it('FR_HRM_ATT_72 asks for the purpose when the company requires one and sends it with the request', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-map')) {
        return url.includes('purpose=') ? json(mapAnswer()) : problem('errors.validation', 400, { purpose: ['errors.hrm.location.purpose_required'] });
      }
      return json({ items: [] });
    });
    show(<LocationMapScreen />, shell(HR), '/time/map');
    const dialog = await screen.findByRole('dialog', { name: 'Why are you looking?' });
    const user = userEvent.setup();
    await user.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Review of exception X1');
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));
    expect(await screen.findByRole('table', { name: 'Punches in words' })).toBeTruthy();
    expect(sent.some((c) => c.url.includes('purpose=Review%20of%20exception%20X1'))).toBe(true);
  });

  it('FR_HRM_ATT_67_70 shows punches by site without positions and without the precision switch to a viewer without the evidence right', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-map')) {
        return json(mapAnswer({ precision: 'site', evidence: false, points: [{ ...mapAnswer().points[0]!, latitude: null, longitude: null, distanceM: null, cell: null }] }));
      }
      return json({ items: [] });
    });
    show(<LocationMapScreen />, shell(READ), '/time/map');
    const table = await screen.findByRole('table', { name: 'Punches in words' });
    expect(within(table).getByText('Outside the site')).toBeTruthy();
    expect(within(table).queryByRole('button', { name: /Evidence/ })).toBeNull();
    expect(within(table).queryByText('Distance from the site')).toBeNull();
    expect(screen.queryByRole('radiogroup', { name: 'Show positions' })).toBeNull();
    expect(screen.getByText('You see punches by site only; positions are not shown to you.')).toBeTruthy();
    // The point is placed at its site's centre: the map's own table lists the site and the punch together there.
    const words = screen.getByRole('table', { name: 'Sites and punches on the map in words' });
    expect(within(words).getByText('2 points close together')).toBeTruthy();
    expect(within(words).getAllByText(/24\.860700, 67\.001100/).length).toBeGreaterThan(0);
    expect(sent.find((c) => c.url.startsWith('/api/hrm/attendance/location-map'))!.url).not.toContain('precision=');
  });

  it('FR_HRM_ROL_03 S1.81c offers no exact position, and says nothing about a missing one, to a role that hides restricted fields', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-map')) return json(mapAnswer({ exact: false }));
      if (url.startsWith('/api/hrm/attendance/location-evidence/ev1')) return json(evidence({ position: null, positionHidden: true, cell: '24.86,67.01' }));
      return json({ items: [] });
    });
    show(<LocationMapScreen />, shell(HR), '/time/map');
    const table = await screen.findByRole('table', { name: 'Punches in words' });
    const choice = screen.getByRole('radiogroup', { name: 'Show positions' });
    expect(within(choice).getAllByRole('radio')).toHaveLength(2);
    expect(within(choice).queryByRole('radio', { name: 'Exact position' })).toBeNull();
    await userEvent.setup().click(within(table).getByRole('button', { name: 'Evidence of E-101' }));
    const drawer = await screen.findByRole('dialog', { name: 'Evidence of a phone punch' });
    expect(await within(drawer).findByText('24.86,67.01')).toBeTruthy();
    expect(within(drawer).queryByText('Position')).toBeNull();
    expect(within(drawer).queryByText('Not kept')).toBeNull();
  });

  it('G25 FR_HRM_ATT_70 says that a punch was at the place of a field duty and does not count it as outside', async () => {
    serve((_method, url) => (url.startsWith('/api/hrm/attendance/location-map') ? json(mapAnswer({ points: [point({ atFieldDuty: true, exception: null })], counts: { points: 1, people: 1, inside: 0, outside: 0, atFieldDuty: 1, exceptions: 0, openExceptions: 0, syncedLater: 0 } })) : json({ items: [] })));
    show(<LocationMapScreen />, shell(READ), '/time/map');
    expect(await screen.findByText('At the place of the field duty')).toBeTruthy();
    expect(screen.queryByText('Outside the site')).toBeNull();
    expect(screen.getByText('At field duty').parentElement?.textContent).toBe('At field duty1');
  });

  it('FR_HRM_ATT_69 shows the empty state, a refusal in words and the denied state', async () => {
    serve((_method, url) => (url.startsWith('/api/hrm/attendance/location-map') ? json(mapAnswer({ points: [], counts: { points: 0, people: 0, inside: 0, outside: 0, atFieldDuty: 0, exceptions: 0, openExceptions: 0, syncedLater: 0 } })) : json({ items: [] })));
    show(<LocationMapScreen />, shell(READ), '/time/map');
    expect(await screen.findByText('No phone punches')).toBeTruthy();
    cleanup();

    serve((_method, url) => (url.startsWith('/api/hrm/attendance/location-map') ? problem('errors.validation', 400, { to: ['errors.hrm.location.map.range_too_long'] }) : json({ items: [] })));
    show(<LocationMapScreen />, shell(READ), '/time/map');
    expect(await screen.findByText('Choose a period of at most 31 days.')).toBeTruthy();
    cleanup();

    serve(() => json({}));
    show(<LocationMapScreen />, shell(['hrm.attendance_exceptions.read']), '/time/map');
    expect(screen.getByText('You do not have access to the attendance map.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });

  it('WSP_30 offers the company summary only with the executive permission and shows a switched-off company in words', async () => {
    serve((_method, url) => {
      if (url.startsWith('/api/hrm/attendance/location-map/summary')) return problem('errors.hrm.location.executive_off', 403);
      if (url.startsWith('/api/hrm/attendance/location-map')) return json(mapAnswer({ evidence: false, precision: 'site' }));
      return json({ items: [] });
    });
    show(<LocationMapScreen />, shell(READ), '/time/map');
    await screen.findByRole('table', { name: 'Punches in words' });
    expect(screen.queryByRole('tab', { name: 'Company summary' })).toBeNull();
    cleanup();

    show(<LocationMapScreen />, shell([...READ, 'hrm.location_map.executive']), '/time/map');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('tab', { name: 'Company summary' }));
    expect(await screen.findByText('The company-wide count per site is switched off for your organisation.')).toBeTruthy();
  });

  it('G35 opens with the right for senior management alone: counts for each place, and none for a place with too few people (B171)', async () => {
    serve((_m, url) => json(url.includes('/location-map/summary') ? SMALL : { items: [] }));
    show(<LocationMapScreen />, shell(['hrm.location_map.executive']), '/time/map');
    expect(await screen.findByText('Factory')).toBeTruthy();
    expect(screen.getByText('Too few people to show a count')).toBeTruthy();
    expect(sent.every((c) => c.url.includes('/location-map/summary'))).toBe(true);
    expect(screen.queryByRole('tab')).toBeNull();
  });
});
