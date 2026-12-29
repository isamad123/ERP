// My account (slice S1.95 items 3 and 4; FR-ADM-USR-10, FR-KRN-IAM-01, -02, -04, FR-KRN-AUD-02, FR-KRN-NTF-04; R-2906 to R-2909, R-2911, R-3000, R-3001, R-3005, R-3006, R-3010): what is sent, the server's refusals at their field, that no secret stays anywhere,
// the last second step, this session, sign-ins page by page, the choices for e-mail and quiet hours.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { QueryClient } from '@tanstack/react-query';
import { Route, Routes } from 'react-router';
import { json, lost, posts, problem, sent, serve, shell, show } from '../hrm/expense-test-kit';
import AccountScreen from './self-account';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const RIGHTS = ['iam.self.manage', 'ntf.preferences.read', 'ntf.preferences.update'];
const AT = '2026-12-20T06:00:00Z';
const step = (id: string, extra: Record<string, unknown> = {}) => ({ id, kind: 'totp', label: 'My phone', status: 'active', createdAt: AT, lastUsedAt: null, ...extra });
const EDGE = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0 Safari/537.36 Edg/140.0';
const session = (id: string, isCurrent: boolean, userAgent: string | null = EDGE) => ({ id, issuedAt: AT, lastSeenAt: AT, expiresAt: AT, ipAddress: '203.0.113.7', userAgent, isCurrent });
const choices = { preferences: [{ eventGroup: 'approvals', channel: 'in_app', enabled: true, mandatory: true }, { eventGroup: 'approvals', channel: 'email', enabled: true, mandatory: false },
  { eventGroup: 'approvals', channel: 'push', enabled: true, mandatory: false },
  { eventGroup: 'system', channel: 'in_app', enabled: true, mandatory: true }, { eventGroup: 'system', channel: 'email', enabled: true, mandatory: true }], quietHours: { enabled: false, from: '22:00', to: '07:00' },
  groupNames: { approvals: { en: 'Approvals', ur: 'منظوریاں' }, system: { en: 'System', ur: 'سسٹم' } } };

let client: QueryClient;
function open(path = '/account', permissions = RIGHTS, writable = true, required = false) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const value = shell(permissions, writable);
  value.me = { ...value.me, mfa: { ...value.me.mfa, required } };
  return show(<Routes><Route path="/account/*" element={<AccountScreen />} /></Routes>, value, path, 'en', client);
}
type Handler = (method: string, url: string, body: Record<string, unknown> | undefined) => Response | undefined;
const answer = (more: Handler = () => undefined, steps: unknown[] = []) => serve((method, url, body) => more(method, url, body) ?? json(
  url.endsWith('/mfa-devices') ? steps : url.endsWith('/sessions') ? [session('s2', false), session('s1', true)] : url.endsWith('/trusted-devices') ? [{ id: 'b1', label: 'Chrome', createdAt: AT, expiresAt: AT, lastUsedAt: null }]
    : url.includes('/preferences') ? choices : { items: [], next: null }));
async function accessible() {
  const found = (await axe.run(document.querySelector('[role="dialog"]') ?? document.querySelector('.erp-page') ?? document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => `${v.id}: ${v.nodes[0]?.html ?? ''}`)).toEqual([]);
}
/** R-2906: nothing of the secret in the page, the query and mutation caches, the address, the title or browser storage. */
function forgotten(...secrets: string[]) {
  const everywhere = [document.body.innerHTML, ...[...document.querySelectorAll('input')].map((i) => i.value), JSON.stringify(client.getQueryCache().getAll().map((q) => q.state)),
    JSON.stringify(client.getMutationCache().getAll().map((m) => m.state)), window.location.href, document.title, JSON.stringify({ ...window.localStorage }), JSON.stringify({ ...window.sessionStorage })].join('\n');
  for (const secret of secrets) expect(everywhere).not.toContain(secret);
}
const type = async (user: ReturnType<typeof userEvent.setup>, label: RegExp, text: string) => { const field = await screen.findByLabelText(label); await user.clear(field); await user.type(field, text); };

