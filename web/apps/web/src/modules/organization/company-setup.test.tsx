// Company set-up and the keeping of files (slice S1.97; FR-KRN-ORG-05, ORG-07, DOC-04, FR-HRM-EMP-06): financial years with the moves of a period and the plain warning before closing for good, ownership with exact
// percentages, banks by the engine, files due for review and on hold, and the tick before a rule may destroy files; the two small ones: a leave restriction deleted, a critical role changed; a site changed.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/companySetup.en.json';
import ur from '@erp/i18n/messages/companySetup.ur.json';
import { COMPANY, json, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import type { ShellValue } from '../../shell/context';
import FilesScreen from '../admin/company-files';
import LeaveRestrictionsScreen from '../hrm/leave-restrictions';
import SitesScreen from '../hrm/sites';
import SuccessionScreen from '../hrm/succession';
import BanksScreen from './company-banks';
import OwnershipScreen from './company-ownership';
import FinancialYearsScreen from './company-years';

const OTHER = '00000000-0000-7000-8000-000000000002';
/** Somebody of two companies. */
const two = (permissions: string[], writable = true): ShellValue => {
  const value = shell(permissions, writable);
  return { ...value, me: { ...value.me, companies: [...value.me.companies, { id: OTHER, code: 'C2', name: { en: 'Second company' } }] } };
};
const day = async (label: RegExp, iso: string) => {
  const [year, month, date] = iso.split('-') as [string, string, string];
  const group = within(screen.getByRole('group', { name: label }));
  for (const [part, text] of [['month', month], ['day', date], ['year', year]] as const) { await userEvent.click(group.getByRole('spinbutton', { name: new RegExp(`^${part}`, 'i') })); await userEvent.keyboard(text); }
};
const dialog = () => within(screen.getByRole(screen.queryByRole('alertdialog') ? 'alertdialog' : 'dialog'));
const choose = async (label: RegExp, option: string | RegExp) => { await userEvent.click(dialog().getByRole('button', { name: label })); await userEvent.click(await screen.findByRole('option', { name: option })); };
const written = (method: string, part: string) => String(vi.mocked(fetch).mock.calls.find((c) => (c[1] as RequestInit | undefined)?.method === method && String(c[0]).includes(part))?.[1]?.body ?? '');
const writes = () => sent.filter((c) => c.method !== 'GET');

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-KRN-ORG-05 financial years', () => {
  const CALENDAR = { id: 'k1', companyId: COMPANY, code: 'MAIN', nameI18n: { en: 'Main calendar' }, pattern: 'monthly', startMonth: 7, adjustmentPeriods: 1, isActive: true, rowVersion: 1 };
  const PERIOD = (number: number, status: string, o: Record<string, unknown> = {}) => ({ id: `p${number}`, companyId: COMPANY, calendarId: 'k1', fiscalYear: 2027, number, isAdjustment: number > 12, startsOn: `2026-${String(6 + number).padStart(2, '0')}-01`, endsOn: `2026-${String(6 + number).padStart(2, '0')}-28`, status, closedAt: null, closedBy: null, closeReason: null, rowVersion: number, ...o });
  const PERIODS = [PERIOD(1, 'closed', { closedAt: '2026-08-10T08:00:00Z', closeReason: 'Accounts signed' }), PERIOD(2, 'soft_closed'), PERIOD(3, 'open'), PERIOD(4, 'future')];
  const serveYears = (extra?: (m: string, u: string, b: Body) => Response | undefined) => serve((m, u, b) => extra?.(m, u, b) ?? (u.includes('/fiscal-calendars?') ? json({ items: [CALENDAR], next: null }) : u.includes('/fiscal-periods?') ? json({ items: PERIODS, next: null }) : json({ status: 'done' })));
  const MANAGE = ['org.fiscal_calendars.read', 'org.fiscal_calendars.manage'];

  it('shows each period with its state and offers only the moves that state has', async () => {
    serveYears();
    show(<FinancialYearsScreen />, shell(MANAGE));
    const table = await screen.findByRole('table', { name: 'Periods of 2027' });
    const actions = (name: string) => within(within(table).getByRole('rowheader', { name }).closest('tr') as HTMLElement).queryAllByRole('button').map((b) => b.textContent);
    expect(actions('Period 1')).toEqual([]);
    expect(actions('Period 2')).toEqual(['Open again', 'Close for good']);
    expect(actions('Period 3')).toEqual(['Close for now']);
    expect(actions('Period 4')).toEqual(['Open']);
    expect(within(table).getByText(/Accounts signed/)).toBeTruthy();
    expect(screen.getByText(/The year starts in July. 1 adjustment period/)).toBeTruthy();
  });

  it('closing for good says first that it cannot be undone, and needs a reason', async () => {
    serveYears();
    show(<FinancialYearsScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Close for good: Period 2' }));
    expect(dialog().getByText('This cannot be undone')).toBeTruthy();
    expect(dialog().getByText(/never opened again/)).toBeTruthy();
    await userEvent.click(dialog().getByRole('button', { name: 'Close for good' }));
    expect(writes().length).toBe(0);
    await userEvent.type(dialog().getByRole('textbox', { name: /Why the period is closed/ }), 'Audited');
    await userEvent.click(dialog().getByRole('button', { name: 'Close for good' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ url: '/api/org/fiscal-periods/p2/status', body: { status: 'closed', reason: 'Audited', rowVersion: 2 } }));
  });

  it('opens a period again without a warning, and says a refusal in the server\'s words', async () => {
    serveYears((m) => (m === 'POST' ? problem('errors.org.fiscal_status', 400) : undefined));
    show(<FinancialYearsScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Open again: Period 2' }));
    expect(dialog().queryByText('This cannot be undone')).toBeNull();
    await userEvent.click(dialog().getByRole('button', { name: 'Open again' }));
    expect(await screen.findByText(/only a soft-closed period can be reopened/)).toBeTruthy();
    expect(writes()[0]?.body).toEqual({ status: 'open', reason: null, rowVersion: 2 });
  });

  it('sets up the next year from where the last one ended, and a new calendar without any value proposed', async () => {
    serveYears();
    show(<FinancialYearsScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Set up a year' }));
    expect(dialog().queryByRole('switch')).toBeNull(); // a year of months has no 53rd week
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ url: '/api/org/fiscal-calendars/k1/years', body: { fiscalYear: 2028, startsOn: '2026-10-29', fiftyThreeWeeks: false } }));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a calendar' }));
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    expect(dialog().getAllByText('This is needed.').length).toBeGreaterThan(2);
    await userEvent.type(dialog().getByRole('textbox', { name: /Code/ }), 'WEEKS');
    await userEvent.type(dialog().getByRole('textbox', { name: /Name.*English/ }), 'Weeks');
    await choose(/How the year is divided$/, 'Thirteen periods of four weeks');
    await choose(/First month of the year$/, 'January');
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(writes()[1]?.body).toEqual({ companyId: COMPANY, code: 'WEEKS', name: { en: 'Weeks' }, pattern: 'thirteen_periods', startMonth: 1, adjustmentPeriods: 0 }));
  });

  it('R-2810 a lost answer is not told as "not done"; the page is read again, and what was typed stays even when that fails too', async () => {
    let gone = false;
    serveYears((m) => { if (m !== 'GET') { gone = true; throw new TypeError('network'); } return gone ? problem('errors.server', 503) : undefined; });
    show(<FinancialYearsScreen />, shell(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Set up a year' })); // this dialog stands inside the list
    const before = sent.length;
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    expect(await dialog().findByText(/not known whether this was done/)).toBeTruthy();
    await vi.waitFor(() => expect(sent.slice(before).filter((c) => c.method === 'GET').length).toBeGreaterThan(0));
    expect(await screen.findAllByText(/could not be read again/)).toBeTruthy();
    expect((dialog().getByRole('textbox', { name: /Financial year/ }) as HTMLInputElement).value).toBe('2028');
    expect(screen.getByRole('table', { name: 'Periods of 2027', hidden: true })).toBeTruthy();
  });

  it('a reader changes nothing, and somebody without the right is told so', async () => {
    serveYears();
    show(<FinancialYearsScreen />, shell(['org.fiscal_calendars.read']));
    await screen.findByRole('table');
    expect(screen.queryByRole('button', { name: /Close|Open|Set up|Add/ })).toBeNull();
    cleanup();
    show(<FinancialYearsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
  });
});

describe('FR-KRN-ORG-07 ownership of companies', () => {
  const LINK = { id: 'o1', parentCompanyId: COMPANY, subsidiaryCompanyId: OTHER, ownershipPercent: 51.25, validFrom: '2020-01-01', validTo: '2099-01-01', rowVersion: 3 };
  const MANAGE = ['org.company_relationships.read', 'org.company_relationships.manage'];
  const serveLinks = (items: unknown[], extra?: (m: string) => Response | undefined) => serve((m) => extra?.(m) ?? (m === 'GET' ? json({ items, next: null }) : json({ status: 'done' })));

  it('records a link with the percentage as typed and says the server\'s refusal of a circle', async () => {
    serveLinks([], (m) => (m === 'POST' ? problem('errors.org.relationship_cycle', 400) : undefined));
    show(<OwnershipScreen />, two(MANAGE));
    await userEvent.click(await screen.findByRole('button', { name: 'Record ownership' }));
    await choose(/Owner$/, /First company/);
    await choose(/Owned company$/, /Second company/);
    await userEvent.type(dialog().getByRole('textbox', { name: /Share owned/ }), '33.3333');
    await day(/^From/, '2027-01-01');
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/owner of its own owner/)).toBeTruthy();
    expect(written('POST', '/company-relationships')).toBe(`{"parentCompanyId":"${COMPANY}","subsidiaryCompanyId":"${OTHER}","ownershipPercent":33.3333,"validFrom":"2027-01-01","validTo":null}`);
  });

  it('changes the percentage and keeps the end; a company the person may not see is not named', async () => {
    serveLinks([LINK, { ...LINK, id: 'o2', subsidiaryCompanyId: 'hidden' }]);
    show(<OwnershipScreen />, two(MANAGE));
    const table = await screen.findByRole('table');
    expect(within(table).getByText('A company you may not see')).toBeTruthy();
    expect(within(table).getAllByText(/51\.25%/).length).toBe(2);
    await userEvent.click(screen.getByRole('button', { name: 'Change: First company owns Second company' }));
    const percent = dialog().getByRole('textbox', { name: /Share owned/ });
    await userEvent.clear(percent);
    await userEvent.type(percent, '60');
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(written('PUT', '/company-relationships/o1')).toBe('{"ownershipPercent":60,"validTo":"2099-01-01","rowVersion":3}'));
  });
});

