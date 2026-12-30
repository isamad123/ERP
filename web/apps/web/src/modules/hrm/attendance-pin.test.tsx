// The PIN of the shared check-in screen (slice G21, R-3403 to R-3408; FR-HRM-ATT-01), fed with real answers of the server (tests/WebAnswers): the shared screen asks for it, forgets it with every answer and lets a person
// choose one with a start code; the own page says whether one is needed; HR sees who has none and gets each code to see once. A PIN or a code stands in no cache, address, title or storage.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import RULE from '../../../../../../tests/WebAnswers/kiosk-rule.json';
import TOLD from '../../../../../../tests/WebAnswers/kiosk-punch-no-pin.json';
import NONE from '../../../../../../tests/WebAnswers/own-pin-none.json';
import SET from '../../../../../../tests/WebAnswers/own-pin-set.json';
import LIST from '../../../../../../tests/WebAnswers/kiosk-pins.json';
import CODES from '../../../../../../tests/WebAnswers/kiosk-start-codes.json';
import { accessFacts } from '../../navigation/screens';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import KioskScreen from './attendance-kiosk';
import OwnPinCard from './attendance-pin';
import KioskPinsTab from './attendance-pins';

const COMPANY = '00000000-0000-7000-8000-000000000001';
const REFUSED = 'errors.hrm.attendance.kiosk_refused';
const PIN = '739154';
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const refuse = (title: string, status = 404) => json({ title, status }, status);
const REQUIRED = { ...RULE, pin: 'required', pinNeededFrom: null };
const PUNCHED = { punch: TOLD.punch, firstName: TOLD.firstName };

function shell(...permissions: string[]): ShellValue {
  const grants = permissions.map((code) => ({ code, companies: null }));
  return {
    me: { userId: 'u-me', displayName: 'Me', language: 'en', timeZone: 'Asia/Karachi', defaultCompanyId: COMPANY, companies: [{ id: COMPANY, code: 'C1', name: { en: 'First company' } }],
      permissions: grants, mfa: { required: false, methods: [], enrolBy: null }, numbers: { digits: 'western', grouping: 'international' } },
    capabilities: { modules: [], features: [], flags: [], state: 'active', nextState: null, nextStateOn: null, warnings: [] },
    facts: accessFacts([], grants, 'active'),
    can: (code: string) => permissions.includes(code),
    writable: true,
    activeCompany: null,
    setActiveCompany: () => undefined,
  };
}

const sent: { method: string; url: string; body: Record<string, unknown> | undefined }[] = [];
const posts = () => sent.filter((c) => c.method === 'POST');
let client: QueryClient;

/** Answers of GETs by the beginning of their address, and of POSTs one after the other. */
function serve(gets: Record<string, unknown>, ...answers: (() => Response)[]) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    sent.push({ method, url, body: typeof init?.body === 'string' ? JSON.parse(init.body) as Record<string, unknown> : undefined });
    if (method === 'GET') return json(gets[url.split('?')[0]!.split('/').at(-1)!]);
    return answers.shift()!();
  }));
}

function show(element: React.ReactNode, ...permissions: string[]) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MemoryRouter>
      <I18nRoot locale="en"><ToastProvider><QueryClientProvider client={client}><ShellValueProvider value={shell(...permissions)}>{element}</ShellValueProvider></QueryClientProvider></ToastProvider></I18nRoot>
    </MemoryRouter>,
  );
}

/** R-3404: nothing of a secret in the page, its fields, the caches, the address, the title or browser storage. */
function forgotten(...secrets: string[]) {
  const everywhere = [document.body.innerHTML, ...[...document.querySelectorAll('input')].map((i) => i.value), JSON.stringify(client.getQueryCache().getAll().map((q) => [q.queryKey, q.state])),
    JSON.stringify(client.getMutationCache().getAll().map((m) => m.state)), window.location.href, document.title, JSON.stringify({ ...window.localStorage }), JSON.stringify({ ...window.sessionStorage })].join('\n');
  for (const secret of secrets) expect(everywhere).not.toContain(secret);
}

const value = (label: string | RegExp) => (screen.getByLabelText(label) as HTMLInputElement).value;
const press = (name: string | RegExp) => userEvent.click(screen.getByRole('button', { name }));

beforeEach(() => { document.title = ''; });
afterEach(() => { cleanup(); vi.useRealTimers(); vi.unstubAllGlobals(); });

