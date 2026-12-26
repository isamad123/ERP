// Search over the administration, help and the first tour (S1.74d2; FR-ADM-NAV-01, FR-ADM-UXA-07): it finds every kind and opens it directly, asks only the lists the person may read, and help answers in both languages.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Settings } from 'lucide-react';
import AdminSearch from './admin-search';
import AdminHelpScreen, { findHelp, HELP, TOPICS } from './admin-help';
import { SearchButton } from '../../shell/TopBar';
import type { ScreenDeclaration } from '../../navigation/screens';
import { json, shell, show } from './access-test-support';

const ALL = ['cfg.setting_values.read', 'iam.roles.read', 'cfg.custom_field_defs.read', 'wf.workflow_definitions.read', 'doc.templates.read', 'job.runs.read', 'iam.users.read'];
const SCREENS: ScreenDeclaration[] = [{ id: 'settings', path: '/settings', labelKey: 'nav.settings' as ScreenDeclaration['labelKey'], icon: Settings, group: 'administration', permission: 'cfg.setting_values.read', component: () => null }];
const LEAVE = { en: 'Leave request' };

function serve(refused: string[] = []) {
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const path = url.split('?')[0] ?? '';
    asked.push(url);
    if (refused.includes(path)) return json({ title: 'errors.x' }, 500);
    switch (path) {
      case '/api/cfg/settings': return json([{ key: 'hrm.leave.x', name: { en: 'Leave year' }, description: { en: 'First month' } }, { key: 'iam.y', name: { en: 'Idle timeout' }, description: { en: 'Minutes' } }]);
      case '/api/iam/roles': return json({ items: [{ id: 'r1', code: 'leave_admin', nameI18n: { en: 'Leave officer' } }] });
      case '/api/cfg/custom-field-entities': return json({ items: [{ entityType: 'hrm.employees' }] });
      case '/api/cfg/custom-fields': return json({ items: [{ id: 'f1', entityType: 'hrm.employees', fieldKey: 'leave_note', label: { en: 'Leave note' } }] });
      case '/api/wf/definitions': return json([{ id: 'w1', code: 'leave', name: LEAVE }]);
      case '/api/doc/templates': return json({ items: [{ id: 't1', code: 'leave_letter', nameI18n: { en: 'Leave letter' } }] });
      case '/api/jobs/definitions': return json([{ id: 'j1', code: 'hrm.leave_accrual', name: { en: 'Leave accrual' }, description: { en: 'Monthly' } }]);
      case '/api/iam/user-overview': return json({ items: [{ id: 'u1', displayName: 'Leave Khan' }], next: null });
      default: return json({ title: 'errors.data.not_found' }, 404);
    }
  }));
  return asked;
}
const open = (permissions = ALL) => show('/', '/', <AdminSearch screens={SCREENS} onClose={() => undefined} />, shell(permissions));

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-ADM-NAV-01 search over the administration', () => {
  it('finds settings, people, roles, fields, routes, templates and jobs, and opens each directly', async () => {
    serve();
    open();
    const user = userEvent.setup();
    expect(document.activeElement).toBe(screen.getByRole('textbox'));
    await user.keyboard('leave');
    await screen.findByRole('link', { name: 'Leave Khan' });
    const target = (name: string) => screen.getByRole('link', { name }).getAttribute('href');
    expect([target('Leave year'), target('Leave Khan'), target('Leave officer'), target('Leave note'), target('Leave request'), target('Leave letter'), target('Leave accrual')]).toEqual([
      '/settings?key=hrm.leave.x', '/admin/users/u1', '/admin/roles/r1', '/settings/custom-fields?entity=hrm.employees', '/settings/approval-routes?route=w1', '/settings/document-templates?template=t1', '/admin/jobs']);
    expect(screen.queryByRole('link', { name: 'Idle timeout' })).toBeNull();
  });

  it('asks only the lists the person may read, and says when one could not be searched', async () => {
    const asked = serve(['/api/iam/roles']);
    open(['iam.roles.read']);
    await userEvent.setup().type(screen.getByRole('textbox'), 'zz');
    expect(await screen.findByText(/Some lists could not be searched/)).toBeTruthy();
    expect(asked.map((u) => u.split('?')[0])).toEqual(['/api/iam/roles']);
  });

  it('opens with Ctrl+K', async () => {
    serve();
    show('/', '/', <SearchButton screens={SCREENS} />, shell(ALL));
    await userEvent.setup().keyboard('{Control>}k{/Control}');
    expect(await screen.findByRole('dialog', { name: 'Search the administration' })).toBeTruthy();
  });
});

describe('FR-ADM-UXA-07 help and the first tour', () => {
  it('finds an answer by a word in English or Urdu, and every answer names a page', () => {
    expect(findHelp('cannot sign')).toEqual(['locked']);
    expect(findHelp('پاس ورڈ')).toContain('locked');
    expect(findHelp('zzz')).toEqual([]);
    expect(TOPICS.every((topic) => HELP[topic].startsWith('/'))).toBe(true);
  });

  it('leads a new administrator through seven stops, back and forth, to the end', async () => {
    show('/admin/help', '/admin/help', <AdminHelpScreen />, shell(ALL));
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Take the first tour' }));
    const dialog = await screen.findByRole('dialog');
    expect(within(dialog).getByText('Step 1 of 7')).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Next' }));
    await user.click(within(dialog).getByRole('button', { name: 'Back' }));
    expect(within(dialog).getByRole('link', { name: 'Open the page' }).getAttribute('href')).toBe('/setup');
    for (let i = 0; i < 6; i++) await user.click(within(dialog).getByRole('button', { name: 'Next' }));
    await user.click(within(dialog).getByRole('button', { name: 'Finish' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });
});