describe('FR-ADM-USR-10 FR-KRN-IAM-01 change the password', () => {
  it('checks the repeat first, puts each refusal of the server at its field, and forgets the password once it is changed', async () => {
    let turn = 0;
    answer((_m, url) => (!url.endsWith('/password') ? undefined : [problem('errors.auth.invalid_request', 400, ['errors.password.current_wrong']), problem('errors.auth.invalid_request', 400, ['errors.password.too_short', 'errors.password.too_simple']), new Response(null, { status: 204 })][turn++]));
    open();
    const user = userEvent.setup();
    await type(user, /^Current password/, 'Old-Secret-1');
    await type(user, /^New password/, 'New-Secret-22');
    await type(user, /^Repeat the new password/, 'New-Secret-23');
    const save = screen.getByRole('button', { name: 'Change the password' });
    await user.click(save);
    expect(screen.getByText('The two passwords are not the same.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await type(user, /^Repeat the new password/, 'New-Secret-22');
    await user.click(save);
    expect(await screen.findByText('Your current password is not correct. Several wrong tries lock your account for a while.')).toBeTruthy(); // R-3005
    expect((screen.getByLabelText(/^Current password/) as HTMLInputElement).value).toBe('');
    await type(user, /^Current password/, 'Old-Secret-1');
    await user.click(save);
    expect(await screen.findByText(/The password is too short\. Use a mix/)).toBeTruthy();
    await user.click(save);
    expect(await screen.findByText('Your password was changed. Everywhere else you are signed out within five minutes.')).toBeTruthy();
    expect(posts().at(-1)).toMatchObject({ url: '/api/iam/me/password', body: { currentPassword: 'Old-Secret-1', newPassword: 'New-Secret-22' } });
    forgotten('Old-Secret-1', 'New-Secret-22');
  });

  it('R-3001 says that the change may have been made when no answer came, keeps saying so while the old password is refused, and forgets both', async () => {
    let turn = 0;
    answer((_m, url) => (!url.endsWith('/password') ? undefined : [lost, () => problem('errors.auth.invalid_request', 400, ['errors.password.current_wrong']), () => new Response(null, { status: 204 })][turn++]!()));
    open();
    const user = userEvent.setup();
    const change = async (current: string) => {
      await type(user, /^Current password/, current);
      await type(user, /^New password/, 'New-Secret-22');
      await type(user, /^Repeat the new password/, 'New-Secret-22');
      await user.click(screen.getByRole('button', { name: 'Change the password' }));
    };
    await change('Old-Secret-1');
    expect(await screen.findByText(/not known whether your password was changed\. Try the new password/)).toBeTruthy();
    expect(screen.queryByText(/cannot be reached|did not work/)).toBeNull();
    forgotten('Old-Secret-1', 'New-Secret-22');
    await change('Old-Secret-1');
    expect(await screen.findByText(/Your current password is not correct/)).toBeTruthy();
    expect(screen.getByText(/not known whether your password was changed/)).toBeTruthy();
    await change('New-Secret-22');
    await waitFor(() => expect(screen.queryByText(/not known whether your password was changed/)).toBeNull());
  });
});

describe('FR-KRN-IAM-02 my second step', () => {
  it('adds an authenticator: proof, key, code; the recovery codes are shown once and then are nowhere', async () => {
    answer((method, url) => (method !== 'POST' ? undefined : url.endsWith('/confirm') ? json({ recoveryCodes: ['AAAA-1111', 'BBBB-2222'] }) : json({ deviceId: 'd1', otpAuthUri: 'otpauth://totp/x?secret=KEYKEYKEY', secret: 'KEYKEYKEY', kind: 'totp' })));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a second step' }));
    const dialog = screen.getByRole('dialog', { name: 'Add a second step' });
    await accessible();
    expect(within(dialog).queryByRole('button', { name: /authenticator app/ })).toBeNull(); // no authenticator yet: the password is the only proof
    await user.type(within(dialog).getByLabelText(/^Name of the phone/), 'Work phone');
    await user.type(within(dialog).getByLabelText(/^Current password/), 'Old-Secret-1');
    await user.click(within(dialog).getByRole('button', { name: 'Continue' }));
    expect(await within(dialog).findByRole('img', { name: 'QR code for your authenticator app' })).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/iam/me/mfa-devices', body: { kind: 'totp', label: 'Work phone', currentPassword: 'Old-Secret-1' } });
    await user.type(within(dialog).getByLabelText(/^Code shown in the app/), '123456');
    await user.click(within(dialog).getByRole('button', { name: 'Finish set-up' }));
    const codes = await screen.findByRole('alertdialog', { name: 'Save your recovery codes' });
    expect(within(codes).getAllByRole('listitem').map((x) => x.textContent)).toEqual(['AAAA-1111', 'BBBB-2222']);
    await user.keyboard('{Escape}');
    expect(screen.getByRole('alertdialog')).toBeTruthy(); // Escape does not lose them
    await user.click(within(codes).getByRole('button', { name: 'I have saved these codes' }));
    await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull());
    forgotten('AAAA-1111', 'KEYKEYKEY', 'KEYK EYKE', 'Old-Secret-1', '123456');
  });

  it('forgets the key when the dialog is closed half way, and shows the refusal of a wrong code', async () => {
    answer((method, url) => (method !== 'POST' ? undefined : url.endsWith('/confirm') ? problem('errors.auth.invalid_request', 400, ['errors.mfa.code_invalid']) : json({ deviceId: 'd1', otpAuthUri: 'otpauth://x', secret: 'KEYKEYKEY', kind: 'totp' })));
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Add a second step' }));
    await user.type(within(screen.getByRole('dialog')).getByLabelText(/^Current password/), 'Old-Secret-1');
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Continue' }));
    await user.type(await screen.findByLabelText(/^Code shown in the app/), '000000');
    await user.click(screen.getByRole('button', { name: 'Finish set-up' }));
    expect(await screen.findByText(/The code is not correct or has already been used/)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    forgotten('KEYKEYKEY', 'KEYK EYKE', 'Old-Secret-1');
  });

  it('R-2907 warns before the last one is removed, says what follows where one is required, and takes a code as proof', async () => {
    let fail = true;
    answer((method, url) => { if (method !== 'POST' || !url.endsWith('/remove')) return undefined; if (fail) { fail = false; return problem('errors.auth.invalid_request', 400, ['errors.auth.reauthentication_failed']); } return new Response(null, { status: 204 }); }, [step('d1')]);
    open('/account', RIGHTS, true, true);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Remove My phone' }));
    const dialog = screen.getByRole('dialog', { name: 'Remove My phone?' });
    expect(within(dialog).getByText(/This is your last second step.*Your company requires a second step/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Use a code from my authenticator app' }));
    await user.type(within(dialog).getByLabelText(/^Code from the app/), '654321');
    await user.click(within(dialog).getByRole('button', { name: 'Remove' }));
    expect(await within(dialog).findByText(/Enter your current password or the current code/)).toBeTruthy();
    expect((within(dialog).getByLabelText(/^Code from the app/) as HTMLInputElement).value).toBe(''); // a used code is not kept
    await user.type(within(dialog).getByLabelText(/^Code from the app/), '111222');
    await user.click(within(dialog).getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(posts().map((p) => p.body)).toEqual([{ code: '654321' }, { code: '111222' }]);
  });

  it('makes new recovery codes only after the proof, and does not offer them without a second step', async () => {
    answer((method, url) => (method === 'POST' && url.endsWith('/recovery-codes') ? json({ recoveryCodes: ['CCCC-3333'] }) : undefined), [step('d1'), step('d2', { kind: 'email', label: 'm***@example.com' })]);
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New recovery codes' }));
    await user.click(screen.getByRole('button', { name: 'Make new codes' }));
    expect(screen.getByText('Enter your current password.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.type(within(screen.getByRole('dialog')).getByLabelText(/^Current password/), 'Old-Secret-1');
    await user.click(screen.getByRole('button', { name: 'Make new codes' }));
    expect(await screen.findByText('CCCC-3333')).toBeTruthy();
    cleanup();
    answer();
    open();
    expect(await screen.findByText(/You sign in with your password alone/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New recovery codes' })).toBeNull();
  });
});

describe('R-3001 a second step whose answer was lost', () => {
  const begin = async (user: ReturnType<typeof userEvent.setup>) => {
    await user.click(await screen.findByRole('button', { name: 'Add a second step' }));
    const password = within(screen.getByRole('dialog')).getByLabelText(/^Current password/) as HTMLInputElement;
    const next = screen.getByRole('button', { name: 'Continue' }) as HTMLButtonElement;
    expect([next.type, next.form === password.form]).toEqual(['submit', true]); // R-3006: Enter in a field presses it (seen in the browser scenario)
    await user.type(password, 'Old-Secret-1');
    await user.click(next);
    await user.type(await screen.findByLabelText(/^Code shown in the app/), '123456');
    await user.click(screen.getByRole('button', { name: 'Finish set-up' }));
  };
  /** The server switches the step on and its answer is lost; `down` says how many calls after it fail as well. */
  const server = (steps: () => unknown[], down: { calls: number }) => {
    let on = false;
    answer((method, url) => {
      if (method === 'POST' && url.endsWith('/confirm')) { if (on) return problem('errors.auth.invalid_request', 400, ['errors.mfa.code_invalid']); on = true; return lost(); }
      if (method === 'POST' && url.endsWith('/recovery-codes')) return json({ recoveryCodes: ['DDDD-4444'] });
      if (method === 'POST') return json({ deviceId: 'd1', otpAuthUri: 'otpauth://x', secret: 'KEYKEYKEY', kind: 'totp' });
      if (!url.endsWith('/mfa-devices')) return undefined;
      return on && down.calls-- > 0 ? lost() : json(on ? steps() : []);
    });
  };

  it('is said to be in use, and new recovery codes are offered at once', async () => {
    server(() => [step('d1')], { calls: 0 });
    open();
    const user = userEvent.setup();
    await begin(user);
    const dialog = await screen.findByRole('dialog', { name: 'Make new recovery codes?' });
    expect(within(dialog).getByText(/in use, but its recovery codes did not reach this page/)).toBeTruthy();
    await accessible();
    await user.type(within(dialog).getByLabelText(/^Current password/), 'Old-Secret-1');
    await user.click(within(dialog).getByRole('button', { name: 'Make new codes' }));
    expect(await screen.findByText('DDDD-4444')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'I have saved these codes' }));
    await waitFor(() => expect(screen.queryByText(/did not reach this page/)).toBeNull());
    forgotten('KEYKEYKEY', '123456', 'DDDD-4444', 'Old-Secret-1');
  });

  it('is found out later when the list could not be read either: by trying again, or after the dialog was closed', async () => {
    server(() => [step('d1')], { calls: 1 });
    open();
    const user = userEvent.setup();
    await begin(user);
    expect((await screen.findByRole('alert')).textContent).toMatch(/not known whether this was done/);
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    const said = await screen.findByText(/in use, but its recovery codes did not reach this page/);
    await user.click(within(said.closest('.erp-banner') as HTMLElement).getByRole('button', { name: 'Make new codes' }));
    expect(screen.getByRole('dialog', { name: 'Make new recovery codes?' })).toBeTruthy();
    cleanup();
    server(() => [step('d1')], { calls: 1 });
    open();
    await begin(user);
    await screen.findByRole('alert');
    await user.type(screen.getByLabelText(/^Code shown in the app/), '222333');
    await user.click(screen.getByRole('button', { name: 'Finish set-up' })); // the server says "wrong code" now, because the step is in use
    expect(await screen.findByRole('dialog', { name: 'Make new recovery codes?' })).toBeTruthy();
  });

  it('says that the old recovery codes may be void when new ones got lost, and that a step is removed when it is', async () => {
    let on = true;
    answer((method, url) => {
      if (method === 'POST') { if (url.endsWith('/remove')) on = false; return lost(); }
      return url.endsWith('/mfa-devices') ? json(on ? [step('d1')] : []) : undefined;
    });
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New recovery codes' }));
    await user.type(within(screen.getByRole('dialog')).getByLabelText(/^Current password/), 'Old-Secret-1{Enter}');
    expect(await within(screen.getByRole('dialog')).findByText(/The old ones may no longer work\. Make new ones\./)).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(await screen.findByText(/The old ones may no longer work/)).toBeTruthy(); // still said when the dialog is closed
    await user.click(screen.getByRole('button', { name: 'Remove My phone' }));
    await user.type(within(screen.getByRole('dialog')).getByLabelText(/^Current password/), 'Old-Secret-1{Enter}');
    expect(await screen.findByText('Removed.')).toBeTruthy();
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(await screen.findByText(/You sign in with your password alone/)).toBeTruthy();
  });
});

describe('FR-KRN-IAM-04 where I am signed in', () => {
  it('names this session and ends another one after a question; forgets a browser', async () => {
    answer((method) => (method === 'DELETE' ? new Response(null, { status: 204 }) : undefined));
    open('/account/places');
    const list = await screen.findByRole('list', { name: 'Signed in now' });
    const rows = within(list).getAllByRole('listitem');
    expect(rows[0]!.textContent).toMatch(/Edge.* on .*Windows.*203\.0\.113\.7.*This one/);
    expect(within(rows[0]!).queryByRole('button')).toBeNull(); // R-2908
    await accessible();
    const user = userEvent.setup();
    await user.click(within(rows[1]!).getByRole('button'));
    expect(sent.some((c) => c.method === 'DELETE')).toBe(false);
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'End' }));
    expect(await screen.findByText('The session was ended. It is signed out within five minutes.')).toBeTruthy();
    await user.click(await screen.findByRole('button', { name: 'Forget Chrome' }));
    expect(await screen.findByText(/The browser was forgotten/)).toBeTruthy();
    expect(sent.filter((c) => c.method === 'DELETE').map((c) => c.url)).toEqual(['/api/iam/me/sessions/s2', '/api/iam/me/trusted-devices/b1']);
  });

  it('R-3000 R-3001 keeps the list when a session\'s end got no answer and the list cannot be read either', async () => {
    let down = false;
    answer((method) => { if (method === 'DELETE') down = true; return down ? lost() : undefined; });
    open('/account/places');
    const user = userEvent.setup();
    await user.click(within((await within(await screen.findByRole('list', { name: 'Signed in now' })).findAllByRole('listitem'))[1]!).getByRole('button'));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'End' }));
    expect((await screen.findByRole('alert')).textContent).toMatch(/not known whether this was done/);
    expect((await screen.findAllByText(/could not be read again/)).length).toBeGreaterThan(0);
    expect(screen.getByRole('list', { name: 'Signed in now' })).toBeTruthy();
  });

  it('is not kept once the page is left (R-2906)', async () => {
    answer();
    const view = open('/account/places');
    await screen.findByRole('list', { name: 'Signed in now' });
    view.unmount();
    await waitFor(() => expect(JSON.stringify(client.getQueryCache().getAll().map((q) => q.state))).not.toContain('203.0.113.7'));
  });
});

describe('FR-KRN-AUD-02 my own sign-ins', () => {
  it('shows what worked and what did not, and earlier ones on request', async () => {
    const item = (id: string, eventType: string) => ({ id, occurredAt: AT, eventType, actor: null, subject: 'mona', severity: 'info', details: { ip_address: `198.51.100.${id}`, outcome: 'x' } });
    answer((_m, url) => (!url.includes('/my-sign-ins') ? undefined : url.includes('cursor=') ? json({ items: [item('3', 'iam.sign_in_succeeded')], next: null }) : json({ items: [item('1', 'iam.sign_in_succeeded'), item('2', 'iam.sign_in_failed')], next: 'c|1' })));
    open('/account/sign-ins');
    const rows = async () => (await screen.findAllByRole('row')).slice(1).map((r) => r.textContent);
    await screen.findByRole('table');
    expect(await rows()).toEqual([expect.stringMatching(/Signed in198\.51\.100\.1/), expect.stringMatching(/Did not work198\.51\.100\.2/)]);
    await accessible();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Show earlier ones' }));
    await waitFor(async () => expect(await rows()).toHaveLength(3));
    expect(sent.at(-1)?.url).toContain('cursor=c%7C1');
    expect(screen.queryByRole('button', { name: 'Show earlier ones' })).toBeNull();
  });
});

describe('FR-KRN-NTF-04 FR-HRM-NTF-04 what comes by e-mail and to the phone', () => {
  it('sends only what changed, says what is always sent, and checks the hours', async () => {
    let saved: Record<string, unknown> | undefined;
    answer((method, _url, body) => { if (method !== 'PUT') return undefined; saved = body; return json({ ...choices, preferences: choices.preferences.map((p) => (p.eventGroup === 'approvals' && p.channel === 'email' ? { ...p, enabled: false } : p)), quietHours: body?.quietHours }); });
    open('/account/notifications');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: 'By e-mail: Approvals' }));
    expect(screen.getAllByText(/always sent, whatever you choose/)).toHaveLength(1);
    await user.click(screen.getByRole('switch', { name: /Hold e-mails and phone alerts back/ }));
    await accessible();
    const from = screen.getByRole('textbox', { name: /^From/ });
    await user.clear(from);
    await user.type(from, '25:00');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(screen.getByText('Write a time such as 22:00.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await user.clear(from);
    await user.type(from, '9:30');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Your choices were saved.')).toBeTruthy();
    expect(saved).toEqual({ preferences: [{ eventGroup: 'approvals', channel: 'email', enabled: false }], quietHours: { enabled: true, from: '09:30', to: '07:00' } });
    expect((screen.getByRole('switch', { name: 'By e-mail: Approvals' }) as HTMLInputElement).checked).toBe(false);
  });

  it('FR-HRM-NTF-01 FR-HRM-NTF-04 switches the phone alert of a group off by itself', async () => {
    let saved: Record<string, unknown> | undefined;
    answer((method, _url, body) => { if (method !== 'PUT') return undefined; saved = body; return json(choices); });
    open('/account/notifications');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: 'On the phone: Approvals' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saved).toMatchObject({ preferences: [{ eventGroup: 'approvals', channel: 'push', enabled: false }] }));
  });

  it('R-3000 R-3001 keeps the choices when saving got no answer', async () => {
    let down = false;
    answer((method) => { if (method === 'PUT') down = true; return down ? lost() : undefined; });
    open('/account/notifications');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: 'By e-mail: Approvals' }));
    await user.click(screen.getByRole('switch', { name: /Hold e-mails and phone alerts back/ }));
    await user.clear(screen.getByRole('textbox', { name: /^From/ }));
    await user.type(screen.getByRole('textbox', { name: /^From/ }), '20:15');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect((await screen.findByRole('alert')).textContent).toMatch(/not known whether this was done/);
    await screen.findByText(/could not be read again/);
    expect((screen.getByRole('textbox', { name: /^From/ }) as HTMLInputElement).value).toBe('20:15');
    expect((screen.getByRole('switch', { name: 'By e-mail: Approvals' }) as HTMLInputElement).checked).toBe(false);
  });

  it('shows the server\'s refusal', async () => {
    answer((method) => (method === 'PUT' ? problem('errors.notification.quiet_hours_invalid', 400) : undefined));
    open('/account/notifications');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: /Hold e-mails and phone alerts back/ }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/Quiet hours need a start and an end time/)).toBeTruthy();
  });
});

describe('S1.95 what the page offers', () => {
  it('shows only the tabs a person may use, and nothing to change under a read-only licence', async () => {
    answer();
    open('/account', ['ntf.preferences.read']);
    expect((await screen.findAllByRole('tab')).map((x) => x.textContent)).toEqual(['Notifications']);
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    cleanup();
    open('/account', []);
    expect(await screen.findByText('You may not change this account.')).toBeTruthy();
    cleanup();
    open('/account', RIGHTS, false);
    expect(await screen.findByText(/the licence is read-only/)).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Change the password' }) as HTMLButtonElement).disabled).toBe(true);
    expect((await screen.findByRole('button', { name: 'Add a second step' }) as HTMLButtonElement).disabled).toBe(true);
  });
});