describe('FR-HRM-ATT-01 G21 the shared screen asks for the PIN', () => {
  it('sends number and PIN, hides what is typed, does not ask the browser to keep it, and forgets it with the answer', async () => {
    serve({ kiosk: REQUIRED }, () => json(PUNCHED, 201));
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    const pin = (await screen.findByLabelText(/^PIN/)) as HTMLInputElement;
    expect([pin.type, pin.autocomplete, pin.inputMode]).toEqual(['password', 'one-time-code', 'numeric']);
    await userEvent.type(screen.getByLabelText('Your number'), '4711');
    expect((screen.getByRole('button', { name: 'Check in' }) as HTMLButtonElement).disabled).toBe(true); // everybody needs one
    await userEvent.type(pin, '73x91-54');
    await press('Check in');
    expect(await screen.findByText(new RegExp(`Thank you, ${TOLD.firstName}`))).toBeTruthy();
    expect(posts()[0]!.body).toMatchObject({ companyId: COMPANY, badgeNo: '4711', direction: 'in', pin: PIN });
    expect(value('Your number')).toBe('');
    forgotten(PIN);
  });

  it('says one thing about everything that does not fit, keeps the number and forgets the PIN', async () => {
    serve({ kiosk: REQUIRED }, () => refuse(REFUSED));
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    await userEvent.type(await screen.findByLabelText(/^PIN/), PIN);
    await userEvent.type(screen.getByLabelText('Your number'), '4711');
    await press('Check in');
    expect(await screen.findByText(/This number and PIN do not fit together/)).toBeTruthy();
    expect(value('Your number')).toBe('4711');
    forgotten(PIN);
  });

  it('takes the number alone in the changeover and tells the person from which day a PIN is needed', async () => {
    serve({ kiosk: RULE }, () => json(TOLD, 201));
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    expect(await screen.findByText('Leave it empty if you have not chosen a PIN yet.')).toBeTruthy();
    await userEvent.type(screen.getByLabelText('Your number'), '4711');
    await press('Check in');
    expect(await screen.findByText(/You have no PIN yet\. From .+ this screen needs one/)).toBeTruthy();
    expect(posts()[0]!.body).not.toHaveProperty('pin');
  });

  it('asks for the PIN once the server says so, although it was off when the screen was opened', async () => {
    const gets: Record<string, unknown> = { kiosk: { ...RULE, pin: 'off', pinNeededFrom: null } };
    serve(gets, () => { gets.kiosk = REQUIRED; return refuse('errors.hrm.attendance.kiosk_pin_required', 400); });
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    await userEvent.type(screen.getByLabelText('Badge or PIN number'), '4711');
    expect(screen.queryByLabelText(/^PIN/)).toBeNull();
    await press('Check in');
    expect(await screen.findByLabelText(/^PIN/)).toBeTruthy();
    expect(screen.getByText('This screen asks for your number and your PIN.')).toBeTruthy();
    expect(value('Your number')).toBe('4711');
  });

  it('sends a check-in once however often it is pressed, and repeats a lost one with the same key', async () => {
    let answer!: (r: Response) => void;
    serve({ kiosk: REQUIRED });
    const fetched = vi.mocked(fetch);
    const usual = fetched.getMockImplementation()!;
    let turn = 0;
    fetched.mockImplementation((url, init) => {
      if (init?.method !== 'POST') return usual(url, init);
      sent.push({ method: 'POST', url: String(url), body: JSON.parse(init.body as string) as Record<string, unknown> });
      turn += 1;
      return turn === 1 ? Promise.reject(new TypeError('lost')) : new Promise((resolve) => { answer = resolve; });
    });
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    await userEvent.type(await screen.findByLabelText(/^PIN/), PIN);
    await userEvent.type(screen.getByLabelText('Your number'), '4711');
    await press('Check in');
    expect(await screen.findByText('The server could not be reached. Try again.')).toBeTruthy();
    forgotten(PIN);
    await userEvent.type(screen.getByLabelText(/^PIN/), PIN);
    const button = screen.getByRole('button', { name: 'Check in' });
    button.click();
    button.click();
    await waitFor(() => expect(posts()).toHaveLength(2));
    await act(async () => { answer(json(PUNCHED, 201)); });
    expect(await screen.findByText(/Thank you/)).toBeTruthy();
    expect(posts()[1]!.body!.idempotencyKey).toBe(posts()[0]!.body!.idempotencyKey);
  });

  it('never repeats a lost check-in for the next person, nor for the other direction (R-3835)', async () => {
    serve({ kiosk: { ...RULE, pin: 'off', pinNeededFrom: null } }, () => { throw new TypeError('lost'); }, () => { throw new TypeError('lost'); }, () => json(PUNCHED, 201));
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    const number = await screen.findByLabelText('Badge or PIN number');
    await userEvent.type(number, '4711');
    await press('Check in');
    await screen.findByText('The server could not be reached. Try again.');
    await press('Check out');
    await waitFor(() => expect(posts()).toHaveLength(2));
    await screen.findByText('The server could not be reached. Try again.');
    await userEvent.clear(number);
    await userEvent.type(number, '4712');
    await press('Check out');
    expect(await screen.findByText(/Thank you/)).toBeTruthy();
    expect(new Set(posts().map((p) => p.body!.idempotencyKey)).size).toBe(3);
  });

  it('takes the digits of an Urdu or Arabic keyboard in number and PIN (R-3836)', async () => {
    serve({ kiosk: REQUIRED }, () => json(PUNCHED, 201));
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    await userEvent.type(await screen.findByLabelText(/^PIN/), '۷۳۹۱۵۴');
    await userEvent.type(screen.getByLabelText('Your number'), 'K٤٧۱۱');
    await press('Check in');
    expect(await screen.findByText(/Thank you/)).toBeTruthy();
    expect(posts()[0]!.body).toMatchObject({ badgeNo: 'K4711', pin: PIN });
  });

  it('forgets what somebody typed and left', async () => {
    serve({ kiosk: REQUIRED });
    vi.useFakeTimers({ shouldAdvanceTime: true });
    show(<KioskScreen />, 'hrm.attendance.kiosk');
    const user = userEvent.setup({ advanceTimers: vi.advanceTimersByTime });
    await user.type(await screen.findByLabelText(/^PIN/), PIN);
    await user.type(screen.getByLabelText('Your number'), '4711');
    act(() => { vi.advanceTimersByTime(31_000); });
    expect(value('Your number')).toBe('');
    expect(value(/^PIN/)).toBe('');
  });
});

