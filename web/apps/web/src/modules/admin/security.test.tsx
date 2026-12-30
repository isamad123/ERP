// The security pages (slice S1.98; FR-ADM-SEC-01, -03, -05, FR-ADM-ROL-05, FR-KRN-AUD-02, -03, -05, FR-HRM-REC-12): what the server answers is shown in plain words, changes send exactly what was chosen, refusals
// are the server's, a reader sees no button that changes anything, and erasing a candidate needs the tick and the typed address.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { AccessExplanation, AlertRule, FieldMark, SecurityOverview } from '../../api/security';
import EraseCandidate from '../recruitment/candidate-erase';
import AuditScreen from './audit';
import SecurityScreen from './security';
import AccessCheckScreen from './security-access';
import SecurityAlertsScreen from './security-alerts';
import SensitiveFieldsScreen from './security-fields';
import BY_NUMBER from '../../../../../../tests/WebAnswers/access-by-number.json';
import HIDDEN from '../../../../../../tests/WebAnswers/blocked-file-hidden.json';
import OWN from '../../../../../../tests/WebAnswers/blocked-file-own.json';
import BlockedFilesScreen from './security-blocked';
import { COMPANY, json, shell, show } from './access-test-support';

const ID = '01890000-0000-7000-8000-0000000000aa';
const ROLE = { id: 'r1', code: 'payroll_officer', nameI18n: { en: 'Payroll officer', ur: 'پے رول افسر' }, descriptionI18n: null, source: 'module', baselineCode: 'payroll_officer', isActive: true, rowVersion: 1 };
const ALWAYS: Record<string, unknown> = { 'GET /api/iam/roles': { items: [ROLE] }, 'GET /api/iam/people-lookup': [{ id: 'u1', displayName: 'Sana Riaz', username: 'sana' }],
      'GET /api/iam/users/u1': { id: 'u1', displayName: 'Sana Riaz', username: 'sana', status: 'active' } };
interface Sent { method: string; url: string; body: unknown }
const sent: Sent[] = [];
function serve(answers: Record<string, unknown>) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    const [path = ''] = url.split('?');
    if (method !== 'GET' || path.includes('access-') || path.includes('explain')) sent.push({ method, url, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });
    const answer = answers[`${method} ${path}`] ?? ALWAYS[`${method} ${path}`];
    return answer instanceof Response ? answer.clone() : answer === undefined ? json({ title: 'errors.data.not_found' }, 404) : json(answer);
  }));
}
const open = (element: React.ReactNode, permissions: string[], writable = true, at = '/') => show('/', at, element, shell(permissions, writable));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const overview = (extra: Partial<SecurityOverview> = {}): SecurityOverview => ({
  at: '2026-12-27T05:00:00Z', failedSignIns: { lastDay: 7, lastWeek: 31 }, lockedAccounts: 2, mfa: { activeUsers: 120, withMfa: 80, privilegedUsers: 9, privilegedWithoutMfa: 3 }, apiKeysNearExpiry: 1, apiKeyNoticeDays: 14,
  staleAccounts: 5, staleDays: 90, licence: { state: 'active', expiresOn: '2027-06-30', nextChange: null, nextState: null }, recentEvents: [{ id: 'e1', at: '2026-12-27T04:00:00Z', type: 'iam.sign_in_failed', severity: 'warning', subject: 'sana' }], ...extra,
});

describe('FR-ADM-SEC-01 the security overview', () => {
  it('shows every figure of the server with what it means, and leads to a list only for who may open it', async () => {
    serve({ 'GET /api/iam/security-dashboard': overview() });
    open(<SecurityScreen />, ['iam.security_dashboard.read', 'iam.users.read']);
    const tile = (name: string) => screen.getByRole('heading', { name }).closest('li')!;
    await screen.findByRole('heading', { name: 'Failed sign-ins' });
    expect(within(tile('Failed sign-ins')).getByText('7')).toBeTruthy();
    expect(within(tile('Failed sign-ins')).getByText(/seven days: 31/)).toBeTruthy();
    expect(within(tile('Failed sign-ins')).queryByRole('link')).toBeNull();
    expect(within(tile('Second step in use')).getByText('80 / 120')).toBeTruthy();
    expect(within(tile('Sensitive rights without a second step')).getByText('Needs attention')).toBeTruthy();
    const users = within(tile('Locked accounts')).getByRole('link', { name: 'Users' }); // what opens is the list of users, not the locked ones (R-3029)
    expect(users.getAttribute('href')).toBe('/admin/users');
    expect(within(tile('Licence')).getByText('Active')).toBeTruthy();
    expect(screen.getByText('iam.sign_in_failed')).toBeTruthy();
  });

  it('leaves the events out when the server does, and shows nothing without the right', async () => {
    serve({ 'GET /api/iam/security-dashboard': overview({ recentEvents: null }) });
    open(<SecurityScreen />, ['iam.security_dashboard.read']);
    await screen.findByRole('heading', { name: 'Licence' });
    expect(screen.queryByRole('heading', { name: 'Latest security events' })).toBeNull();
    cleanup();
    serve({});
    open(<SecurityScreen />, []);
    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(vi.mocked(fetch).mock.calls).toHaveLength(0);
  });

  it('says that the right for one company is not enough', async () => {
    const refused = json({ title: 'errors.access.forbidden' }, 403);
    serve({ 'GET /api/iam/security-dashboard': refused, 'GET /api/aud/access-log': refused, 'GET /api/aud/archives': refused, 'GET /api/iam/security-alert-rules': refused, 'GET /api/cfg/field-classifications': refused });
    for (const [page, right] of [[<SecurityScreen key="1" />, 'iam.security_dashboard.read'], [<AuditScreen key="2" />, 'aud.access_log.view'], [<AuditScreen key="3" />, 'aud.verify'], [<SecurityAlertsScreen key="4" />, 'iam.security_alerts.read'], [<SensitiveFieldsScreen key="5" />, 'cfg.field_classifications.read']] as const) {
      open(page, [right]);
      expect(await screen.findByText(/You need the right for all companies/), right).toBeTruthy();
      cleanup();
    }
  });
});

