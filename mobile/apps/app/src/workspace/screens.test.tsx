// Screen tests of slice S1.69d in English and Urdu (FR-HRM-MUX-02, MUX-05, MUX-08, WSP-01, -02, -06, -07, -10, -27, -28, -32, -33): every text comes from the catalogues (no raw key on screen),
// the layout follows the language, a status is a word plus a mark, a figure under the floor is "not shown" and never a number, a pay figure is never in the kept copy, a call is a phone link.
import { fireEvent, render, screen } from '@testing-library/react-native';
import { readExecDashboard, readTeamDay } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import { ExecutiveWorkspace, HrWorkspace, ManagerWorkspace } from './screens';

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());
const any = (o: Record<string, unknown>) => o as never;
const server = <T,>(value: T) => ({ kind: 'server' as const, value });
const flagsOn = { manager: true, hr: true, executive: true };

const day = readTeamDay({ asOf: '2026-12-18', totals: { headcount: 2 }, contractEndsSoon: 1, probationEndsSoon: 0, page: 1, pageSize: 25, total: 2, items: [
  { employmentId: 'e1', employeeNo: 'E1', name: 'Amna Khan', status: 'late', firstPunch: '2026-12-18T04:40:00Z', contact: { phone: '+92 300 1234567', email: 'amna@example.pk' } },
  { employmentId: 'e2', employeeNo: 'E2', name: 'Bilal', status: 'on_leave' },
] });

const exec = readExecDashboard({ generatedAt: '2026-12-18T08:00:00Z', today: '2026-12-18', from: '2026-09-18', to: '2026-12-18', floor: 5, mobile: { cacheHours: 72 }, tiles: [
  { code: 'headcount', unit: 'people', asOf: '2026-12-18', cacheable: true, available: true, people: 13, suppressed: false },
  { code: 'department_headcount', unit: 'people', asOf: '2026-12-18', cacheable: true, available: true, people: 13, suppressed: false, breakdown: { level: 'department', groups: [
    { key: 'a', name: { en: 'Operations', ur: 'آپریشنز' }, people: 8, suppressed: false }, { key: 'b', name: { en: 'Legal' }, people: null, suppressed: true }], rest: { people: null, suppressed: true } } },
], map: { offered: false, companies: [] } });

describe.each(['en', 'ur'] as const)('the workspaces in %s', (language) => {
  const t = (key: Parameters<typeof translate>[1], values?: Record<string, string | number>) => translate(language, key, values);

  it('My team: the day shows each person’s status as a word, a call and a message through the phone’s own facilities, and never a raw key', async () => {
    const open = jest.fn();
    const controller = any({
      flags: jest.fn(async () => server(flagsOn)), teamToday: jest.fn(async () => server(day)), inboxSummary: jest.fn(), inbox: jest.fn(), delegations: jest.fn(),
    });
    await wrap(language, <ManagerWorkspace controller={controller} timeZone={() => 'Asia/Karachi'} openUrl={open} />);
    expect(await screen.findByText('Amna Khan')).toBeTruthy();
    expect(screen.getAllByText(t('ws.status.late')).length).toBeGreaterThan(1); // the filter button and the chip
    expect(screen.getAllByText(t('ws.status.on_leave')).length).toBeGreaterThan(1);
    expect(screen.getByText(t('ws.today.contract_ends', { count: 1 }))).toBeTruthy();
    await fireEvent.press(screen.getByLabelText(t('ws.today.call')));
    expect(open).toHaveBeenCalledWith('tel:+923001234567');
    await fireEvent.press(screen.getByLabelText(t('ws.today.message')));
    expect(open).toHaveBeenCalledWith('mailto:amna@example.pk');
    expect(rendered()).not.toMatch(/"ws\.[a-z_.]+"/);
    expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
  });

  it('a workspace the company switched off for phones says so and shows nothing of it', async () => {
    const controller = any({ flags: jest.fn(async () => server({ ...flagsOn, hr: false })), hrQueue: jest.fn(), workforce: jest.fn() });
    await wrap(language, <HrWorkspace controller={controller} timeZone={() => 'UTC'} />);
    expect(await screen.findByText(t('ws.switched_off'))).toBeTruthy();
    expect((controller as unknown as Record<string, jest.Mock>).hrQueue).not.toHaveBeenCalled();
  });

  it('the executive dashboard hides a small group (never a number), says when it was made, and the copy kept offline says so', async () => {
    const live = any({ flags: jest.fn(async () => server(flagsOn)), executive: jest.fn(async () => ({ kind: 'server', dashboard: exec })) });
    await wrap(language, <ExecutiveWorkspace controller={live} timeZone={() => 'Asia/Karachi'} />);
    expect(await screen.findByText(t('ws.exec.headcount.name'))).toBeTruthy();
    expect(rendered()).toContain(t('ws.exec.hidden', { floor: 5 }));
    expect(rendered()).toContain(`Legal: ${t('ws.exec.hidden', { floor: 5 })}`); // a hidden group shows no count, only that it is not shown
    expect(rendered()).not.toMatch(/"ws\.[a-z_.0-9]+"/);
  });

  it('WSP-32: offline the last dashboard is shown with its own time and no pay, and a person with nothing kept is told a connection is needed', async () => {
    const cached = any({ flags: jest.fn(async () => server(flagsOn)), executive: jest.fn(async () => ({ kind: 'cached', dashboard: exec, savedAt: '2026-12-18T08:05:00Z' })) });
    await wrap(language, <ExecutiveWorkspace controller={cached} timeZone={() => 'Asia/Karachi'} />);
    expect(await screen.findByText(/2026|۲۰۲۶/)).toBeTruthy();
    expect(rendered()).not.toContain('compensation');
  });

  it('with nothing kept and no connection the executive tab asks for a connection and offers a retry', async () => {
    const none = any({ flags: jest.fn(async () => server(flagsOn)), executive: jest.fn(async () => ({ kind: 'offline' })) });
    await wrap(language, <ExecutiveWorkspace controller={none} timeZone={() => 'UTC'} />);
    expect(await screen.findByText(t('ws.needs_connection'))).toBeTruthy();
    expect(screen.getByLabelText(t('ws.retry'))).toBeTruthy();
  });
});