describe('FR-HRM-ATT-01 G21 a PIN chosen with a start code at the shared screen', () => {
  const open = async () => { show(<KioskScreen />, 'hrm.attendance.kiosk'); await userEvent.click(await screen.findByRole('button', { name: 'I have a start code from HR' })); };
  const fill = async (pin: string, again: string) => {
    for (const [label, text] of [[/^Your number/, '4711'], [/^Start code/, '50317264'], [/^New PIN/, pin], [/^Repeat the new PIN/, again]] as const) {
      const field = screen.getByLabelText(label);
      await userEvent.clear(field);
      await userEvent.type(field, text);
    }
  };

  it('checks the repeat first, sends the code and the PIN, and says to check in with it now', async () => {
    serve({ kiosk: REQUIRED }, () => json({ chosen: true }));
    await open();
    await fill('7391', '7391');
    await press('Save the PIN');
    expect(screen.getByText('Type at least 6 digits.')).toBeTruthy();
    await fill(PIN, '739155');
    await press('Save the PIN');
    expect(screen.getByText('The two PINs are not the same.')).toBeTruthy();
    expect(posts()).toHaveLength(0);
    await fill(PIN, PIN);
    await press('Save the PIN');
    expect(await screen.findByText('Your PIN is saved. Check in or out with it now.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/attendance/kiosk/pin', body: { companyId: COMPANY, badgeNo: '4711', startCode: '50317264', pin: PIN } });
    forgotten(PIN, '50317264');
  });

  it('forgets the PIN with a refusal, and says that it is not known when no answer came', async () => {
    serve({ kiosk: REQUIRED }, () => refuse('errors.hrm.attendance.kiosk_pin_easy', 400), () => { throw new TypeError('lost'); });
    await open();
    await fill('111111', '111111');
    await press('Save the PIN');
    expect(await screen.findByText(/This PIN is too easy to guess/)).toBeTruthy();
    forgotten('111111');
    await fill(PIN, PIN);
    await press('Save the PIN');
    expect(await screen.findByText(/it is not known whether your PIN was saved/)).toBeTruthy();
    forgotten(PIN);
  });
});