const rule = (extra: Partial<AlertRule> = {}): AlertRule => ({
  id: 'a1', code: 'night', name: 'Many wrong passwords', kind: 'repeated_failures', threshold: 20, windowMinutes: 15, recipientUserIds: ['u1'], recipientRoleCodes: ['payroll_officer'], active: true, endedAt: null,
  checkedUntil: '2026-12-27T04:00:00Z', rowVersion: 4, reaches: 3, ...extra,
});

describe('FR-ADM-SEC-03 security alerts', () => {
  const all = ['iam.security_alerts.read', 'iam.security_alerts.manage', 'iam.roles.read', 'iam.users.read'];
  it('says in words what a rule watches and who is told', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule(), rule({ id: 'a2', name: 'Old one', kind: 'licence_change', threshold: null, windowMinutes: null, endedAt: '2026-12-01T00:00:00Z', active: false })] } });
    open(<SecurityAlertsScreen />, all);
    const row = (await screen.findByText('Many wrong passwords')).closest('tr')!;
    expect(within(row).getByText('20 failed sign-ins of one account or from one address within 15 minutes')).toBeTruthy();
    expect(await within(row).findByText('Everyone with the role Payroll officer')).toBeTruthy();
    expect(await within(row).findByText('Sana Riaz')).toBeTruthy();
    const old = screen.getByText('Old one').closest('tr')!;
    expect(within(old).getByText('Ended')).toBeTruthy();
    expect(within(old).queryByRole('button')).toBeNull();
  });

  it('adds a rule with exactly what was chosen and shows a refusal in the words of the server', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [] }, 'POST /api/iam/security-alert-rules': json({ title: 'errors.security_alerts.code_taken' }, 409) });
    open(<SecurityAlertsScreen />, all);
    const user = userEvent.setup();
    await screen.findByText('No alerts of your own yet');
    await user.click(screen.getByRole('button', { name: 'Add an alert' }));
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByLabelText(/^Code/), 'exports');
    await user.type(within(dialog).getByLabelText(/^Name/), 'Big exports');
    await user.click(within(dialog).getByRole('button', { name: /What it watches/ }));
    await user.click(screen.getByRole('option', { name: 'A large or sensitive export' }));
    await user.type(within(dialog).getByLabelText(/From how many rows/), '5000');
    await user.tab();
    expect(within(dialog).queryByLabelText(/how many minutes/)).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: /Add everyone with a role/ }));
    await user.click(screen.getByRole('option', { name: /Payroll officer/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText('Another rule already has this code.')).toBeTruthy();
    expect(sent).toEqual([{ method: 'POST', url: '/api/iam/security-alert-rules', body: { code: 'exports', name: 'Big exports', kind: 'bulk_export', threshold: 5000, windowMinutes: null, recipientUserIds: [], recipientRoleCodes: ['payroll_officer'], active: true } }]);
  });

  it('FR-HRM-PRV-05 CR-247 watches many looks at positions and evidence with the number of the customer', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule({ kind: 'evidence_access', name: 'Many looks', threshold: 40, windowMinutes: null })] }, 'POST /api/iam/security-alert-rules': json({ id: 'a9' }, 201) });
    open(<SecurityAlertsScreen />, all);
    const user = userEvent.setup();
    expect(await screen.findByText('One person looks 40 times or more on one day at positions or evidence files of others')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Add an alert' }));
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByLabelText(/^Code/), 'looks');
    await user.type(within(dialog).getByLabelText(/^Name/), 'Looks');
    await user.click(within(dialog).getByRole('button', { name: /What it watches/ }));
    await user.click(screen.getByRole('option', { name: 'Many looks at positions or evidence' }));
    await user.type(within(dialog).getByLabelText(/From how many looks a day/), '25');
    await user.tab();
    expect(within(dialog).queryByLabelText(/how many minutes/)).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: /Add everyone with a role/ }));
    await user.click(screen.getByRole('option', { name: /Payroll officer/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent[0]).toMatchObject({ method: 'POST', body: { kind: 'evidence_access', threshold: 25, windowMinutes: null } }));
  });

  it('R-2810 keeps what was typed when the answer is lost, says that it is not known and reads the list again', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule()] }, 'PUT /api/iam/security-alert-rules/a1': json({}, 502), 'POST /api/iam/security-alert-rules/a1/end': json({}, 504) });
    open(<SecurityAlertsScreen />, all);
    const user = userEvent.setup();
    const reads = () => vi.mocked(fetch).mock.calls.filter(([url, init]) => url === '/api/iam/security-alert-rules' && (init?.method ?? 'GET') === 'GET').length;
    await user.click(await screen.findByRole('button', { name: 'Change: Many wrong passwords' }));
    const dialog = screen.getByRole('dialog');
    const name = within(dialog).getByLabelText(/^Name/) as HTMLInputElement;
    await user.clear(name);
    await user.type(name, 'Wrong passwords at night');
    const before = reads();
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText(/it is not known whether this was done/)).toBeTruthy();
    expect((within(dialog).getByLabelText(/^Name/) as HTMLInputElement).value).toBe('Wrong passwords at night');
    await waitFor(() => expect(reads()).toBe(before + 1));
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    await user.click(await screen.findByRole('button', { name: 'End: Many wrong passwords' }));
    await user.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'End' }));
    expect(await within(screen.getByRole('alertdialog')).findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(reads()).toBe(before + 2);
  });

  it('R-3026 R-3027 saves no rule without its numbers, and after a change by somebody else says what the rule is now and lets the person save again', async () => {
    let version = 4;
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule()] } });
    const base = vi.mocked(fetch).getMockImplementation()!;
    vi.mocked(fetch).mockImplementation(async (url, init) => {
      if (init?.method === 'PUT') {
        const body = JSON.parse(String(init.body)) as { rowVersion: number };
        sent.push({ method: 'PUT', url: String(url), body });
        if (body.rowVersion !== 5) { version = 5; return json({ title: 'errors.data.concurrency_conflict' }, 409); }
        return json({ outcome: 'done' });
      }
      return version === 5 && url === '/api/iam/security-alert-rules' ? json({ items: [rule({ rowVersion: 5, name: 'Renamed', threshold: 9 })] }) : base(url, init);
    });
    open(<SecurityAlertsScreen />, all);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change: Many wrong passwords' }));
    const dialog = screen.getByRole('dialog');
    const save = within(dialog).getByRole('button', { name: 'Save' });
    const times = within(dialog).getByLabelText(/^How many failed sign-ins/);
    await user.clear(times);
    await user.click(save);
    expect(await within(dialog).findByText(/^Enter the numbers/)).toBeTruthy();
    expect(sent).toHaveLength(0);
    await user.type(times, '30');
    await user.tab();
    await user.click(save);
    expect(await within(dialog).findByText('Somebody else changed this alert meanwhile')).toBeTruthy();
    expect(within(dialog).getByText(/It is now "Renamed": 9 failed sign-ins/)).toBeTruthy();
    await user.click(save);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(sent.map((x) => { const b = x.body as { rowVersion: number; threshold: number; name: string }; return [b.rowVersion, b.threshold, b.name]; })).toEqual([[4, 30, 'Many wrong passwords'], [5, 30, 'Many wrong passwords']]);
  });

  it('R-3030 marks an alert that reaches nobody and a person whose account is not active', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule({ recipientRoleCodes: [], reaches: 0 })] }, 'GET /api/iam/users/u1': { id: 'u1', displayName: 'Sana Riaz', username: 'sana', status: 'disabled' } });
    open(<SecurityAlertsScreen />, all);
    expect(await screen.findByText('Tells nobody now')).toBeTruthy();
    expect(await screen.findByText('Sana Riaz (account not active, is not told)')).toBeTruthy();
  });

  it('switches a rule off and ends it after saying what that means; a reader sees no button', async () => {
    serve({ 'GET /api/iam/security-alert-rules': { items: [rule()] }, 'PUT /api/iam/security-alert-rules/a1': { outcome: 'done' }, 'POST /api/iam/security-alert-rules/a1/end': { outcome: 'done' } });
    open(<SecurityAlertsScreen />, all);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Switch off: Many wrong passwords' }));
    expect(screen.getByText(/It tells nobody until it is switched on again/)).toBeTruthy();
    await user.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'Switch off' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]!.body).toEqual({ active: false, rowVersion: 4 });
    await waitFor(() => expect(screen.queryByRole('alertdialog')).toBeNull());
    await user.click(screen.getByRole('button', { name: 'End: Many wrong passwords' }));
    await user.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'End' }));
    await waitFor(() => expect(sent[1]?.url).toBe('/api/iam/security-alert-rules/a1/end'));
    cleanup();
    open(<SecurityAlertsScreen />, ['iam.security_alerts.read']);
    await screen.findByText('Many wrong passwords');
    expect(screen.queryByRole('button')).toBeNull();
  });
});

