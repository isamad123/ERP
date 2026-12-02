// The Languages screen (slice S1.19a Build item 1; FR-ADM-LOC-01): enabled, default and fallback languages, completeness per kind of
// text and per module from the build's report, whole percentages that never round up to 100, permission-denied state, Urdu texts.
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { I18nRoot, loadLocale } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import LanguagesScreen, { percent, sum } from './languages';

const COMPANY = '00000000-0000-7000-8000-000000000001';
function shell(permissions: string[], languages?: { enabled: string[]; default: string; fallback: string }): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' }, languages },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}
function show(value: ShellValue, locale: 'en' | 'ur' = 'en') {
  render(
    <MemoryRouter>
      <I18nRoot locale={locale}>
        <ToastProvider><ShellValueProvider value={value}><LanguagesScreen /></ShellValueProvider></ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}
afterEach(cleanup);

describe('FR-ADM-LOC-01 completeness arithmetic', () => {
  it('rounds a percentage down so a language is never shown complete before it is', () => {
    expect(percent(99_999, 100_000)).toBe(99);
    expect(percent(100_000, 100_000)).toBe(100);
    expect(percent(0, 0)).toBe(100);
  });
  it('adds catalogues', () => {
    expect(sum([{ kind: 'web', module: 'a', total: 3, ur: 2 }, { kind: 'web', module: 'b', total: 4, ur: 4 }])).toEqual({ total: 7, ur: 6 });
  });
});

describe('FR-ADM-LOC-01 Languages screen', () => {
  it('shows the enabled, default and fallback languages and the completeness tables', () => {
    show(shell(['cfg.setting_values.read'], { enabled: ['en', 'ur'], default: 'ur', fallback: 'en' }));
    expect(screen.getByRole('heading', { name: 'Languages', level: 1 })).toBeTruthy();
    const settings = screen.getByRole('region', { name: 'Language settings' });
    expect(within(settings).getByText('English, Urdu')).toBeTruthy();
    expect(within(settings).getAllByText('Urdu').length).toBeGreaterThan(0);
    expect(screen.getByRole('table', { name: 'By kind of text' })).toBeTruthy();
    expect(screen.getByRole('table', { name: 'By module' })).toBeTruthy();
    expect(within(screen.getByRole('table', { name: 'By kind of text' })).getByRole('row', { name: /All texts/ })).toBeTruthy();
  });

  it('shows only English when Urdu is switched off', () => {
    show(shell(['cfg.setting_values.read'], { enabled: ['en'], default: 'en', fallback: 'en' }));
    expect(within(screen.getByRole('region', { name: 'Language settings' })).queryByText('English, Urdu')).toBeNull();
  });

  it('refuses a person without the settings permission', () => {
    show(shell([]));
    expect(screen.getByText('You do not have permission to see the languages.')).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
  });

  it('shows the Urdu texts of the screen', async () => {
    await loadLocale('ur');
    show(shell(['cfg.setting_values.read']), 'ur');
    expect(screen.getByRole('heading', { name: 'زبانیں', level: 1 })).toBeTruthy();
    expect(screen.getByRole('table', { name: 'متن کی قسم کے لحاظ سے' })).toBeTruthy();
  });
});