describe('FR-HRM-ATT-01 G21 the own page', () => {
  it('says from which day a PIN is needed, saves one and forgets it', async () => {
    const gets: Record<string, unknown> = { 'my-kiosk-pin': NONE };
    serve(gets, () => refuse('errors.hrm.attendance.kiosk_pin_easy', 400), () => { gets['my-kiosk-pin'] = SET; return json({ chosen: true }); });
    show(<OwnPinCard company={COMPANY} />, 'hrm.attendance.punch');
    expect(await screen.findByText(/You have no PIN yet\. From .+ the shared check-in screen/)).toBeTruthy();
    await press('Choose a PIN');
    const type = async (pin: string) => { await userEvent.type(screen.getByLabelText(/^New PIN/), pin); await userEvent.type(screen.getByLabelText(/^Repeat the new PIN/), pin); await press('Save the PIN'); };
    await type('111111');
    expect(await screen.findByText(/This PIN is too easy to guess/)).toBeTruthy();
    await type(PIN);
    expect(await screen.findByText('Your PIN is saved.')).toBeTruthy();
    expect(await screen.findByText(/Nobody can read it, HR included/)).toBeTruthy();
    expect(posts()[1]).toMatchObject({ url: '/api/hrm/attendance/my-kiosk-pin', body: { companyId: COMPANY, pin: PIN } });
    forgotten(PIN, '111111');
  });

  it('shows nothing while the company asks for no PIN or the person has no number', async () => {
    serve({ 'my-kiosk-pin': { ...NONE, applies: false, neededFrom: null, shortest: null } });
    show(<OwnPinCard company={COMPANY} />, 'hrm.attendance.punch');
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(screen.queryByRole('heading')).toBeNull();
  });
});

describe('FR-HRM-ATT-01 G21 HR sees who has none and gives start codes', () => {
  const none = LIST.items.find((i) => i.state === 'none' && !i.isOwn)!;
  const own = LIST.items.find((i) => i.isOwn)!;

  it('lists the people with their state and the counts, and offers no code for oneself', async () => {
    serve({ 'kiosk-pins': LIST });
    show(<KioskPinsTab company={COMPANY} />, 'hrm.kiosk_pins.manage');
    const table = await screen.findByRole('table', { name: 'People and their PIN' });
    expect(within(table).getAllByRole('row')).toHaveLength(LIST.items.length + 1);
    expect(within(table).getByText(/^Since /)).toBeTruthy();
    expect(within(table).getByText(/^Start code until /)).toBeTruthy();
    expect(screen.queryByRole('checkbox', { name: `Choose ${own.employeeNo}` })).toBeNull();
    expect(screen.getByText('This is you: choose your PIN on My attendance')).toBeTruthy();
    expect(screen.getByText(/People who never had a PIN can still check in with their number alone\. From /)).toBeTruthy();
  });

  it('shows each code once and forgets them all when the window is closed; pressing beside it does not lose them', async () => {
    serve({ 'kiosk-pins': LIST }, () => json({ ...CODES, refused: [{ employmentId: none.employmentId, error: 'errors.hrm.attendance.kiosk_pin_unknown' }] }));
    show(<KioskPinsTab company={COMPANY} />, 'hrm.kiosk_pins.manage');
    await userEvent.click(await screen.findByRole('checkbox', { name: `Choose ${none.employeeNo}` }));
    await press('Give start codes (1)');
    expect(screen.getByText(/One person gets a new start code\. A PIN or start code they have now stops working at once\./)).toBeTruthy();
    await press('Make the codes');
    const dialog = await screen.findByRole('dialog', { name: 'Start codes' });
    for (const c of CODES.codes) expect(within(dialog).getByText(c.code)).toBeTruthy();
    expect(within(dialog).getByRole('listitem').textContent).toMatch(new RegExp(`${none.employeeNo}: This person was not found`));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/attendance/kiosk-pins/start-codes', body: { employmentIds: [none.employmentId] } });
    await userEvent.keyboard('{Escape}');
    expect(screen.getByRole('dialog', { name: 'Start codes' })).toBeTruthy();
    await press('Close and forget the codes');
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    forgotten(...CODES.codes.map((c) => c.code));
  });

  it('says that the PIN is off and offers nothing', async () => {
    serve({ 'kiosk-pins': { ...LIST, pin: 'off', pinNeededFrom: null } });
    show(<KioskPinsTab company={COMPANY} />, 'hrm.kiosk_pins.manage');
    expect(await screen.findByText(/The PIN is switched off for this company/)).toBeTruthy();
    expect(screen.queryByRole('checkbox')).toBeNull();
    expect(screen.queryByRole('button', { name: /Give start codes/ })).toBeNull();
  });
});
