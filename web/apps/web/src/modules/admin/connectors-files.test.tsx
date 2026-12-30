// The file exchange manager (S1.74d4; FR-ADM-INT-05, R-2202): what runs, when and with whose rights; setting one up says what is missing before it sends; a change keeps what the form does not show;
// pause, resume and run now; what happened to each file, with the way to the import centre and the kept copy.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import FileExchangesScreen from './connectors-files';
import type { ExchangeRun, FileExchange } from '../../api/connectors-files';
import { COMPANY, json, shell, show } from './access-test-support';

const exchange = (extra: Partial<FileExchange> = {}): FileExchange => ({
  id: 'x1', name: 'Employees from the old system', companyId: COMPANY, direction: 'inbound', transport: 'folder', connectorId: null, folder: 'hr/in', ownerId: 'u9', ownerName: 'Sara Khan', filePattern: '*.csv', templateId: 't1', autoCommit: false,
  fileName: null, source: null, format: null, definition: null, frequency: 'daily', runTime: '06:30', timeZone: 'Asia/Karachi', weekday: null, monthDay: null, status: 'active', pausedReason: null, consecutiveFailures: 0,
  nextRunAt: '2026-12-27T01:30:00Z', lastRunAt: null, rowVersion: 4, content: 'import', allCompanies: false, templateName: { en: 'Staff list' }, lastErrorKey: null, ...extra,
});
const run = (extra: Partial<ExchangeRun> = {}): ExchangeRun => ({ id: 'r1', dueAt: '2026-12-26T01:30:00Z', status: 'done', fileName: 'staff.csv', sizeBytes: 2048, archived: true, importBatchId: 'b1', errorKey: null, finishedAt: null, ...extra });
const template = { id: 't1', code: 'staff', name: { en: 'Staff list' }, entityType: 'hrm.employees', format: 'csv', mode: 'create', isDefault: false, version: 1, isActive: true, rowVersion: 1, mapping: { delimiter: ',', sheet: null, headerRow: 1, columns: [] } };
const catalogue = [{ code: 'files', nameKey: 'x', connectors: [{ code: 'sftp', nameKey: 'x', setBy: 'operator', managePath: null, canCheck: true, fields: [], instances: [{ id: 'c1', name: 'Bank server', status: 'active', values: {}, secretStored: true, lastRunAt: null, lastCheck: null }] }] }];

const column = (field: string, key: string, extra = {}) => ({ field, key, fieldClass: null, access: 'visible', names: null, ...extra });
const COLUMNS = [column('companyId', 'company_id'), column('code', 'code'), column('nameI18n', 'name_i18n', { access: 'masked' }), column('rowVersion', 'row_version'), column('custom.zone', 'custom.zone', { names: { en: 'Zone', ur: 'زون' } }), column('headUserId', 'head_user_id', { fieldClass: 'personal' })];

const source = (code: string, area: string, extra = {}) => ({ code, area, alwaysHeld: false, limitedToCompany: true, ...extra });
const SOURCES = [source('org.org_units', 'org'), source('hrm.employments', 'hrm.people', { alwaysHeld: true }), source('hrm.rpt_x', 'hrm'), source('ntf.subscriptions', 'ntf', { limitedToCompany: false })];
let hold: Promise<void> | null = null; // the columns answer only after this
let failing: string | null = null;
const sent: { method: string; url: string; body: Record<string, unknown> | null }[] = [];
function open(rows: FileExchange[], runs: ExchangeRun[] = [], permissions = ['itg.file_exchanges.manage', 'itg.connectors.read', 'itg.imports.manage'], answer: () => Response | Promise<Response> = () => json(exchange()), columnsOf: unknown = COLUMNS) {
  sent.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET';
    if (method !== 'GET') { sent.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null }); return answer(); }
    if (failing && url.includes(failing)) return json({ title: 'errors.unexpected' }, 500);
    if (url.includes('/templates')) return json([template, { ...template, id: 't2', code: 'pay', name: { en: 'Pay list' }, entityType: 'hrm.pay' }]);
    if (url.endsWith('/types')) return json([{ code: 'hrm.employees', canRun: true }, { code: 'hrm.pay', canRun: false }]);
    if (url.includes('connector-catalogue')) return json(catalogue);
    if (url.endsWith('/exports/sources')) return json(SOURCES);
    if (url.includes('/exports/sources/')) { await hold; return json(columnsOf); }
    return json(url.includes('/runs') ? runs : rows);
  }));
  show('/', '/', <FileExchangesScreen />, shell(permissions));
}
afterEach(() => { failing = null; hold = null; cleanup(); vi.unstubAllGlobals(); });
const pick = async (user: ReturnType<typeof userEvent.setup>, dialog: HTMLElement, field: RegExp, option: RegExp) => {
  await user.click(within(dialog).getByRole('button', { name: field }));
  await user.click(await screen.findByRole('option', { name: option }));
};

