// Loaded return and tax-certificate layouts (R-582; FR-HRM-CPL-02, CPL-04, GHR-08): read-only list with status, pack of origin, validation record and document layout state; no write control exists;
// a reader without the pack right sees no origin; the empty and denied states; the texts in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/compliance.en.json';
import ur from '@erp/i18n/messages/compliance.ur.json';
import { json, problem, serve, shell, show } from '../hrm/leave-test-kit';
import ComplianceScreen from './compliance';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const object = (o: Record<string, unknown> = {}) => ({
  id: 'o1', companyId: 'co1', code: 'TESTRET', name: { en: 'Test return', ur: 'ٹیسٹ ریٹرن' }, kind: 'return', authority: 'TEST AUTHORITY', fileType: 'csv', source: 'pack', versionNo: 1, isActive: true, status: 'active',
  documentLayout: { code: 'test_doc', activeLanguages: ['en', 'ur'] },
  pack: { packId: 'test-pack', packVersion: '1.0.0', objectVersion: '1.0.0', changedByCustomer: false, retiredIn: null, validation: { reviewer: 'TEST reviewer', qualification: 'TEST qualification', date: '2026-12-01', source: 'TEST' } }, ...o,
});
const PERMS = ['hrm.compliance_tasks.read', 'hrm.statutory_return_templates.read'];

const serveList = (answer: () => Response) => serve((method, url) => {
  if (url.includes('/api/hrm/compliance/tasks')) return json({ items: [], total: 0 });
  if (url.includes('/template-objects') && method === 'GET') return answer();
  return json({});
});

describe('R-582 FR-HRM-CPL-04 loaded layouts', () => {
  it('lists the loaded objects with status, pack, validation record and layout state, and offers no way to change them', async () => {
    serveList(() => json({ packsReadable: true, items: [object(), object({ id: 'o2', code: 'TESTCERT', kind: 'certificate', isActive: false, status: 'retired', documentLayout: { code: 'test_cert', activeLanguages: [] }, pack: { ...object().pack, validation: null } })] }));
    show(<ComplianceScreen />, shell(PERMS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Loaded layouts' }));
    const table = await screen.findByRole('region', { name: 'Loaded return and tax certificate layouts' });
    expect(within(table).getByText('TESTRET')).toBeTruthy();
    expect(within(table).getAllByText('Pack test-pack 1.0.0').length).toBe(2);
    expect(within(table).getByText('TEST reviewer, TEST qualification, 2026-12-01')).toBeTruthy();
    expect(within(table).getByText('Not validated')).toBeTruthy();
    expect(within(table).getByText('Ready: en, ur')).toBeTruthy();
    expect(within(table).getByText('Missing: test_cert')).toBeTruthy();
    expect(within(table).getByText('Retired')).toBeTruthy();
    expect(within(table).queryAllByRole('button')).toHaveLength(0);
  });

  it('says plainly that origin and validation are hidden from a reader without the pack right', async () => {
    serveList(() => json({ packsReadable: false, items: [object({ pack: null })] }));
    show(<ComplianceScreen />, shell(PERMS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Loaded layouts' }));
    expect(await screen.findByText('Not shown (no right to read packs)')).toBeTruthy();
    expect(screen.getByText(/shown only to people who may read packs/)).toBeTruthy();
  });

  it('shows the empty state and a refusal', async () => {
    serveList(() => json({ packsReadable: true, items: [] }));
    show(<ComplianceScreen />, shell(PERMS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Loaded layouts' }));
    expect(await screen.findByText('No return or tax certificate layout is loaded')).toBeTruthy();
    cleanup();
    serveList(() => problem('errors.access.forbidden', 403));
    show(<ComplianceScreen />, shell(PERMS));
    await userEvent.click(await screen.findByRole('tab', { name: 'Loaded layouts' }));
    expect(await screen.findByRole('alert')).toBeTruthy();
  });

  it('has no tab for a person without the template right, and every text exists in Urdu with the same placeholders', async () => {
    serveList(() => json({ packsReadable: true, items: [] }));
    show(<ComplianceScreen />, shell(['hrm.compliance_tasks.read']));
    await screen.findByRole('tab', { name: /Calendar/ });
    expect(screen.queryByRole('tab', { name: 'Loaded layouts' })).toBeNull();
    const keys = Object.keys(en).filter((k) => k.startsWith('cpl.obj.') || k === 'cpl.tab.objects');
    expect(keys.length).toBeGreaterThan(15);
    for (const k of keys) {
      const urText = (ur as Record<string, string>)[k] ?? '';
      expect(urText, k).toBeTruthy();
      const holders = (s: string) => [...s.matchAll(/\{(\w+)\}/g)].map((m) => m[1] ?? '').sort();
      expect(holders(urText), k).toEqual(holders((en as Record<string, string>)[k] ?? ''));
    }
  });
});
