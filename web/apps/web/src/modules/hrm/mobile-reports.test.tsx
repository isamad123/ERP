// The mobile application reports for administrators (slice S1.69d; FR-HRM-RPT-07): the report and its window are asked of the server, the answer's summary and rows are shown with words for every
// column, the server's refusal of a window is shown in words, the export is of exactly the window shown, and a person without the permission is told so and nothing is asked. English and Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import MobileReportsScreen from './mobile-reports';
import { json, sent, serve, shell, showAt } from './hr-test-support';

const PERMS = ['hrm.reports.mobile.read', 'itg.exports.run'];
const DEVICES = { code: 'devices', columns: ['platform', 'appVersion', 'trustState', 'devices', 'activeInWindow', 'lastSeenAt', 'wipeUnconfirmed', 'riskFlagged'], from: '2026-11-20', to: '2026-12-19',
  items: [{ platform: 'android', appVersion: '1.4.0', trustState: 'trusted', devices: 7, activeInWindow: 5, lastSeenAt: '2026-12-18T08:00:00.0000000Z', wipeUnconfirmed: 0, riskFlagged: 1 }], more: false, next: null, total: 1,
  summary: { devices: 7, activeInWindow: 5, revoked: 0, wipeUnconfirmed: 0 } };

function reports(answer: (url: string) => Response = () => json(DEVICES)) {
  serve((_m, url) => {
    if (url.includes('/api/hrm/mobile-reports/')) return answer(url);
    if (url.includes('/api/itg/exports/check')) return json({ sensitiveClasses: [], reasonRequired: false, needsApproval: false, approvalOn: false, rows: 1, rowsCapped: false });
    return json({});
  });
}
const open = (permissions = PERMS, locale: 'en' | 'ur' = 'en') => showAt('/people/mobile-reports', <MobileReportsScreen />, shell(permissions), locale);
const lastRun = () => [...sent].reverse().find((c) => c.url.includes('/api/hrm/mobile-reports/'))!;

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('Mobile application reports', () => {
  it('FR-HRM-RPT-07 shows the summary and the rows of the chosen report with a word for every column, and asks only for counts', async () => {
    reports();
    open();
    const table = await screen.findByRole('table');
    expect(within(table).getByText('App version')).toBeTruthy();
    expect(within(table).getByText('1.4.0')).toBeTruthy();
    expect(screen.getByLabelText('Summary').textContent).toContain('Phones');
    expect(lastRun().url).toContain('/api/hrm/mobile-reports/devices?');
    expect(lastRun().url).toContain('limit=100');
    for (const raw of ['appVersion', 'trustState', 'mobRep.']) expect(document.body.textContent).not.toContain(raw);
  });

  it('FR-HRM-RPT-07 the server’s refusal of a window is shown in words and a retry is offered', async () => {
    reports(() => json({ title: 'errors.validation', status: 400, errors: { to: ['errors.hrm.report.range_too_long'] } }, 400));
    open();
    expect(await screen.findByText('The period may be at most 92 days.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Try again' })).toBeTruthy();
  });

  it('FR-HRM-RPT-07 a person without the permission is told so and nothing is asked', () => {
    reports();
    open([]);
    expect(screen.getByText('You may not see the mobile application reports.')).toBeTruthy();
    expect(sent.length).toBe(0);
  });

  it('FR-HRM-RPT-07 the screen reads in Urdu', async () => {
    reports();
    open(PERMS, 'ur');
    const table = await screen.findByRole('table');
    expect(within(table).getByText('ایپ ورژن')).toBeTruthy();
  });
});
