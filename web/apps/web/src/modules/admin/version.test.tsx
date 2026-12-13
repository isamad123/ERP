// Slice S1.63a (FR-ADM-OPS-09, R-679): the version page shows the release, the installed and shipped version of each module with an update waiting, the
// maintenance end date and the change log with its cover, the on-premise check, nothing without the permission (and no call), and works in Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import type { VersionView } from '../../api/ops';
import VersionScreen from './version';

function shell(permissions: string[]): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: 'c1', companies: [{ id: 'c1', code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const VIEW: VersionView = {
  releaseVersion: '1.1.0',
  modules: [
    { module: 'hrm', installed: '202611151500', installedAt: '2026-12-01T10:00:00Z', shipped: '202612130000', updatePending: true },
    { module: 'kernel', installed: '202612130000', installedAt: '2026-12-01T10:00:00Z', shipped: '202612130000', updatePending: false },
  ],
  updatePending: true,
  maintenanceExpiresAt: '2026-12-31',
  changeLog: [{ version: '1.0.0', releasedOn: '2026-12-08', notesKey: 'releases.notes.1.0.0', coveredByMaintenance: true }],
  check: { available: true, version: '1.1.0', signatureValid: false, files: 120, problems: ['signature', 'api/Erp.Host.Api.dll changed'], checkedAt: '2026-12-13T09:00:00Z' },
};

const calls: string[] = [];

function serve(view: VersionView = VIEW) {
  calls.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url);
    return new Response(JSON.stringify(view), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
}

function show(value: ShellValue, locale: 'en' | 'ur' = 'en') {
  render(
    <MemoryRouter initialEntries={['/settings/version']}>
      <I18nRoot locale={locale}>
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}>
              <Routes><Route path="/settings/version" element={<VersionScreen />} /></Routes>
            </ShellValueProvider>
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

describe('FR-ADM-OPS-09 version and release notes', () => {
  it('shows the release, module versions with the update waiting, the change log with its cover and the installation check', async () => {
    serve();
    show(shell(['cfg.licence.read']));
    expect(await screen.findByText('Update waiting')).toBeTruthy();
    expect(screen.getAllByText('1.1.0').length).toBeGreaterThan(0);
    expect(screen.getByText('202611151500')).toBeTruthy();
    expect(screen.getByText(/An update of this release waits/)).toBeTruthy();
    expect(screen.getByText('Covered by maintenance')).toBeTruthy();
    expect(screen.getByText(/2 problems were found/)).toBeTruthy();
    expect(screen.getByText('api/Erp.Host.Api.dll changed')).toBeTruthy();
    expect(calls).toEqual(['/api/cfg/licence/version']);
  });

  it('says everything is up to date and shows no check on a SaaS host', async () => {
    serve({ ...VIEW, updatePending: false, modules: [VIEW.modules[1]!], check: { available: false, version: null, signatureValid: null, files: 0, problems: [], checkedAt: null } });
    show(shell(['cfg.licence.read']));
    expect(await screen.findByText('Every module is up to date.')).toBeTruthy();
    expect(screen.queryByText('Installation check')).toBeNull();
  });

  it('passes a genuine archive install whose manifest is unsigned, with a neutral note instead of a failure (review M5)', async () => {
    serve({ ...VIEW, check: { available: true, version: '1.1.0', signatureValid: null, files: 120, problems: [], checkedAt: '2026-12-13T09:00:00Z' } });
    show(shell(['cfg.licence.read']));
    expect(await screen.findByText(/match the release's list of files/)).toBeTruthy();
    expect(screen.getByText(/The list of files in this folder is not signed/)).toBeTruthy();
    expect(screen.queryByText(/problems were found/)).toBeNull();
  });

  it('shows nothing and asks nothing without the licence permission', async () => {
    serve();
    show(shell(['job.runs.read']));
    expect((await screen.findAllByText('You do not have permission to see this page.')).length).toBeGreaterThan(0);
    expect(calls).toEqual([]);
  });

  it('works in Urdu, right to left', async () => {
    serve();
    show(shell(['cfg.licence.read']), 'ur');
    expect(await screen.findByText('اپ ڈیٹ منتظر')).toBeTruthy();
    expect(screen.getByText('ورژن اور ریلیز نوٹس')).toBeTruthy();
  });
});