const explained = (extra: Partial<AccessExplanation> = {}): AccessExplanation => ({
  userId: 'u1', permission: 'iam.roles.read', resource: 'iam.roles', recordId: null, allowed: true, field: null, fieldClass: null, fieldLevel: null,
  roles: [{ roleId: 'r1', roleCode: 'payroll_officer', source: 'group:finance', companyId: null, validFrom: '2026-01-01', validTo: null, holdsPermission: true, scope: 'own', reachesRecord: null, fieldLevel: null, fieldRule: null, changesField: null }], accountActive: true, changesField: null, ...extra,
});
const catalogue = [{ code: 'iam.roles.read', module: 'iam', resource: 'iam.roles', action: 'read', descriptionKey: 'nothing.here', isSensitive: false, roles: [] }];

describe('FR-ADM-ROL-05 who can do what', () => {
  const all = ['iam.access.explain', 'iam.permissions.read', 'iam.roles.read', 'iam.access.preview'];
  async function ask(record?: string) {
    const user = userEvent.setup();
    await user.type(await screen.findByRole('combobox', { name: 'Person' }), 'Sana');
    await user.click(await screen.findByRole('option', { name: /Sana Riaz/ }));
    await user.type(await screen.findByRole('combobox', { name: 'What they want to do' }), 'roles');
    await user.click(await screen.findByRole('option', { name: /iam.roles.read/ }));
    if (record) await user.type(await screen.findByLabelText(/^One record of/), record);
    return user;
  }

  it('answers in one sentence and names the role that gives it, how it is held and which records it reaches', async () => {
    serve({ 'GET /api/iam/permission-catalog': catalogue, 'GET /api/iam/access-explain': explained() });
    open(<AccessCheckScreen />, all);
    const user = await ask();
    await user.click(screen.getByRole('button', { name: 'Ask' }));
    expect(await screen.findByText(/Sana Riaz may do this: iam.roles.read\./)).toBeTruthy();
    expect(screen.getByText(/only for the records their roles reach/)).toBeTruthy();
    const row = (await screen.findByText('Payroll officer')).closest('tr')!;
    expect(within(row).getByText('through the group finance')).toBeTruthy();
    expect(within(row).getByText('Their own')).toBeTruthy();
    expect(sent.at(-1)!.url).toBe('/api/iam/access-explain?userId=u1&permission=iam.roles.read');
  });

  it('asks about one record, refuses a wrong identifier before sending and says what "not found" may mean', async () => {
    serve({ 'GET /api/iam/permission-catalog': catalogue });
    open(<AccessCheckScreen />, all);
    const user = await ask('nonsense');
    expect(screen.getByText('Enter a valid record identifier.')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Ask' }) as HTMLButtonElement).disabled).toBe(true);
    await user.clear(screen.getByLabelText(/^One record of/));
    await user.type(screen.getByLabelText(/^One record of/), ID);
    await user.click(screen.getByRole('button', { name: 'Ask' }));
    expect(await screen.findByText(/or you may not see it/)).toBeTruthy();
    expect(sent.at(-1)!.url).toContain(`recordId=${ID}`);
  });

  it('R-3021 says of a field what the server would really do, and first that the account is not active', async () => {
    const answer = (changesField: boolean | null, extra: Partial<AccessExplanation> = {}) => explained({ field: 'code', fieldLevel: 'editable', changesField, roles: [{ ...explained().roles[0]!, fieldLevel: 'editable', fieldRule: 'default', changesField }], ...extra });
    for (const [given, words, inactive] of [
      [answer(false, { accountActive: false }), ': can be read, not changed.', true], [answer(true), ': can be read and changed.', false], [answer(null), ': can be read; another function decides whether it can be changed.', false],
    ] as const) {
      serve({ 'GET /api/iam/permission-catalog': catalogue, 'GET /api/iam/access-explain': given });
      open(<AccessCheckScreen />, all);
      const user = await ask();
      await user.click(screen.getByRole('button', { name: 'Ask' }));
      expect((await screen.findByText(/^The field /)).textContent).toContain(words);
      expect(screen.queryByText(/^This account is not active/) !== null).toBe(inactive);
      cleanup();
    }
  });

  it('says no with the reason when no role reaches the record', async () => {
    serve({ 'GET /api/iam/permission-catalog': catalogue, 'GET /api/iam/access-explain': explained({ recordId: ID, allowed: false, field: 'code', fieldClass: 'personal', fieldLevel: 'hidden', roles: [{ ...explained().roles[0]!, reachesRecord: false, fieldLevel: 'hidden', fieldRule: '*.class:personal' }] }) });
    open(<AccessCheckScreen />, all);
    const user = await ask(ID);
    await user.click(screen.getByRole('button', { name: 'Ask' }));
    expect(await screen.findByText(/No role both gives the right and reaches the record/)).toBeTruthy();
    expect(screen.getByText(/: not shown\. It is marked as: Personal\./)).toBeTruthy();
    expect(screen.getByText('rule for this kind of data')).toBeTruthy();
  });
});

describe('FR-KRN-AUD-02 who looked, FR-KRN-AUD-03 and -05 is it complete', () => {
  it('lists who looked, with names, and opens for somebody who holds only that right', async () => {
    serve({ 'GET /api/aud/access-log': { items: [{ id: 'l1', occurredAt: '2026-12-27T04:00:00Z', actorUserId: 'u1', actorName: 'Sana Riaz', actorKind: 'user', entityType: 'iam.users', entityId: ID, fields: ['email'], action: 'export', rowCount: 12 }], next: null } });
    open(<AuditScreen />, ['aud.access_log.view']);
    const row = (await screen.findByText('Sana Riaz')).closest('tr')!;
    expect(screen.getAllByRole('tab').map((x) => x.textContent)).toEqual(['Who looked']);
    expect(within(row).getByText('Exported')).toBeTruthy();
    expect(within(row).getByText(ID)).toBeTruthy();
    expect(within(row).getByText('12')).toBeTruthy();
    const user = userEvent.setup();
    await user.type(screen.getByLabelText(/^Table/), 'iam.users');
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(sent.at(-1)!.url).toBe('/api/aud/access-log?entityType=iam.users&limit=50'));
  });

  it('R-3020 names the vendor and a connected system for what they are; only the system is "System"', async () => {
    const look = (id: string, actorKind: string, actorName: string | null) => ({ id, occurredAt: '2026-12-27T04:00:00Z', actorUserId: ID, actorName, actorKind, entityType: 'iam.users', entityId: null, fields: ['email'], action: 'view', rowCount: 1 });
    serve({ 'GET /api/aud/access-log': { items: [look('l1', 'support', 'Vera of the vendor'), look('l2', 'api_client', 'Payroll bridge'), look('l3', 'system', null), look('l4', 'unknown', null)], next: null } });
    open(<AuditScreen />, ['aud.access_log.view']);
    const table = await screen.findByRole('table');
    const who = within(table).getAllByRole('row').slice(1).map((r) => within(r).getAllByRole('cell')[0]!.textContent);
    expect(who).toEqual(['Vendor support: Vera of the vendor', 'Connected system: Payroll bridge', 'System', `Unknown ${ID}`]);
  });

  it('R-3031 finds somebody who has left, and does not search with a name that was typed but not chosen', async () => {
    serve({ 'GET /api/aud/access-log': { items: [], next: null }, 'GET /api/iam/user-overview': { items: [{ id: 'u9', displayName: 'Left Longago', username: 'left', status: 'disabled' }], next: null } });
    open(<AuditScreen />, ['aud.access_log.view', 'iam.users.read']);
    const user = userEvent.setup();
    const who = await screen.findByRole('combobox', { name: 'Who looked' });
    await user.type(who, 'Lef');
    await user.click(screen.getByLabelText(/^Table/));
    const before = sent.length;
    await user.click(screen.getByRole('button', { name: 'Search' }));
    expect(screen.getByText('Choose the person from the list.')).toBeTruthy();
    expect(sent).toHaveLength(before);
    await user.clear(who);
    await user.type(who, 'Lef');
    await user.click(await screen.findByRole('option', { name: /Left Longago.*not active/ }));
    expect(screen.queryByText('Choose the person from the list.')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(sent.at(-1)!.url).toBe('/api/aud/access-log?userId=u9&limit=50'));
  });

  it('R-3032 offers no check while the licence allows reading only', async () => {
    serve({ 'GET /api/aud/archives': [] });
    open(<AuditScreen />, ['aud.verify'], false);
    expect(await screen.findByText(/cannot run while the licence allows reading only/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Check' })).toBeNull();
  });

  it('checks an archived month and says what was found; the range check needs both days', async () => {
    const archive = { id: 'm1', table: 'change_log', month: '2016-05-01', rows: 1200, archivedAt: '2026-06-01T00:00:00Z', verifiedAt: '2026-12-01T00:00:00Z', verification: { ok: false, problems: ['file_changed'] }, droppedAt: '2026-07-01T00:00:00Z' };
    serve({ 'GET /api/aud/archives': [archive], 'POST /api/aud/archives/m1/verify': { id: 'm1', ok: false, rowsChecked: 0, problems: ['file_changed'] } });
    open(<AuditScreen />, ['aud.verify']);
    expect(await screen.findByText('May 2016')).toBeTruthy();
    expect(screen.getByText('The archive file was changed')).toBeTruthy();
    expect((screen.getByRole('button', { name: 'Check' }) as HTMLButtonElement).disabled).toBe(true);
    await userEvent.setup().click(screen.getByRole('button', { name: 'Check again: Changes, May 2016' }));
    expect(await screen.findByText(/The archive does not pass the check/)).toBeTruthy();
    expect(sent.at(-1)).toMatchObject({ method: 'POST', url: '/api/aud/archives/m1/verify' });
  });

  it('shows a broken history as broken, with the first place and every finding in words', async () => {
    serve({ 'GET /api/aud/archives': [], 'POST /api/aud/verify': { from: '2026-12-01', to: '2026-12-20', intact: false, rowsChecked: 40, daysChecked: 2, brokenRowId: ID, brokenAt: '2026-12-02T10:00:00Z', problem: 'row_changed', controlPlaneCompared: false, findings: [`row_changed: ${ID}`, 'rows_missing: 2026-12-03 has an anchor but no rows'] } });
    open(<AuditScreen />, ['aud.verify']);
    const user = userEvent.setup();
    for (const [group, day] of [['First day', '01'], ['Last day', '20']] as const) {
      const [d, m, y] = within(await screen.findByRole('group', { name: new RegExp(`^${group}`) })).getAllByRole('spinbutton');
      const parts: Record<string, string> = { day, month: '12', year: '2026' };
      for (const s of [d!, m!, y!]) { await user.click(s); await user.keyboard(parts[s.getAttribute('data-type') ?? ''] ?? ''); }
    }
    await user.click(screen.getByRole('button', { name: 'Check' }));
    expect(await screen.findByText('Not complete')).toBeTruthy();
    expect(screen.getByText('An entry was changed')).toBeTruthy();
    expect(screen.getByText('Entries of a day are missing')).toBeTruthy();
    expect(sent.at(-1)!.body).toEqual({ from: '2026-12-01', to: '2026-12-20' });
  });
});

const mark = (extra: Partial<FieldMark> = {}): FieldMark => ({ id: 'f1', resource: 'iam.users', fieldKey: 'language', designClass: null, fieldClass: 'personal', reason: 'Works council', createdAt: '2026-12-01T00:00:00Z', createdBy: 'u1', endedAt: null, pendingEndRequestId: null, ...extra });

describe('FR-ADM-SEC-05 sensitive fields', () => {
  const all = ['cfg.field_classifications.read', 'cfg.field_classifications.manage', 'iam.roles.read', 'iam.access.preview'];
  it('marks a field with a reason, and shows the refusal of the server', async () => {
    serve({ 'GET /api/cfg/field-classifications': { items: [] }, 'GET /api/iam/roles/r1/field-preview': { resource: 'iam.users', roleId: 'r1', fields: [{ field: 'email', fieldClass: 'personal', access: 'editable' }, { field: 'row_version', fieldClass: null, access: 'editable' }, { field: 'custom.shoe', fieldClass: null, access: 'editable' }] },
      'POST /api/cfg/field-classifications': json({ title: 'errors.field_classes.not_tighter' }, 400) });
    open(<SensitiveFieldsScreen />, all);
    const user = userEvent.setup();
    await screen.findByText('You have marked no field yet');
    await user.click(screen.getByRole('button', { name: 'Mark a field' }));
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByRole('combobox', { name: 'List' }), 'iam.users');
    await user.click(await screen.findByRole('option', { name: /iam\.users$/ }));
    await user.click(await within(dialog).findByRole('button', { name: /^.*Field/ }));
    const options = screen.getAllByRole('option');
    expect(options).toHaveLength(1); // neither a custom field nor bookkeeping is offered
    await user.click(options[0]!);
    await user.click(within(dialog).getByRole('button', { name: /Mark it as/ }));
    await user.click(screen.getByRole('option', { name: /^Personal/ }));
    await user.type(within(dialog).getByLabelText(/^Why/), 'Works council');
    await user.click(within(dialog).getByRole('button', { name: 'Mark as sensitive' }));
    expect(await within(dialog).findByText(/A field can be given a class only when it has none/)).toBeTruthy();
    expect(sent).toEqual([{ method: 'POST', url: '/api/cfg/field-classifications', body: { resource: 'iam.users', fieldKey: 'email', fieldClass: 'personal', reason: 'Works council' } }]);
  });

  it('R-3028 says so when the roles cannot be read, and tries again', async () => {
    const answers: Record<string, unknown> = { 'GET /api/cfg/field-classifications': { items: [] }, 'GET /api/iam/roles': json({ title: 'errors.http' }, 500), 'GET /api/iam/roles/r1/field-preview': { resource: 'iam.users', roleId: 'r1', fields: [{ field: 'email', fieldClass: 'personal', access: 'editable' }] } };
    serve(answers);
    open(<SensitiveFieldsScreen />, all);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Mark a field' }));
    const dialog = screen.getByRole('dialog');
    await user.type(within(dialog).getByRole('combobox', { name: 'List' }), 'iam.users');
    await user.click(await screen.findByRole('option', { name: /iam\.users$/ }));
    const again = await within(dialog).findByRole('button', { name: 'Try again' });
    answers['GET /api/iam/roles'] = { items: [ROLE] };
    await user.click(again);
    expect(await within(dialog).findByRole('button', { name: /^.*Field/ })).toBeTruthy();
  });

  it('ends a mark only through a second person and says so; one that waits offers nothing', async () => {
    serve({ 'GET /api/cfg/field-classifications': { items: [mark(), mark({ id: 'f2', fieldKey: 'time_zone', pendingEndRequestId: 'q1' })] }, 'POST /api/cfg/field-classifications/f1/end': json({ outcome: 'pending', requestId: 'q2' }, 202) });
    open(<SensitiveFieldsScreen />, all);
    const user = userEvent.setup();
    expect(await screen.findByText('End waits for a second person')).toBeTruthy();
    const ends = screen.getAllByRole('button', { name: /^End:/ });
    expect(ends).toHaveLength(1);
    await user.click(ends[0]!);
    const dialog = screen.getByRole('alertdialog');
    await user.type(within(dialog).getByRole('textbox'), 'No longer needed');
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await screen.findByText(/Sent\. Nothing changes until a second person approves it/)).toBeTruthy();
    expect(sent[0]!.body).toEqual({ reason: 'No longer needed' });
    cleanup();
    open(<SensitiveFieldsScreen />, ['cfg.field_classifications.read']);
    await screen.findByText('End waits for a second person');
    expect(screen.queryByRole('button')).toBeNull();
  });
});

