// Attendance sites screen (slice S1.64a; FR-HRM-ATT-23 to -34, FR-KRN-GEO-02): the list shows each site's location, kind and state; a site's page draws its boundaries on
// the shared map (a plain grid with no tile address) with the same in a table; a boundary typed as coordinates is checked and saved as the server says, overlaps are a
// warning, a refusal is shown in the server's words; who the site applies to is previewed; a reader without the fence right sees no coordinates; no permission, no screen.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import SitesScreen, { parseVertices } from './sites';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const COMPANY = '00000000-0000-7000-8000-000000000001';

function shell(permissions: string[]): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const sent: { method: string; url: string; body: unknown }[] = [];

function serve(handler: (method: string, url: string, body: unknown) => Response) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined;
    sent.push({ method: init?.method ?? 'GET', url, body });
    return handler(init?.method ?? 'GET', url, body);
  }));
}

function show(path: string, value: ShellValue) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}><Routes><Route path="/time/sites/*" element={<SitesScreen />} /></Routes></ShellValueProvider>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const SITE = {
  id: 's1', companyId: COMPANY, locationId: 'l1', locationCode: 'KHI-F', locationName: { en: 'Karachi factory' }, kind: 'factory', status: 'active', effectiveFrom: '2027-01-01', effectiveTo: null,
  temporary: false, expiresAt: null, ownerUserIds: [], note: null, endReason: null, workflowInstanceId: null, inForceToday: true, boundaries: 1, createdBy: 'u-me', rowVersion: 2,
};
const FENCE = {
  id: 'f1', siteId: 's1', fenceNo: 1, versionNo: 1, geometry: { shape: 'circle', center: { latitude: 24.8607, longitude: 67.0011 }, radiusM: 150, vertices: [] }, label: 'Gate', source: 'typed',
  validFrom: '2027-01-01', validTo: null, withdrawn: false, inForce: true, canWithdraw: false, rowVersion: 1,
};
const DETAIL = { site: SITE, fences: [FENCE], applicability: [], limits: { minRadiusM: 50, maxRadiusM: null }, map: { tileUrl: null, attribution: null }, today: '2027-03-10' };
const ALL = ['hrm.attendance_sites.read', 'hrm.attendance_sites.manage', 'hrm.geo_fences.read', 'hrm.geo_fences.manage', 'hrm.site_applicability.read', 'hrm.site_applicability.manage'];

describe('Attendance sites', () => {
  it('FR_HRM_ATT_23 lists the sites with their location, kind and state', async () => {
    serve(() => json({ total: 1, items: [SITE] }));
    show('/time/sites', shell(ALL));
    expect(await screen.findByRole('link', { name: 'Karachi factory' })).toBeTruthy();
    expect(screen.getByText('Factory')).toBeTruthy();
    expect(sent[0]!.url).toContain(`companyId=${COMPANY}`);
  });

  it('FR_HRM_ATT_31_32 draws the boundary on a plain grid, checks a typed one with overlaps and saves it', async () => {
    serve((method, url) => {
      if (url.includes('/fences/check')) return json({ valid: true, problems: {}, overlaps: [{ siteId: 's2', fenceNo: 1, versionNo: 1, locationCode: 'KHI-O' }] });
      if (method === 'POST' && url.endsWith('/sites/s1/fences')) return json({ fence: { ...FENCE, id: 'f2', fenceNo: 2 }, overlaps: [] }, 201);
      if (url.includes('/employees')) return json({ asOf: '2027-03-10', total: 0, notShown: 0, people: [], primary: 0, secondary: 0 });
      if (url.includes('/api/hrm/policy-types')) return json([]);
      return json(DETAIL);
    });
    show('/time/sites/s1', shell(ALL));
    const map = await screen.findByRole('img', { name: 'Map of Karachi factory' });
    expect(map).toBeTruthy();
    expect(document.querySelectorAll('image')).toHaveLength(0); // no tile provider: nothing fetched from another host
    const table = screen.getByRole('table', { name: 'Boundaries in words' });
    expect(within(table).getByText('radius 150 m')).toBeTruthy();
    const user = userEvent.setup();
    await user.type(screen.getByRole('textbox', { name: 'Latitude' }), '24.9');
    await user.type(screen.getByRole('textbox', { name: 'Longitude' }), '67.1');
    await user.click(screen.getByRole('button', { name: 'Check' }));
    expect(await screen.findByText('Site KHI-O, boundary 1')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Save boundary' }));
    await screen.findByText('Boundary saved.');
    const saved = sent.find((s) => s.method === 'POST' && s.url.endsWith('/sites/s1/fences'))!;
    expect(saved.body).toMatchObject({ shape: 'circle', center: { latitude: 24.9, longitude: 67.1 }, radiusM: 50, source: 'typed' });
  });

  it('FR_HRM_ATT_32 shows a refusal of a boundary in the server\'s words', async () => {
    serve((method, url) => {
      if (method === 'POST' && url.endsWith('/fences')) return json({ title: 'errors.data.invalid_request', errors: { radiusM: ['errors.geo.radius_below_minimum'] } }, 400);
      if (url.includes('/employees')) return json({ asOf: '2027-03-10', total: 0, notShown: 0, people: [] });
      if (url.includes('/api/hrm/policy-types')) return json([]);
      return json(DETAIL);
    });
    show('/time/sites/s1', shell(ALL));
    const user = userEvent.setup();
    await user.type(await screen.findByRole('textbox', { name: 'Latitude' }), '24.9');
    await user.type(screen.getByRole('textbox', { name: 'Longitude' }), '67.1');
    await user.click(screen.getByRole('button', { name: 'Save boundary' }));
    expect(await screen.findByText("The radius is smaller than your company's smallest fence radius.")).toBeTruthy();
  });

  it('FR_HRM_ATT_33 a reader without the fence right sees the site but no coordinates and no editor', async () => {
    serve(() => json({ ...DETAIL, fences: null, applicability: null }));
    show('/time/sites/s1', shell(['hrm.attendance_sites.read']));
    expect(await screen.findByText('You may see the site but not where its boundaries are.')).toBeTruthy();
    expect(screen.queryByRole('img')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Save boundary' })).toBeNull();
    expect(document.body.textContent).not.toContain('24.86');
  });

  it('FR_HRM_ATT_23 without the read permission nothing is asked', () => {
    serve(() => json({}));
    show('/time/sites', shell([]));
    expect(screen.getByText('You cannot see attendance sites.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });

  it('FR_HRM_ATT_31 reads typed corners one per line', () => {
    expect(parseVertices('24.86, 67.0\n24.861 67.002\n\n24.862,67.0')).toEqual([{ latitude: 24.86, longitude: 67.0 }, { latitude: 24.861, longitude: 67.002 }, { latitude: 24.862, longitude: 67.0 }]);
    expect(parseVertices('24.86')).toBeNull();
    expect(parseVertices('a, b')).toBeNull();
  });
});
