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
interface Sent { method: string; url: string; body: Record<string, unknown>; raw: string }
function serve(answer: (url: string) => Response) {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    sent.push({ method: init?.method ?? 'GET', url, body: init?.body ? JSON.parse(String(init.body)) : {}, raw: String(init?.body ?? '') });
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

  it('keeps the server\'s text of a file, both ways: 7.50 stays 7.50, or the file would be refused as changed (review M4)', async () => {
    const TEXT = '{"format":"erp.settings/1","madeAt":"2026-12-20T05:00:00Z","environment":"uat","settings":[{"key":"hrm.leave.hours_per_day","value":7.50}],"checksum":"c"}';
    const saved: Blob[] = [];
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: (b: Blob) => { saved.push(b); return 'blob:x'; }, revokeObjectURL: () => undefined }));
    const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    const sent = serve((url) => (url.includes('/file') ? new Response(TEXT, { status: 200, headers: { 'Content-Type': 'application/json' } }) : json([])));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Save these settings as a file' }));
    await waitFor(() => expect(saved).toHaveLength(1));
    expect(await saved[0]!.text()).toBe(TEXT);
    expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe('settings-2026-12-20.json');
    await user.upload(screen.getByLabelText('A settings file'), file(TEXT));
    expect(await screen.findByText(/This file comes from a UAT copy and was made on /)).toBeTruthy(); // where a file is from is said before anything is copied (L4)
    expect(sent.at(-1)?.raw).toBe(`{"companyId":null,"file":${TEXT}}`);
    click.mockRestore();
  });

  it('says when the file could not be made, and shows where two long texts part (review L3, L5)', async () => {
    const [mine, theirs] = [`${'Same words. '.repeat(20)}We keep it for one year.`, `${'Same words. '.repeat(20)}We keep it for ten years.`];
    serve((url) => (url.includes('/file') ? json({ title: 'errors.access.forbidden' }, 403) : json([{ key: 'iam.a', value: mine, other: theirs, canCopy: true, blocked: null }])));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Save these settings as a file' }));
    expect(await screen.findByText(/You are not allowed|permission/i)).toBeTruthy();
    await user.upload(screen.getByLabelText('A settings file'), file('{}'));
    const table = await screen.findByRole('table', { name: 'Settings that differ' });
    const short = [...table.querySelectorAll('summary')].map((s) => s.textContent);
    expect(short).toHaveLength(2);
    expect(short[0]).toMatch(/one year\.$/);
    expect(short[1]).toMatch(/ten years\.$/);
    expect(within(table).getByText(theirs)).toBeTruthy();
  });
});