describe('R-2810 a lost answer about a mark', () => {
  it('leaves the reason in place and never says that nothing was done', async () => {
    serve({ 'GET /api/cfg/field-classifications': { items: [mark()] }, 'POST /api/cfg/field-classifications/f1/end': json({}, 502) });
    open(<SensitiveFieldsScreen />, ['cfg.field_classifications.read', 'cfg.field_classifications.manage']);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /^End:/ }));
    const dialog = screen.getByRole('alertdialog');
    await user.type(within(dialog).getByRole('textbox'), 'No longer needed');
    await user.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    expect(await within(dialog).findByText(/it is not known whether this was done/)).toBeTruthy();
    expect((within(dialog).getByRole('textbox') as HTMLTextAreaElement).value).toBe('No longer needed');
  });
});

describe('FR-HRM-REC-12 erasing a candidate', () => {
  const candidate = { id: 'c1', firstName: 'Zara', lastName: 'Khan', email: 'zara@example.test', source: null, lastAppliedAt: null, applications: 2 };
  const done = vi.fn();
  const erase = () => { done.mockClear(); open(<EraseCandidate candidate={candidate} name="Zara Khan" onClose={() => undefined} onDone={done} />, ['hrm.candidates.erase']); };
  async function confirm(typed: string) {
    const user = userEvent.setup();
    const dialog = await screen.findByRole('alertdialog');
    const button = within(dialog).getByRole('button', { name: 'Erase for good' }) as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    await user.click(within(dialog).getByRole('checkbox'));
    expect(button.disabled).toBe(true);
    await user.type(within(dialog).getByLabelText(/^Type the candidate's e-mail address/), typed);
    return { user, dialog, button };
  }

  it('lists what goes and what stays, and needs the tick and the right address', async () => {
    serve({ 'POST /api/hrm/recruitment/candidates/c1/erase': { erased: true } });
    erase();
    const { user, dialog, button } = await confirm('someone@example.test');
    expect(within(dialog).getByRole('region', { name: 'What goes' })).toBeTruthy();
    expect(within(dialog).getByRole('region', { name: 'What stays, without a name' })).toBeTruthy();
    expect(within(dialog).getByText(/2 applications of this person end/)).toBeTruthy();
    expect(button.disabled).toBe(true);
    const box = within(dialog).getByLabelText(/^Type the candidate's e-mail address/);
    await user.clear(box);
    await user.type(box, ' ZARA@example.test');
    await user.click(button);
    expect(await screen.findByText('The data is erased.')).toBeTruthy();
    expect(sent).toEqual([{ method: 'POST', url: '/api/hrm/recruitment/candidates/c1/erase', body: { reason: '' } }]);
    expect(done).toHaveBeenCalledTimes(1);
  });

  it('R-3022 cannot be closed while it runs, and then tells what came of it', async () => {
    for (const [answer, words] of [[json({}, 502), /it is not known whether this was done/], [json({ title: 'errors.hrm.candidate.legal_hold' }, 409), /under legal hold/]] as const) {
      let finish: (r: Response) => void = () => undefined;
      vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { finish = resolve; })));
      const closed = vi.fn();
      open(<EraseCandidate candidate={candidate} name="Zara Khan" onClose={closed} onDone={done} />, ['hrm.candidates.erase']);
      const { user, dialog, button } = await confirm('zara@example.test');
      await user.click(button);
      expect(await within(dialog).findByText(/It can no longer be stopped/)).toBeTruthy();
      const cancel = within(dialog).getByRole('button', { name: 'Cancel' }) as HTMLButtonElement;
      expect(cancel.disabled).toBe(true);
      await user.click(cancel);
      await user.keyboard('{Escape}');
      expect(closed).not.toHaveBeenCalled();
      finish(answer);
      expect(await within(dialog).findByText(words)).toBeTruthy();
      expect(cancel.disabled).toBe(false);
      cleanup();
    }
  });

  it('shows the refusal of the server, and after an unclear answer that it is not known whether it was done', async () => {
    serve({ 'POST /api/hrm/recruitment/candidates/c1/erase': json({ title: 'errors.hrm.candidate.legal_hold' }, 409) });
    erase();
    const first = await confirm('zara@example.test');
    await first.user.click(first.button);
    expect(await screen.findByText(/A file of this candidate is under legal hold/)).toBeTruthy();
    cleanup();
    serve({ 'POST /api/hrm/recruitment/candidates/c1/erase': json({}, 502) });
    erase();
    const second = await confirm('zara@example.test');
    await second.user.click(second.button);
    expect(await screen.findByText(/it is not known whether this was done/)).toBeTruthy();
    expect(done).toHaveBeenCalledTimes(1); // the list is read again whatever happened
  });
});