describe('FR-ADM-INT-05 the file exchange manager', () => {
  it('shows what runs, where, when and with whose rights, and why one stopped', async () => {
    open([exchange(), exchange({ id: 'x2', name: 'Rates', content: 'exchange_rates', frequency: 'hourly', runTime: '00:15', status: 'paused', pausedReason: 'errors.file_exchange.too_many_failures' })]);
    const card = await screen.findByRole('article', { name: 'Employees from the old system' });
    expect(within(card).getByText('Sara Khan')).toBeTruthy();
    expect(within(card).getByText('*.csv')).toBeTruthy();
    expect(within(card).getByText('/hr/in')).toBeTruthy();
    expect(within(card).getByText(/Every day at 06:30/)).toBeTruthy();
    const paused = screen.getByRole('article', { name: 'Rates' });
    expect(within(paused).getByText(/three failed runs in a row/)).toBeTruthy();
    expect(within(paused).getByText(/Every hour at minute 15/)).toBeTruthy();
    expect(within(paused).queryByRole('button', { name: 'Run now' })).toBeNull();
    const user = userEvent.setup();
    await user.click(within(paused).getByRole('button', { name: 'Resume' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    await user.click(within(card).getByRole('button', { name: 'Run now' }));
    await waitFor(() => expect(sent.map((s) => s.url)).toEqual(['/api/itg/file-exchanges/x2/resume', '/api/itg/file-exchanges/x1/run']));
  });

  it('sets up an incoming exchange over SFTP, and says what is missing before it sends anything', async () => {
    open([]);
    const user = userEvent.setup();
    await screen.findByText('No file exchanges');
    await user.click(screen.getByRole('button', { name: 'New exchange' }));
    const dialog = await screen.findByRole('dialog', { name: 'New exchange' });
    expect(within(dialog).getByText(/runs with your rights/)).toBeTruthy();
    await user.type(within(dialog).getByRole('textbox', { name: /^Name/ }), 'Staff');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Choose an import template.')).toBeTruthy();
    expect(sent).toEqual([]);
    await user.click(within(dialog).getByRole('button', { name: /Import template/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Staff list (staff)']); // not what this person may not import
    await user.click(screen.getByRole('option', { name: /Staff list/ }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Files to take/ }), '*.csv');
    await user.click(within(dialog).getByRole('radio', { name: 'SFTP server' }));
    await pick(user, dialog, /^Server|Server/, /Bank server/);
    await user.type(within(dialog).getByRole('textbox', { name: /^Time/ }), '6:30');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText(/Give the time as hours and minutes/)).toBeTruthy();
    await user.clear(within(dialog).getByRole('textbox', { name: /^Time/ }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Time/ }), '06:30');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'POST', url: '/api/itg/file-exchanges', body: { name: 'Staff', companyId: COMPANY, content: 'import', direction: 'inbound', transport: 'sftp', connectorId: 'c1', folder: '', filePattern: '*.csv', templateId: 't1',
      autoCommit: false, frequency: 'daily', runTime: '06:30', weekday: null, monthDay: null, rowVersion: null } });
  });

  it('asks for a clear yes before rates are written without anybody looking', async () => {
    open([]);
    const user = userEvent.setup();
    await screen.findByText('No file exchanges');
    await user.click(screen.getByRole('button', { name: 'New exchange' }));
    const dialog = await screen.findByRole('dialog', { name: 'New exchange' });
    await user.type(within(dialog).getByRole('textbox', { name: /^Name/ }), 'Rates');
    await user.click(within(dialog).getByRole('radio', { name: 'Comes in: exchange rates' }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Files to take/ }), 'rates-*.csv');
    await user.type(within(dialog).getByRole('textbox', { name: /^Time/ }), '07:00');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Confirm that rates are written at once.')).toBeTruthy();
    expect(sent).toEqual([]);
    await user.click(within(dialog).getByRole('checkbox'));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent[0]?.body).toMatchObject({ content: 'exchange_rates', templateId: null, autoCommit: true }));
  });

  it('keeps the list, its columns and its filter when an outgoing exchange is changed, and shows a refusal in plain words', async () => {
    const out = exchange({ direction: 'outbound', content: 'export', filePattern: null, templateId: null, fileName: 'headcount', source: 'hrm.employments', format: 'xlsx', allCompanies: true, templateName: null, definition: { query: { status: 'active' }, search: null, sort: 'code', language: 'ur', columns: ['code', 'status'] } });
    open([out], [], ['itg.file_exchanges.manage', 'itg.exports.run'], () => json({ title: 'errors.file_exchange.folder_invalid' }, 400), [column('code', 'code'), column('status', 'status')]);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: /^Change/ });
    expect(within(dialog).getByText('Employments')).toBeTruthy(); // the list by its name
    await waitFor(() => expect(within(dialog).getAllByRole('checkbox')).toHaveLength(3)); // its two columns, and "only the rows of the company"
    const folder = within(dialog).getByRole('textbox', { name: /^Folder/ });
    await user.clear(folder);
    await user.type(folder, '../secret');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText(/must lie inside your own exchange folder/)).toBeTruthy();
    expect(sent[0]).toMatchObject({ method: 'PUT', url: '/api/itg/file-exchanges/x1', body: { direction: 'outbound', source: 'hrm.employments', format: 'xlsx', query: { status: 'active' }, sort: 'code', language: 'ur', columns: ['code', 'status'], rowVersion: 4 } });
    expect(sent[0]!.body).not.toHaveProperty('filePattern');
  });

  it('sets up an outgoing exchange from the lists and columns this person may export (R-2208)', async () => {
    open([], [], ['itg.file_exchanges.manage', 'itg.exports.run']);
    const user = userEvent.setup();
    await screen.findByText('No file exchanges');
    await user.click(screen.getByRole('button', { name: 'New exchange' }));
    const dialog = await screen.findByRole('dialog', { name: 'New exchange' });
    await user.type(within(dialog).getByRole('textbox', { name: /^Name/ }), 'Units for the bank');
    await user.click(within(dialog).getByRole('radio', { name: 'Goes out: a list' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Choose a list.')).toBeTruthy();
    await waitFor(() => expect(within(dialog).getByRole('button', { name: /^List|List/ })).toBeTruthy());
    await user.click(within(dialog).getByRole('button', { name: /List/ }));
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['Org units (Companies and branches)', 'Subscriptions (Notifications)']); // with the area; not one that always waits for a person, not a report without a name
    await user.click(screen.getByRole('option', { name: /^Org units/ }));
    const boxes = await within(dialog).findAllByRole('checkbox');
    expect(boxes).toHaveLength(4); // not how the system keeps the row, not the personal one
    expect(within(dialog).getByText(/Not possible here/)).toBeTruthy();
    await user.type(within(dialog).getByRole('textbox', { name: /^Start of the file name/ }), 'units');
    await user.type(within(dialog).getByRole('textbox', { name: /^Time/ }), '06:30');
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText('Choose at least one column.')).toBeTruthy();
    await user.click(within(dialog).getByRole('checkbox', { name: 'Zone' }));
    await user.click(within(dialog).getByRole('checkbox', { name: 'Code' }));
    await user.click(within(dialog).getByRole('radio', { name: 'Excel' }));
    expect(sent).toEqual([]);
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]).toMatchObject({ method: 'POST', body: { direction: 'outbound', content: 'export', source: 'org.org_units', format: 'xlsx', fileName: 'units', query: { companyId: COMPANY }, columns: ['code', 'custom.zone'], language: 'en' } });
  });

  it('X3 R-3902 says that the files leave the names of people out, and saves an exchange made with them without them', async () => {
    open([exchange({ content: 'export', direction: 'outbound', filePattern: null, templateId: null, source: 'org.org_units', format: 'csv', fileName: 'units', definition: { query: {}, columns: ['firstName', 'code'] } })], [], ['itg.file_exchanges.manage', 'itg.exports.run'], () => json(exchange()),
      [...COLUMNS, column('firstName', 'first_name', { fieldClass: 'personal', names: { en: 'First name' }, personName: true })]);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /^Change/ }));
    const dialog = await screen.findByRole('dialog');
    expect(await within(dialog).findByText(/leave the names of people out.*First name/)).toBeTruthy();
    expect(within(dialog).queryByRole('checkbox', { name: 'firstName' })).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]!.body).toMatchObject({ columns: ['code'] });
  });

  it('sends one request for a double press', async () => {
    open([exchange()], [], undefined, () => new Promise((resolve) => { setTimeout(() => resolve(json(exchange())), 50); }));
    await userEvent.dblClick(await screen.findByRole('button', { name: 'Run now' }));
    await waitFor(() => expect(sent.length).toBeGreaterThan(0));
    expect(sent).toHaveLength(1);
  });

  const EXPORTER = ['itg.file_exchanges.manage', 'itg.exports.run'];
  const outgoing = async (list: RegExp) => {
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New exchange' }));
    const dialog = await screen.findByRole('dialog', { name: 'New exchange' });
    await user.type(within(dialog).getByRole('textbox', { name: /^Name/ }), 'Units');
    await user.click(within(dialog).getByRole('radio', { name: 'Goes out: a list' }));
    await user.click(await within(dialog).findByRole('button', { name: /List/ }));
    await user.click(await screen.findByRole('option', { name: list }));
    await user.type(within(dialog).getByRole('textbox', { name: /^Start of the file name/ }), 'units');
    await user.type(within(dialog).getByRole('textbox', { name: /^Time/ }), '06:30');
    return { user, dialog };
  };

  it('M1 (R-2570): a list that shows a company but cannot be limited to one goes out with a warning and without a company filter', async () => {
    open([], [], EXPORTER);
    const { user, dialog } = await outgoing(/^Subscriptions/);
    expect(await within(dialog).findByText(/every row you may see, in all your companies/)).toBeTruthy();
    await user.click((await within(dialog).findAllByRole('checkbox'))[0]!);
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]!.body!.query).toEqual({});
  });

  it('M2 (R-2571): nothing is saved while the columns of this list and company are read, nor when that failed', async () => {
    let answer: () => void = () => undefined;
    hold = new Promise((resolve) => { answer = resolve; });
    open([], [], EXPORTER);
    const first = await outgoing(/^Org units/);
    await first.user.click(within(first.dialog).getByRole('button', { name: 'Save' }));
    expect(within(first.dialog).getByText(/not read yet, or could not be read/)).toBeTruthy();
    expect(sent).toEqual([]);
    answer();
    await first.user.click(await within(first.dialog).findByRole('checkbox', { name: 'Code' }));
    await first.user.click(within(first.dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent[0]?.body).toMatchObject({ query: { companyId: COMPANY } }));
    cleanup();
    failing = '/exports/sources/';
    open([exchange({ direction: 'outbound', content: 'export', filePattern: null, templateId: null, templateName: null, fileName: 'units', source: 'org.org_units', format: 'csv', definition: { query: { companyId: COMPANY }, columns: ['code'] } })], [], EXPORTER);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: /^Change/ });
    await waitFor(() => expect(dialog.querySelector('.erp-skeleton')).toBeNull());
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(within(dialog).getByText(/not read yet, or could not be read/)).toBeTruthy();
    expect(sent).toEqual([]);
  });

  it('M3 (R-2572): taking over names the owner until now, says that the rows may change, and shows and repairs a missing company filter', async () => {
    const out = exchange({ direction: 'outbound', content: 'export', filePattern: null, templateId: null, templateName: null, fileName: 'units', source: 'org.org_units', format: 'csv', allCompanies: true, definition: { query: { CompanyId: null, status: 'active' }, columns: ['code'] } });
    open([out], [], EXPORTER);
    const card = await screen.findByRole('article');
    expect(within(card).getByText('Org units')).toBeTruthy(); // L1: which list, and that it holds all companies
    expect(within(card).getByText('All companies the owner may see')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(within(card).getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: /^Change/ });
    expect(within(dialog).getByText(/rights of Sara Khan.*the file holds the rows you may see/)).toBeTruthy();
    expect(await within(dialog).findByText(/every row you may see, in all your companies/)).toBeTruthy();
    await user.click(within(dialog).getByRole('checkbox', { name: 'Only the rows of the company chosen above' }));
    expect(within(dialog).queryByText(/every row you may see/)).toBeNull();
    await within(dialog).findByRole('checkbox', { name: 'Code' });
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]!.body!.query).toEqual({ status: 'active', companyId: COMPANY });
    cleanup();
    open([exchange({ ownerId: 'u-me' })]);
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    expect(within(await screen.findByRole('dialog')).queryByText(/Until now it runs/)).toBeNull();
  });

  it('R2 (R-2576): says on the card why the last run failed, before the exchange is paused', async () => {
    open([exchange({ consecutiveFailures: 1, lastErrorKey: 'errors.file_exchange.kept_in' })]);
    expect(await screen.findByText('The last run failed')).toBeTruthy();
    expect(screen.getByText(/never leaves by itself/)).toBeTruthy();
  });

  it('L3: says that somebody else changed it, not to try again', async () => {
    open([exchange()], [], undefined, () => json({ title: 'errors.data.conflict' }, 409));
    const user = userEvent.setup();
    expect(await screen.findByText('Staff list')).toBeTruthy(); // L1: which template
    await user.click(screen.getByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: /^Change/ });
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText(/Somebody else changed this exchange/)).toBeTruthy();
  });

  it('names a column that is sent but not offered, so it can be taken out', async () => {
    open([exchange({ direction: 'outbound', content: 'export', filePattern: null, templateId: null, fileName: 'units', source: 'org.org_units', format: 'csv', definition: { query: {}, columns: ['code', 'secretCode'] } })], [], ['itg.file_exchanges.manage', 'itg.exports.run']);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change' }));
    const dialog = await screen.findByRole('dialog', { name: /^Change/ });
    await user.click(await within(dialog).findByRole('checkbox', { name: /^secretCode/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent[0]?.body).toMatchObject({ columns: ['code'] }));
  });

  it('says when the templates or the servers could not be read, and when the right to import is missing', async () => {
    failing = '/templates';
    open([]);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'New exchange' }));
    expect(await within(await screen.findByRole('dialog')).findByText(/went wrong|could not|unexpected/i, { selector: '.erp-banner *' })).toBeTruthy();
    cleanup();
    failing = null;
    open([], [], ['itg.file_exchanges.manage']);
    await user.click(await screen.findByRole('button', { name: 'New exchange' }));
    expect(await screen.findByText('You need the right to import to set this up.')).toBeTruthy();
  });

  it('shows what happened to each file, why one failed and where one waits', async () => {
    open([exchange()], [run(), run({ id: 'r2', status: 'attention', fileName: 'new.csv', importBatchId: 'b2', archived: false }), run({ id: 'r3', status: 'failed', fileName: null, sizeBytes: null, importBatchId: null, archived: false, errorKey: 'errors.file_exchange.server_unreachable' })]);
    await userEvent.click(await screen.findByRole('button', { name: 'What happened' }));
    const table = await screen.findByRole('table', { name: 'What happened' });
    expect(within(table).getByText('Done')).toBeTruthy();
    expect(within(table).getByText('The SFTP server could not be reached.')).toBeTruthy();
    expect(within(table).getAllByRole('link').map((a) => a.getAttribute('href'))).toEqual(['/admin/imports/batches/b2']);
    expect(within(table).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual(['Download the kept copy of staff.csv']);
  });

  it('is refused without the permission', () => {
    open([exchange()], [], []);
    expect(screen.queryByRole('article')).toBeNull();
  });
});
