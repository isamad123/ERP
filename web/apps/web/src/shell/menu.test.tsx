// Slice S1.78b (web menu as data; FR-UX-IA-01, FR-KRN-ENT-03): the menu comes from GET /api/kernel/menu, so a module that only the
// server knows appears in it with no change to the web shell.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { createMemoryRouter, createRoutesFromElements, Outlet, Route, RouterProvider } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { DisplayProvider } from '../app/display-context';
import { SessionProvider } from '../app/session-context';
import { ScreenRoutes } from '../navigation/ScreenRoutes';
import { ShellLayout } from './Shell';

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const me = {
  userId: 'u1', username: 'u', displayName: 'User', language: 'en', timeZone: 'Asia/Karachi', numbers: { digits: 'western', grouping: 'international' },
  companies: [], defaultCompanyId: null, permissions: [{ code: 'inv.items.read', companies: null }], mfa: { required: false, methods: [] },
};

afterEach(() => vi.unstubAllGlobals());

describe('S1.78b a module registered only on the server', () => {
  it('appears in the menu and its address opens, without the web knowing it', async () => {
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url.startsWith('/api/kernel/menu')) {
        return json({ screens: [
          { id: 'stock', path: '/stock', labelKey: 'nav.home', icon: 'NotAnIcon', group: 'administration', permission: 'inv.items.read' },
          { id: 'locked-away', path: '/secret', labelKey: 'nav.users', icon: 'Users', group: 'administration', permission: 'inv.other.read' },
        ] });
      }
      if (url.startsWith('/api/kernel/capabilities')) return json({ modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] });
      if (url.startsWith('/api/kernel/me')) return json(me);
      return json({});
    }));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const router = createMemoryRouter(createRoutesFromElements(
      <Route element={<QueryClientProvider client={client}><SessionProvider><Outlet /></SessionProvider></QueryClientProvider>}>
        <Route element={<ShellLayout />}><Route path="*" element={<ScreenRoutes />} /></Route>
      </Route>), { initialEntries: ['/stock'] });
    render(
      <DisplayProvider>
        <I18nRoot locale="en">
          <ToastProvider><RouterProvider router={router} /></ToastProvider>
        </I18nRoot>
      </DisplayProvider>,
    );

    const link = await screen.findByRole('link', { name: 'Home' }, { timeout: 10_000 });
    expect(link.getAttribute('href')).toBe('/stock');
    expect(screen.queryByRole('link', { name: 'Users' })).toBeNull(); // no permission: not in the menu
    expect(await screen.findByRole('heading', { level: 1, name: 'Home' })).toBeTruthy(); // the address opens "not available yet" under the served label
  }, 20_000);
});