describe('G26 B117 FR-ADM-ROL-05 an employee the asker cannot read, by number', () => {
  it('sends the number and the company, and answers yes or no without anything of the record', async () => {
    const people = [{ code: 'hrm.employments.read', module: 'hrm', resource: 'hrm.employments', action: 'read', descriptionKey: 'nothing.here', isSensitive: false, roles: [] }];
    serve({ 'GET /api/iam/permission-catalog': people, 'GET /api/iam/access-explain': BY_NUMBER });
    open(<AccessCheckScreen />, ['iam.access.explain', 'iam.permissions.read', 'iam.roles.read']);
    const user = userEvent.setup();
    await user.type(await screen.findByRole('combobox', { name: 'Person' }), 'Sana');
    await user.click(await screen.findByRole('option', { name: /Sana Riaz/ }));
    await user.type(await screen.findByRole('combobox', { name: 'What they want to do' }), 'employments');
    await user.click(await screen.findByRole('option', { name: /hrm.employments.read/ }));
    await user.type(await screen.findByRole('textbox', { name: 'Employee number' }), BY_NUMBER.recordNumber);
    await user.click(screen.getByRole('button', { name: 'Ask' }));
    expect(await screen.findByText(/may also mean that there is no employee with this number/)).toBeTruthy();
    expect(screen.getByText('Yes', { selector: '.erp-banner *' })).toBeTruthy();
    expect(sent.at(-1)!.url).toBe(`/api/iam/access-explain?userId=u1&permission=hrm.employments.read&companyId=${COMPANY}&recordNumber=${BY_NUMBER.recordNumber}`);
  });
});

describe('G26 B115 FR-KRN-DOC-03 the files the virus scan blocked', () => {
  it('names a file for whoever may know it and says for the others only that there is one', async () => {
    serve({ 'GET /api/doc/attachments/blocked': { files: [OWN, { ...HIDDEN, ownerType: 'hrm.employee_documents' }], more: false } });
    open(<BlockedFilesScreen />, []);
    const own = (await screen.findByRole('rowheader', { name: OWN.fileName })).closest('tr')!;
    expect(within(own).getByText('you')).toBeTruthy();
    const hidden = screen.getByRole('rowheader', { name: 'Name not shown' }).closest('tr')!;
    expect(hidden.textContent).not.toContain('port.kind');
    expect(screen.getByText('The name is shown to whoever may read the record.')).toBeTruthy();
  });

  it('says that there is none, and offers to read again when it cannot be read', async () => {
    serve({ 'GET /api/doc/attachments/blocked': { files: [], more: false } });
    open(<BlockedFilesScreen />, []);
    expect(await screen.findByText('No file is blocked')).toBeTruthy();
    cleanup();
    serve({});
    open(<BlockedFilesScreen />, []);
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
  });
});