describe('FR-HRM-EMP-06 banks', () => {
  it('lists the banks and offers a new one only to whoever may add one; none can be deleted', async () => {
    serve((_m, u) => (u.includes('/api/ref/banks') ? json({ items: [{ id: 'bk1', code: 'TESTB', nameI18n: { en: 'Test Bank' }, countryCode: 'PK', swiftCode: null, ibanPrefix: 'TEST', isActive: true, rowVersion: 1 }], next: null }) : json([])));
    show(<BanksScreen />, shell(['ref.banks.read', 'ref.banks.update', 'ref.banks.create']));
    expect(await screen.findByText('Test Bank')).toBeTruthy();
    expect(screen.getByRole('button', { name: /^New/ })).toBeTruthy();
    expect(screen.queryByRole('button', { name: /Delete/ })).toBeNull();
  });
});

describe('FR-KRN-DOC-04 keeping of files', () => {
  const DUE = { fileId: 'f1', ownerType: 'org.companies', ownerId: COMPANY, fileName: 'old-policy.pdf', documentType: 'policy', dueOn: '2026-01-31' };
  const HELD = { fileId: 'f2', ownerType: 'org.companies', ownerId: COMPANY, fileName: 'contract.pdf', documentType: null, reason: 'Court case 12' };
  const RULE = { id: 'r1', documentType: 'policy', keepMonths: 24, actionAfter: 'review', legalMinimumMonths: 12, rowVersion: 5 };
  const ALL = ['doc.files.retention_review', 'doc.files.legal_hold', 'doc.retention_rules.read', 'doc.retention_rules.create', 'doc.retention_rules.update'];
  const serveFiles = (extra?: (m: string, u: string) => Response | undefined) => serve((m, u) => extra?.(m, u) ?? (u.includes('/retention-review') ? json([DUE]) : u.includes('/legal-holds') ? json([HELD]) : u.includes('/retention-rules') ? json(m === 'GET' ? { items: [RULE], next: null } : RULE) : m === 'PUT' ? new Response(null, { status: 204 }) : json([])));

  it('puts a file that is due under legal hold with a reason, and releases one again', async () => {
    serveFiles();
    show(<FilesScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Put under legal hold: old-policy.pdf' }));
    await userEvent.click(dialog().getByRole('button', { name: 'Put under legal hold' }));
    expect(writes().length).toBe(0);
    await userEvent.type(dialog().getByRole('textbox', { name: /Reason/ }), 'Court case 12');
    await userEvent.click(dialog().getByRole('button', { name: 'Put under legal hold' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ method: 'PUT', url: '/api/doc/attachments/f1/legal-hold', body: { hold: true, reason: 'Court case 12' } }));
    await userEvent.click(screen.getByRole('tab', { name: 'Under legal hold' }));
    expect(await screen.findByText('Court case 12')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Release from legal hold: contract.pdf' }));
    expect(dialog().getByText(/destroyed for good/)).toBeTruthy();
    await userEvent.click(dialog().getByRole('button', { name: 'Release' }));
    await vi.waitFor(() => expect(writes()[1]).toMatchObject({ url: '/api/doc/attachments/f2/legal-hold', body: { hold: false, reason: null } }));
  });

  it('G9 FR-HRM-DOC-01 R-3309 says of a file that got its type after the rule was saved that nothing happens by itself until the rule is saved again', async () => {
    serveFiles((_m, u) => (u.includes('/retention-review') ? json([{ ...DUE, ruleOlder: true }, { ...DUE, fileId: 'f3', fileName: 'other.pdf' }]) : undefined));
    show(<FilesScreen />, shell(ALL));
    expect(await screen.findAllByText(/The rule is older than the type of this file/)).toHaveLength(1);
  });

  it('a file of a record the person may not read is not opened, and the page says why', async () => {
    serveFiles((_m, u) => (u.endsWith('/content') ? problem('errors.document.not_found', 404) : undefined));
    show(<FilesScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('button', { name: 'Open old-policy.pdf' }));
    expect(await screen.findByText(/may not read the record this file belongs to/)).toBeTruthy();
  });

  it('R-3527 says from which day the months of a rule are counted', async () => {
    serveFiles();
    show(<FilesScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('tab', { name: 'How long files are kept' }));
    await userEvent.click(await screen.findByRole('row', { name: /policy/ }).then((row) => within(row).getByText('policy')));
    expect(dialog().getByText(/Counted from the day the file was stored, also for people who still work here/)).toBeTruthy();
  });

  it('a rule that destroys files is sent only after the tick, and a change of the time asks for it again; the legal minimum stays', async () => {
    serveFiles();
    show(<FilesScreen />, shell(ALL));
    await userEvent.click(await screen.findByRole('tab', { name: 'How long files are kept' }));
    await userEvent.click(await screen.findByRole('row', { name: /policy/ }).then((row) => within(row).getByText('policy')));
    expect(dialog().getByText(/The law asks for at least 12 months/)).toBeTruthy();
    await choose(/What happens afterwards$/, 'Destroy the file');
    await userEvent.click(dialog().getByRole('button', { name: 'Save this rule' }));
    expect(dialog().getByText('Tick this first.')).toBeTruthy();
    await userEvent.click(dialog().getByRole('checkbox', { name: 'Yes, destroy files of the type policy after 24 months' }));
    const months = dialog().getByRole('textbox', { name: /Keep for this many months/ });
    await userEvent.clear(months);
    await userEvent.type(months, '36');
    await userEvent.click(dialog().getByRole('button', { name: 'Save this rule' }));
    expect(writes().length).toBe(0);
    await userEvent.click(dialog().getByRole('checkbox', { name: /after 36 months/ }));
    await userEvent.click(dialog().getByRole('button', { name: 'Save this rule' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ method: 'PUT', body: { documentType: 'policy', keepMonths: 36, actionAfter: 'delete', legalMinimumMonths: 12, rowVersion: 5 } }));
  });

  it('shows only the parts the person has a right to', async () => {
    serveFiles();
    show(<FilesScreen />, shell(['doc.files.retention_review']));
    await screen.findByText('old-policy.pdf');
    expect(screen.getAllByRole('tab').length).toBe(1);
    expect(screen.queryByRole('button', { name: /legal hold/ })).toBeNull();
    cleanup();
    show(<FilesScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
  });
});

describe('S1.97 the corrections beside their pages', () => {
  it('FR-HRM-LVE-09 deletes a leave restriction after saying what that means', async () => {
    const row = { id: 'l1', companyId: COMPANY, code: 'YEAREND', nameI18n: { en: 'Year end' }, kind: 'blackout', fromDate: '2026-12-20', toDate: '2026-12-31', appliesRule: { conditions: [] }, leaveTypes: [], maxPeople: null, reason: null, isActive: true, rowVersion: 7 };
    serve((m) => (m === 'DELETE' ? new Response(null, { status: 204 }) : json({ items: [row] })));
    show(<LeaveRestrictionsScreen />, shell(['hrm.leave_restrictions.read', 'hrm.leave_restrictions.delete']));
    await userEvent.click(await screen.findByRole('button', { name: 'Delete restriction YEAREND' }));
    expect(dialog().getByText(/already stays as it is/)).toBeTruthy();
    await userEvent.click(dialog().getByRole('button', { name: 'Delete' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ method: 'DELETE', url: '/api/hrm/leave-restrictions/l1?rowVersion=7' }));
  });

  it('FR-HRM-WFP-02 changes a critical role with all its stored values, and a role no longer followed can be taken up again', async () => {
    const stored = { id: 'cr1', companyId: COMPANY, code: 'CFO', nameI18n: { en: 'Finance head', ur: 'سربراہ مالیات' }, positionId: 'po1', rationale: 'Signs the accounts', isActive: true, rowVersion: 2 };
    serve((m, u) => {
      if (m === 'PUT') return json(stored);
      if (u.startsWith('/api/hrm/planning/succession')) return json({ asOf: '2026-12-23', items: [{ id: 'cr1', code: 'CFO', positionId: 'po1', positionCode: 'P-1', positionTitle: 'Finance head', rationale: null, holders: [], vacancyRisk: [], successors: [] }] });
      if (u.includes('/critical-roles/')) return json(stored);
      if (u.includes('/critical-roles')) return json({ items: [{ ...stored, id: 'cr2', code: 'CTO', isActive: false }], next: null });
      return json({ items: [], positions: [] });
    });
    show(<SuccessionScreen />, shell(['hrm.succession_candidates.read', 'hrm.critical_roles.read', 'hrm.critical_roles.update']));
    expect(await screen.findByRole('button', { name: 'Change the critical role CTO' })).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Change the critical role CFO Finance head' }));
    await userEvent.click(await screen.findByRole('switch', { name: 'This role is followed' }));
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ method: 'PUT', url: '/api/hrm/critical-roles/cr1',
      body: { companyId: COMPANY, code: 'CFO', nameI18n: { en: 'Finance head', ur: 'سربراہ مالیات' }, positionId: 'po1', rationale: 'Signs the accounts', isActive: false, rowVersion: 2 } }));
  });

  const SITE = (o: Record<string, unknown> = {}) => ({ id: 's1', companyId: COMPANY, locationId: 'l1', locationCode: 'HO', locationName: { en: 'Head office' }, kind: 'office', status: 'active', effectiveFrom: '2026-01-01', effectiveTo: null, temporary: false, expiresAt: null, ownerUserIds: [], note: 'Gate 2',
    endReason: null, workflowInstanceId: null, inForceToday: true, boundaries: 0, createdBy: 'u-other', rowVersion: 9, ...o });
  const serveSite = (site: Record<string, unknown>) => serve((m) => (m === 'PUT' ? json(site) : json({ site, fences: [], applicability: null, limits: { minRadiusM: null, maxRadiusM: null }, map: { tileUrl: null, attribution: null }, today: '2026-12-27' })));

  it('FR-HRM-ATT-23 HR changes the kind and the note of a site; the end of a temporary one is sent only when it was moved', async () => {
    serveSite(SITE());
    show(<SitesScreen />, shell(['hrm.attendance_sites.read', 'hrm.attendance_sites.manage']), '/s1');
    expect(await screen.findByText('Gate 2')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Change' }));
    await choose(/Kind$/, 'Warehouse');
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ url: '/api/hrm/attendance/sites/s1', body: { kind: 'warehouse', note: 'Gate 2', rowVersion: 9 } }));
    expect(writes()[0]?.body).not.toHaveProperty('expiresAt');
    cleanup();
    serveSite(SITE({ temporary: true, expiresAt: '2027-01-10T13:00:00Z' }));
    show(<SitesScreen />, shell(['hrm.attendance_sites.read', 'hrm.attendance_sites.manage']), '/s1');
    await userEvent.click(await screen.findByRole('button', { name: 'Change' }));
    const time = dialog().getByRole('textbox', { name: /Expires at/ });
    expect((time as HTMLInputElement).value).toBe('18:00'); // the person's own time zone, Asia/Karachi
    await userEvent.clear(time);
    await userEvent.type(time, '19:30');
    await userEvent.click(dialog().getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(writes()[0]?.body).toMatchObject({ expiresAt: '2027-01-10T14:30:00.000Z' }));
  });

  it('FR-HRM-ATT-23 a site that waits for approval or is archived is not offered for change, nor a temporary one of somebody else', async () => {
    for (const [site, permissions] of [[SITE({ status: 'pending' }), ['hrm.attendance_sites.read', 'hrm.attendance_sites.manage']], [SITE({ status: 'archived' }), ['hrm.attendance_sites.read', 'hrm.attendance_sites.manage']],
      [SITE({ status: 'draft', temporary: true, expiresAt: '2027-01-10T13:00:00Z' }), ['hrm.attendance_sites.read', 'hrm.attendance_sites.temporary']]] as const) {
      serveSite(site);
      show(<SitesScreen />, shell([...permissions]), '/s1');
      await screen.findByText('Gate 2');
      expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
      cleanup();
    }
  });

  it('has the same texts in English and Urdu', () => { expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort()); });
});
