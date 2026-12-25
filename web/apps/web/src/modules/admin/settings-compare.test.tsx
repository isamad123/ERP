// Comparing settings (S1.74d2; FR-ADM-SET-05, FR-ADM-SET-09): nothing is written before values are chosen and a reason is given; what cannot be copied is said, not offered; each value is its own change.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { SettingsCompare } from './settings-compare';
import './config-messages';
import type { SettingItem } from '../../api/settings';
import { json, shell, show } from './access-test-support';

const item = (key: string, name: string): SettingItem => ({ key, module: 'iam', area: null, name: { en: name }, description: { en: name }, help: null, type: 'int', unit: null, validation: {}, layers: ['tenant'], requiresApproval: false, selfService: false, default: 1, value: 1, source: 'product', sourceScopeId: null, lastChange: null });
const SETTINGS = [item('iam.a', 'Idle timeout'), item('iam.b', 'Approval expiry'), item('iam.c', 'Consent')];
const ROWS = [
  { key: 'iam.a', value: 30, other: 12, canCopy: true, blocked: null }, { key: 'iam.b', value: 7, other: 3, canCopy: true, blocked: null },
  { key: 'iam.c', value: 1, other: 2, canCopy: false, blocked: 'stays' }, { key: 'hrm.new', value: null, other: true, canCopy: false, blocked: 'unknown' },
];
interface Sent { method: string; url: string; body: Record<string, unknown> }
function serve(answer: (url: string) => Response) {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    sent.push({ method: init?.method ?? 'GET', url, body: init?.body ? JSON.parse(String(init.body)) : {} });
    return answer(url);
  }));
  return sent;
}
const open = (permissions = ['cfg.setting_values.read', 'cfg.setting_values.update']) => show('/', '/', <SettingsCompare settings={SETTINGS} companyId={null} onClose={() => undefined} />, shell(permissions));
const file = (text: string) => new File([text], 'settings.json', { type: 'application/json' });

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-ADM-SET-05 FR-ADM-SET-09 comparing and copying settings', () => {
  it('compares a file, says what cannot be copied, and writes only the chosen values with a reason, each by itself', async () => {
    const sent = serve((url) => url.endsWith('/compare') ? json(ROWS) : url.endsWith('iam.b') ? json({ outcome: 'pending', id: null, requestId: 'r' }, 202) : json({ title: 'errors.settings.value_invalid' }, 400));
    open();
    const user = userEvent.setup();
    await user.upload(await screen.findByLabelText('A settings file'), file('{"format":"erp.settings/1","settings":[]}'));
    const table = await screen.findByRole('table', { name: 'Settings that differ' });
    expect(within(table).getAllByRole('checkbox')).toHaveLength(2);
    expect(within(table).getByText(/counts only where it was given/)).toBeTruthy();
    expect(within(table).getByText('hrm.new')).toBeTruthy();
    expect(sent.map((s) => s.url)).toEqual(['/api/cfg/settings/compare']);

    await user.click(within(table).getByRole('checkbox', { name: 'Idle timeout' }));
    await user.click(within(table).getByRole('checkbox', { name: 'Approval expiry' }));
    const copy = screen.getByRole('button', { name: 'Copy 2 values' });
    expect(copy.hasAttribute('disabled') || copy.getAttribute('aria-disabled') === 'true').toBe(true); // no reason yet
    await user.type(screen.getByRole('textbox', { name: /Reason/ }), 'as in the test environment');
    await user.click(copy);
    await waitFor(() => expect(sent).toHaveLength(3));
    expect(sent.slice(1).map((s) => [s.method, s.url, s.body.layer, s.body.value, s.body.reason])).toEqual([
      ['PUT', '/api/cfg/settings/iam.a', 'tenant', 12, 'as in the test environment'], ['PUT', '/api/cfg/settings/iam.b', 'tenant', 3, 'as in the test environment'],
    ]);
    const results = (await screen.findAllByRole('listitem')).map((li) => li.textContent);
    expect(results).toHaveLength(2); // the refused one did not stop the other, and each says how it went
    expect(results[1]).toMatch(/^Approval expiry: .*second administrator/);
  });

  it('gives a file that is no settings file to the server, which refuses it, and offers a reader no change', async () => {
    let refuse = true;
    serve(() => refuse ? json({ title: 'errors.settings.file_invalid' }, 400) : json(ROWS));
    open(['cfg.setting_values.read']);
    const user = userEvent.setup();
    await user.upload(await screen.findByLabelText('A settings file'), file('not json'));
    expect(await screen.findByText('This is not a settings file of this product.')).toBeTruthy();
    refuse = false;
    await user.upload(screen.getByLabelText('A settings file'), file('{}'));
    const table = await screen.findByRole('table', { name: 'Settings that differ' });
    expect(within(table).queryByRole('checkbox')).toBeNull();
  });
});
