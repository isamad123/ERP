// What a page does with the answer to a change (review of S1.97, R-3080 to R-3095): a refusal is said in words whatever its key, a clear "no" is never "not known", a change under way is neither closed nor sent twice, the page is read again
// before the next press, and what somebody else changed meanwhile is neither lost nor hidden. Everything runs with the real provider of the texts and the real generated client. TEST ONLY figures.
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, renderHook, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { I18nRoot, serverTextsReady } from '@erp/i18n';
import { ApiProblem, CANCELLED, configureGeneratedClient, unclear } from '../../api/client';
import { COMPANY, json, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import type { ShellValue } from '../../shell/context';
import FilesScreen from '../admin/company-files';
import SitesScreen from '../hrm/sites';
import SuccessionScreen from '../hrm/succession';
import BenefitsScreen from '../payroll/benefits';
import MyBenefitsScreen from '../payroll/my-benefits';
import CompanyFundsScreen from '../payroll/funds';
import IncrementsScreen from '../payroll/increments';
import SalaryBandsScreen from '../payroll/salary-bands';
import '../payroll/benefits-messages';
import '../payroll/increments-messages';
import '../payroll/funds-messages';
import BanksScreen from './company-banks';
import FinancialYearsScreen from './company-years';
import OwnershipScreen from './company-ownership';
import { keepOr, useAnswerWords, useChange, type OwnTexts } from '../../app/answer';

const OTHER = '00000000-0000-7000-8000-000000000002';
const UNSURE = /not known whether this was done/;
const two = (permissions: string[]): ShellValue => {
  const value = shell(permissions);
  return { ...value, me: { ...value.me, companies: [...value.me.companies, { id: OTHER, code: 'C2', name: { en: 'Second company' } }] } };
};
const dialog = () => within(screen.getByRole(screen.queryByRole('alertdialog') ? 'alertdialog' : 'dialog'));
const open = () => screen.queryByRole('dialog') ?? screen.queryByRole('alertdialog');
const press = async (name: string | RegExp) => { await userEvent.click(await screen.findByRole('button', { name })); };
const save = async (name: string | RegExp = 'Save') => { await userEvent.click(dialog().getByRole('button', { name })); };
const box = (name: RegExp) => dialog().getByRole('textbox', { name }) as HTMLInputElement;
const retype = async (name: RegExp, value: string) => { await userEvent.clear(box(name)); await userEvent.type(box(name), value); };
const day = async (label: RegExp, iso: string) => {
  const [year, month, date] = iso.split('-') as [string, string, string];
  const group = within(screen.getByRole('group', { name: label }));
  for (const [part, text] of [['month', month], ['day', date], ['year', year]] as const) { await userEvent.click(group.getByRole('spinbutton', { name: new RegExp(`^${part}`, 'i') })); await userEvent.keyboard(text); }
};
const choose = async (label: RegExp, option: string | RegExp) => { await userEvent.click(dialog().getByRole('button', { name: label })); await userEvent.click(await screen.findByRole('option', { name: option })); };
const writes = () => sent.filter((c) => c.method !== 'GET');
const refused = (key: string, fields: Record<string, string[]> = {}, status = 400) => new ApiProblem(status, key, [], fields, null);

beforeAll(async () => { await serverTextsReady; });
beforeEach(() => configureGeneratedClient());
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('R-3080 R-3081 the words of an answer that is no yes', () => {
  const wordsOf = (own?: OwnTexts) => renderHook(() => useAnswerWords('That did not work.', own), { wrapper: ({ children }) => <I18nRoot locale="en">{children}</I18nRoot> }).result.current;

  it.each([['inc', 'errors.hrm.comp.increment_own', /own increment/], ['ben', 'errors.hrm.benefit.plan_inactive', /switched off/], ['fund', 'errors.hrm.pay.fund.own_base', /another person must approve/]] as const)(
    '%s: a text of its own, the server\'s words where there is none, and the reason of a refused field', (own, key, text) => {
      const words = wordsOf(own);
      expect(words(refused(key))).toMatch(text);
      expect(words(refused('errors.data.concurrency_conflict', {}, 409))).toMatch(/changed/i);
      expect(words(refused('errors.data.invalid_request', { baseAmount: ['errors.data.rule_violated'], claimDate: ['errors.org.relationship_cycle'] }))).toMatch(/breaks a data rule.*owner of its own owner/);
      expect(words(refused('errors.no.such_text'))).toBe('That did not work.');
      for (const lost of [new TypeError('network'), refused('errors.server', {}, 502), refused('errors.network', {}, 0)]) expect(words(lost)).toMatch(UNSURE);
    });

  it('R-3088 "Cancel" in the question about a change in production is no lost answer: nothing was sent', () => {
    const answer = wordsOf()(new ApiProblem(0, CANCELLED, [], {}, null));
    expect(answer).not.toMatch(UNSURE);
    expect(unclear(new ApiProblem(0, CANCELLED, [], {}, null))).toBe(false);
  });

  it('R-3083 the button is free only when the page was read again, a second press meanwhile sends nothing, and a refused field reads nothing', async () => {
    let readAgain: () => void = () => {};
    const reread = vi.fn(() => new Promise<void>((done) => { readAgain = done; }));
    const { result } = renderHook(() => useChange(() => 'words', reread));
    const send = vi.fn(async () => { throw new TypeError('network'); });
    let running: Promise<void>;
    await act(async () => { running = result.current.run(send, () => undefined); await Promise.resolve(); });
    expect(result.current).toMatchObject({ busy: true, problem: 'words' });
    await act(async () => { await result.current.run(send, () => undefined); });
    expect(send).toHaveBeenCalledTimes(1);
    await act(async () => { readAgain(); await running; });
    expect(result.current.busy).toBe(false);
    await act(async () => { await result.current.run(async () => { throw refused('errors.data.invalid_request', { a: ['x'] }); }, () => undefined); });
    expect(reread).toHaveBeenCalledTimes(1);
  });

  it('R-3087 what was not touched is what stands now', () => { expect([keepOr('a', 'a', 'b'), keepOr('a', 'c', 'b')]).toEqual(['b', 'c']); });
});

describe('financial years', () => {
  const CALENDAR = { id: 'k1', companyId: COMPANY, code: 'MAIN', nameI18n: { en: 'Main calendar' }, pattern: 'monthly', startMonth: 7, adjustmentPeriods: 0, isActive: true, rowVersion: 1 };
  const PERIOD = (o: Record<string, unknown> = {}) => ({ id: 'p1', companyId: COMPANY, calendarId: 'k1', fiscalYear: 2027, number: 1, isAdjustment: false, startsOn: '2026-07-01', endsOn: '2026-07-31', status: 'soft_closed', closedAt: null, closedBy: null, closeReason: null, rowVersion: 2, ...o });
  const MANAGE = ['org.fiscal_calendars.read', 'org.fiscal_calendars.manage'];
  const serveYears = (period: () => unknown, write: (b: Body) => Response | Promise<Response>) => {
    serve(() => json({}));
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      const [method, body] = [init?.method ?? 'GET', typeof init?.body === 'string' ? JSON.parse(init.body) as Body : undefined];
      sent.push({ method, url, body });
      return method !== 'GET' ? await write(body) : url.includes('/fiscal-calendars?') ? json({ items: [CALENDAR], next: null }) : json({ items: [period()], next: null });
    }));
  };

  it.each([['the answer is lost', () => problem('errors.server', 502), UNSURE], ['the server refuses', () => problem('errors.org.fiscal_status', 400), /only a soft-closed period can be reopened/]] as const)(
    'R-3082 while a period is being closed for good the dialog does not go, and says it when %s', async (_name, answer, text) => {
      let answerNow: () => void = () => {};
      serveYears(() => PERIOD(), () => new Promise<Response>((done) => { answerNow = () => done(answer()); }));
      show(<FinancialYearsScreen />, shell(MANAGE));
      await press('Close for good: Period 1');
      await userEvent.type(box(/Why the period is closed/), 'Audited');
      await save('Close for good');
      const cancel = dialog().getByRole('button', { name: 'Cancel' }) as HTMLButtonElement;
      expect(cancel.disabled).toBe(true);
      await userEvent.click(cancel);
      await userEvent.keyboard('{Escape}');
      expect(open()).toBeTruthy();
      answerNow();
      expect(await dialog().findByText(text)).toBeTruthy();
      await vi.waitFor(() => expect((dialog().getByRole('button', { name: 'Cancel' }) as HTMLButtonElement).disabled).toBe(false));
    });

  it('R-3086 after somebody else\'s change the page is read again, says what stands now, and the next press goes with the new version', async () => {
    let version = 2;
    serveYears(() => PERIOD({ rowVersion: version }), (b) => { if (b?.rowVersion === 2) { version = 3; return problem('errors.data.concurrency_conflict', 409); } return json({ status: 'done' }); });
    show(<FinancialYearsScreen />, shell(MANAGE));
    await press('Close for good: Period 1');
    await userEvent.type(box(/Why the period is closed/), 'Audited');
    await save('Close for good');
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Cancel' })).toHaveProperty('disabled', false));
    expect(dialog().queryByText(UNSURE)).toBeNull();
    await save('Close for good');
    await vi.waitFor(() => expect(writes().at(-1)?.body).toEqual({ status: 'closed', reason: 'Audited', rowVersion: 3 }));
  });
});

describe('R-3092 ownership', () => {
  const MANAGE = ['org.company_relationships.read', 'org.company_relationships.manage'];

  it('somebody of one company is not told that no ownership is recorded, nor to record one', async () => {
    serve(() => json({ items: [], next: null }));
    const one = shell(MANAGE);
    show(<OwnershipScreen />, { ...one, me: { ...one.me, permissions: MANAGE.map((code) => ({ code, companies: [COMPANY] })) } });
    expect(await screen.findByText('No ownership is recorded that you may see')).toBeTruthy();
    expect(screen.queryByText(/Record which company owns another/)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Record ownership' })).toBeNull();
  });

  it('R-3086 a link somebody else changed meanwhile: the new share is said, and the end nobody touched here stays theirs', async () => {
    const link = { id: 'o1', parentCompanyId: COMPANY, subsidiaryCompanyId: OTHER, ownershipPercent: 50, validFrom: '2020-01-01', validTo: '2099-01-01', rowVersion: 3 };
    let now: Record<string, unknown> = link;
    serve((m, _u, b) => {
      if (m === 'GET') return json({ items: [now], next: null });
      if (b?.rowVersion === 3) { now = { ...link, ownershipPercent: 55, validTo: '2050-01-01', rowVersion: 4 }; return problem('errors.data.concurrency_conflict', 409); }
      return json({ status: 'done' });
    });
    show(<OwnershipScreen />, two(MANAGE));
    await press('Change: First company owns Second company');
    await retype(/Share owned/, '60');
    await save();
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    expect(dialog().getByText(/55%/)).toBeTruthy(); // in the reader's own form (R-3098)
    expect(dialog().getByText('1 January 2050')).toBeTruthy();
    expect(box(/Share owned/).value).toBe('60');
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Save' }).getAttribute('data-pending')).toBeNull());
    await save();
    await vi.waitFor(() => expect(writes().at(-1)?.body).toEqual({ ownershipPercent: 60, validTo: '2050-01-01', rowVersion: 4 }));
  });
});

describe('R-3081 R-3083 R-3089 keeping of files', () => {
  const RULE = { id: 'r1', documentType: 'policy', keepMonths: 24, actionAfter: 'review', legalMinimumMonths: null, rowVersion: 5 };
  const RULES = ['doc.retention_rules.read', 'doc.retention_rules.create', 'doc.retention_rules.update'];

  it('a rule for a type that has one is refused in words, and the list behind is read again', async () => {
    serve((m, u) => (m === 'POST' ? problem('errors.data.duplicate', 409) : u.includes('saved-views') ? json([]) : json({ items: [RULE], next: null })));
    show(<FilesScreen />, shell(RULES));
    await press(/^New/);
    await userEvent.type(box(/Type of file/), 'policy');
    await userEvent.type(box(/Keep for this many months/), '12');
    await choose(/What happens afterwards$/, /decide/i);
    const before = sent.length;
    await save(/^Save/);
    expect(await dialog().findByText(/already/i)).toBeTruthy();
    expect(dialog().queryByText(UNSURE)).toBeNull();
    await vi.waitFor(() => expect(sent.slice(before).some((c) => c.method === 'GET' && c.url.includes('retention-rules'))).toBe(true));
  });

  it('R-3086 a rule somebody else changed: what stands now is said, the tick is asked for anew and the next press takes the new version', async () => {
    let now: Record<string, unknown> = RULE;
    serve((m, u, b) => {
      if (m === 'PUT') { if (b?.rowVersion === 5) { now = { ...RULE, keepMonths: 60, rowVersion: 6 }; return problem('errors.data.concurrency_conflict', 409); } return json(now); }
      return u.includes('saved-views') ? json([]) : u.includes('/retention-rules/r1') ? json(now) : json({ items: [now], next: null });
    });
    show(<FilesScreen />, shell(RULES));
    await userEvent.click(within(await screen.findByRole('row', { name: /policy/ })).getByText('policy'));
    await choose(/What happens afterwards$/, 'Destroy the file');
    await userEvent.click(dialog().getByRole('checkbox', { name: /after 24 months/ }));
    await save(/Save this rule/);
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    const tick = await dialog().findByRole('checkbox', { name: /after 60 months/ });
    expect((tick as HTMLInputElement).checked).toBe(false);
    await userEvent.click(tick);
    await save(/Save this rule/);
    await vi.waitFor(() => expect(writes().at(-1)?.body).toMatchObject({ keepMonths: 60, actionAfter: 'delete', rowVersion: 6 }));
  });

  it('R-3085 whoever may only read the rules and the banks is told so', async () => {
    serve((_m, u) => (u.includes('saved-views') ? json([]) : json({ items: [RULE], next: null })));
    show(<FilesScreen />, shell(['doc.retention_rules.read']));
    expect(await screen.findByText(/for all companies/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /^New/ })).toBeNull();
    cleanup();
    show(<BanksScreen />, shell(['ref.banks.read']));
    expect(await screen.findByText(/for all companies/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: /^New/ })).toBeNull();
  });

  it('R-3089 a file is found by its name and put under legal hold before any rule comes to it', async () => {
    serve((m, u) => (m === 'PUT' ? new Response(null, { status: 204 }) : u.includes('/holdable') ? json({ files: [{ fileId: 'f9', ownerType: 'org.companies', ownerId: COMPANY, fileName: 'Contract 9.pdf', documentType: null }], more: true }) : json([])));
    show(<FilesScreen />, shell(['doc.files.legal_hold']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Find a file' }));
    const name = screen.getByRole('textbox', { name: /Part of the file name/ });
    await userEvent.type(name, 'Co');
    expect(screen.getByRole('button', { name: 'Search' })).toHaveProperty('disabled', true);
    await userEvent.type(name, 'ntract');
    await press('Search');
    await press('Put under legal hold: Contract 9.pdf');
    expect(sent.filter((c) => c.url.includes('/holdable')).map((c) => c.url)).toEqual(['/api/doc/attachments/holdable?name=Contract']);
    await userEvent.type(box(/Reason/), 'Dispute');
    await save('Put under legal hold');
    await vi.waitFor(() => expect(writes()[0]).toMatchObject({ url: '/api/doc/attachments/f9/legal-hold', body: { hold: true, reason: 'Dispute' } }));
  });
});

describe('R-3097 looking for a file', () => {
  it('says that a longer text helps when none of the files looked at may be read, and nothing of the kind when there simply is none', async () => {
    for (const more of [true, false]) {
      serve((_m, u) => (u.includes('/holdable') ? json({ files: [], more }) : json([])));
      show(<FilesScreen />, shell(['doc.files.legal_hold']));
      await userEvent.click(await screen.findByRole('tab', { name: 'Find a file' }));
      await userEvent.type(screen.getByRole('textbox', { name: /Part of the file name/ }), 'contract');
      await press('Search');
      expect(await screen.findByText(/No such file is found/)).toBeTruthy();
      expect(screen.queryByText(/Type more of the name/) !== null).toBe(more);
      cleanup();
    }
  });
});

describe('benefits', () => {
  const ENROLMENT = (o: Record<string, unknown> = {}) => ({
    id: 'en1', companyId: COMPANY, planId: 'pl1', planCode: 'MED1', planName: { en: 'Staff medical' }, planKind: 'medical', provider: null, currencyCode: 'PKR', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', coverageLevel: 'family',
    policyNumber: 'P-1', validFrom: '2027-01-01', validTo: null, coveredRelationIds: ['r1'], covered: [{ id: 'r1', relation: 'child', name: 'Sara Khan' }], employeePremium: 12.3456, employerPremium: 700, rowVersion: 1, ...o,
  });
  const CLAIM = { id: 'cl1', companyId: COMPANY, enrollmentId: 'en1', planCode: 'MED1', planName: { en: 'Staff medical' }, currencyCode: 'PKR', employmentId: 'e1', employeeNo: 'E-001', name: 'Amna Khan', claimDate: '2027-02-03', patientRelationId: null, amountClaimed: 100, status: 'submitted', rowVersion: 1 };
  const HR = ['hrm.benefit_enrollments.read', 'hrm.benefit_enrollments.create', 'hrm.benefit_enrollments.update', 'hrm.person_relations.read', 'hrm.employments.read'];

  it('R-3083 a claim whose answer was lost stands in the list before the button is free, so it is not sent twice', async () => {
    let arrived = false;
    serve((m) => { if (m === 'POST') { arrived = true; throw new TypeError('network'); } return json({ enrollments: [ENROLMENT()], claims: arrived ? [CLAIM] : [] }); });
    show(<MyBenefitsScreen />, shell(['hrm.benefits.own', 'hrm.benefit_claims.create', 'hrm.benefit_claims.submit', 'hrm.benefits.self']));
    await press(/claim/i);
    await day(/date/i, '2027-02-03');
    await userEvent.type(dialog().getByRole('textbox', { name: /Amount/i }), '100');
    await save(/Send|Submit/);
    expect(await dialog().findByText(UNSURE)).toBeTruthy();
    expect(await screen.findByRole('table', { name: /claims/i, hidden: true })).toBeTruthy();
    expect(writes().length).toBe(1);
  });

  it('R-3090 R-3091 only a day and nothing changed sends nothing and says so; a premium is shown with every digit', async () => {
    serve((_m, u) => (u.includes('/benefit-enrollments') ? json({ enrollments: [ENROLMENT()] }) : u.includes('/person-relations') ? json({ items: [], next: null }) : u.includes('/employments/e1') ? json({ id: 'e1', personId: 'p1' }) : json({})));
    show(<BenefitsScreen />, shell(HR));
    expect(await screen.findByText(/12\.3456/)).toBeTruthy();
    await press('Change the enrolment of E-001');
    await day(/The change applies from/, '2027-03-01');
    await save('Save the change');
    expect(await dialog().findByText(/Nothing was changed/)).toBeTruthy();
    expect(writes().length).toBe(0);
  });

  it.each([[502, /could not be read just now/], [403, /do not have access/]] as const)('R-3095 family records that cannot be read: after %i the form says why', async (status, text) => {
    serve((_m, u) => (u.includes('/benefit-enrollments') ? json({ enrollments: [ENROLMENT({ coveredRelationIds: [], covered: [] })] }) : u.includes('/person-relations') ? problem(status === 403 ? 'errors.access.forbidden' : 'errors.server', status) : u.includes('/employments/e1') ? json({ id: 'e1', personId: 'p1' }) : json({})));
    show(<BenefitsScreen />, shell(HR));
    await press('Change the enrolment of E-001');
    expect(await dialog().findByText(text)).toBeTruthy();
  });
});

describe('raise cycles', () => {
  const CYCLE = (o: Record<string, unknown> = {}) => ({
    id: 'cy1', companyId: COMPANY, name: 'Annual 2027', effectiveDate: '2027-01-01', status: 'open', currencyCode: 'PKR', basisComponentId: 'c1', reviewCycleId: null, exceptionApproved: false, exceptionReason: null, proposalCounts: {}, rowVersion: 1,
    budget: { amount: 100.1234, committed: 0, inApproval: 0, recommended: 0, left: 100.1234, over: false }, ...o,
  });
  const MAKER = ['hrm.increment_cycles.read', 'hrm.increment_cycles.update', 'hrm.increment_cycles.create', 'hrm.increment_proposals.read'];

  it('R-3087 a budget somebody else set meanwhile is not sent back over by whoever changed only the name', async () => {
    let cycle = CYCLE();
    let lost = true;
    serve((m, u) => {
      if (m === 'PUT') { if (lost) { lost = false; cycle = CYCLE({ budget: { amount: 300, committed: 0, inApproval: 0, recommended: 0, left: 300, over: false } }); throw new TypeError('network'); } return json({ id: 'cy1' }); }
      return u.includes('/proposals') ? json({ proposals: [] }) : u.includes('/increment-cycles/cy1') ? json(cycle) : json({ cycles: [cycle], basisComponents: [{ id: 'c1', code: 'BASIC' }] });
    });
    show(<IncrementsScreen />, shell(MAKER));
    expect((await screen.findAllByText(/100\.1234/)).length).toBeGreaterThan(0); // R-3091
    await press('Open Annual 2027');
    await press('Change Annual 2027');
    await retype(/Name/, 'Yearly 2027');
    await save('Save the change');
    expect(await dialog().findByText(UNSURE)).toBeTruthy();
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Cancel' })).toHaveProperty('disabled', false));
    await save('Save the change');
    await vi.waitFor(() => expect(writes().length).toBe(2));
    expect(writes()[1]?.body).toEqual({ name: 'Yearly 2027' });
  });

  it('R-3080 a refusal without a text of its own is said', async () => {
    serve((m, u) => (m === 'PUT' ? problem('errors.data.concurrency_conflict', 409) : u.includes('/proposals') ? json({ proposals: [] }) : u.includes('/increment-cycles/cy1') ? json(CYCLE()) : json({ cycles: [CYCLE()], basisComponents: [] })));
    show(<IncrementsScreen />, shell(MAKER));
    await press('Open Annual 2027');
    await press('Change Annual 2027');
    await retype(/Name/, 'Yearly');
    await save('Save the change');
    expect(await dialog().findByText(/Someone else changed this record/)).toBeTruthy();
  });
});

describe('company funds', () => {
  const YEAR = (o: Record<string, unknown> = {}) => ({
    id: 'f1', companyId: COMPANY, fundCode: 'test_fund', periodStart: '2025-07-01', periodEnd: '2026-06-30', baseKind: 'test_profit', baseAmount: '1000000.1234', currencyCode: 'PKR', baseSource: 'TEST accounts', fileIds: ['file1', 'file2'], status: 'draft',
    enteredBy: 'u-other', approvedBy: null, approvedAt: null, rate: null, liability: null, distributed: null, undistributed: null, eligibleWorkers: null, lockedAt: null, accountingEventId: null, reversedAt: null, reverseReason: null, rowVersion: 4, amountsShown: true, ...o,
  });
  const FUND = ['hrm.company_contributions.read', 'hrm.company_contributions.manage'];
  const serveYear = (year: () => unknown, write: (b: Body) => Response) => serve((m, u, b) => (m !== 'GET' ? write(b) : u.includes('/company-funds/f1') ? json({ row: year(), shares: [], steps: [], canApprove: true }) : u.includes('/company-funds') ? json({ items: [year()], next: null }) : json({ items: [] })));

  it('R-3080 R-3086 a base somebody else corrected: the conflict is said, their figure stands beside what was typed, and the next press takes the new version', async () => {
    let year = YEAR();
    serveYear(() => year, (b) => { if (b?.rowVersion === 4) { year = YEAR({ baseAmount: '2000000.0000', rowVersion: 5 }); return problem('errors.data.concurrency_conflict', 409); } return json({ id: 'f1' }); });
    show(<CompanyFundsScreen />, shell(FUND));
    await press('Open test_fund');
    expect((await screen.findAllByText(/1,000,000\.1234/)).length).toBeGreaterThan(0); // R-3091
    await press('Correct the base');
    await retype(/Base amount/, '3000000');
    await save('Save draft');
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    expect(dialog().getByText(/2,000,000/)).toBeTruthy();
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Cancel' })).toHaveProperty('disabled', false));
    await save('Save draft');
    await vi.waitFor(() => expect(writes().at(-1)?.body).toMatchObject({ baseAmount: '3000000', rowVersion: 5 }));
  });

  it('R-3096 a proof file somebody else added stays, one they took out goes, and what was taken out or added here is kept', async () => {
    let year = YEAR({ fileIds: ['file1', 'file2', 'file3'] });
    serve((m, u, b) => {
      if (m === 'PUT') { if (b?.rowVersion === 4) { year = YEAR({ fileIds: ['file1', 'file3', 'theirs'], rowVersion: 5 }); return problem('errors.data.concurrency_conflict', 409); } return json({ id: 'f1' }); }
      if (m === 'POST') return json({ id: 'mine' }, 201);
      if (u.includes('/attachments')) return json(['file1', 'file2', 'file3', 'theirs'].map((id) => ({ id, fileName: `${id}.pdf` })));
      return u.includes('/company-funds/f1') ? json({ row: year, shares: [], steps: [], canApprove: true }) : u.includes('/company-funds') ? json({ items: [year], next: null }) : json({ items: [] });
    });
    show(<CompanyFundsScreen />, shell(FUND));
    await press('Open test_fund');
    await press('Correct the base');
    await userEvent.click(await dialog().findByRole('button', { name: 'Take out file1.pdf' }));
    await userEvent.upload(screen.getByTestId('fund-proof-input'), new File(['x'], 'mine.pdf', { type: 'application/pdf' }));
    await dialog().findByRole('button', { name: 'Take out mine.pdf' });
    await save('Save draft');
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    expect(dialog().getByText('file1.pdf, file3.pdf, theirs.pdf')).toBeTruthy();
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Cancel' })).toHaveProperty('disabled', false));
    await save('Save draft');
    await vi.waitFor(() => expect(writes().filter((c) => c.method === 'PUT').map((c) => c.body?.fileIds)).toEqual([['file2', 'file3', 'mine'], ['file3', 'theirs', 'mine']]));
  });

  it('R-3080 R-3095 a refused amount is said, and a wrong proof file can be taken out', async () => {
    serveYear(() => YEAR(), () => problem('errors.data.invalid_request', 400, { baseAmount: ['errors.data.rule_violated'] }));
    show(<CompanyFundsScreen />, shell(FUND));
    await press('Open test_fund');
    await press('Correct the base');
    await userEvent.click(dialog().getAllByRole('button', { name: /^Take out/ })[0] as HTMLElement);
    await save('Save draft');
    await vi.waitFor(() => expect(writes()[0]?.body).toMatchObject({ fileIds: ['file2'] }));
    await vi.waitFor(() => expect(within(open() as HTMLElement).queryAllByRole('alert').length).toBeGreaterThan(0));
  });
});

describe('R-3086 R-3087 a site and a critical role somebody else changed meanwhile', () => {
  it('sends the kind that was changed here and the note as the other person left it', async () => {
    const SITE = (o: Record<string, unknown> = {}) => ({ id: 's1', companyId: COMPANY, locationId: 'l1', locationCode: 'HO', locationName: { en: 'Head office' }, kind: 'office', status: 'active', effectiveFrom: '2026-01-01', effectiveTo: null, temporary: false, expiresAt: null, ownerUserIds: [],
      note: 'Gate 2', endReason: null, workflowInstanceId: null, inForceToday: true, boundaries: 0, createdBy: 'u-other', rowVersion: 9, ...o });
    let site = SITE();
    serve((m, _u, b) => {
      if (m === 'PUT') { if (b?.rowVersion === 9) { site = SITE({ note: 'Gate 5', rowVersion: 10 }); return problem('errors.data.concurrency_conflict', 409); } return json(site); }
      return json({ site, fences: [], applicability: null, limits: { minRadiusM: null, maxRadiusM: null }, map: { tileUrl: null, attribution: null }, today: '2026-12-27' });
    });
    show(<SitesScreen />, shell(['hrm.attendance_sites.read', 'hrm.attendance_sites.manage']), '/s1');
    await press('Change');
    await choose(/Kind$/, 'Warehouse');
    await save();
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    expect(dialog().getByText('Gate 5')).toBeTruthy();
    await vi.waitFor(() => expect(dialog().getByRole('button', { name: 'Cancel' })).toHaveProperty('disabled', false));
    await save();
    await vi.waitFor(() => expect(writes().at(-1)?.body).toMatchObject({ kind: 'warehouse', note: 'Gate 5', rowVersion: 10 }));
  });

  it('a critical role: the refusal is said, and the reason nobody touched here stays theirs', async () => {
    const ROLE = (o: Record<string, unknown> = {}) => ({ id: 'cr1', companyId: COMPANY, code: 'CFO', nameI18n: { en: 'Finance head' }, positionId: 'po1', rationale: 'Signs', isActive: true, rowVersion: 2, ...o });
    let role = ROLE();
    serve((m, u, b) => {
      if (m === 'PUT') { if (b?.rowVersion === 2) { role = ROLE({ rationale: 'Signs the accounts', rowVersion: 3 }); return problem('errors.data.concurrency_conflict', 409); } return json(role); }
      if (u.startsWith('/api/hrm/planning/succession')) return json({ asOf: '2026-12-23', items: [{ id: 'cr1', code: 'CFO', positionId: 'po1', positionCode: 'P-1', positionTitle: 'Finance head', rationale: null, holders: [], vacancyRisk: [], successors: [] }] });
      return u.includes('/critical-roles/') ? json(role) : json({ items: [], positions: [], next: null });
    });
    show(<SuccessionScreen />, shell(['hrm.succession_candidates.read', 'hrm.critical_roles.read', 'hrm.critical_roles.update']));
    await press('Change the critical role CFO Finance head');
    await userEvent.click(await screen.findByRole('switch', { name: 'This role is followed' }));
    await save();
    expect(await dialog().findByText(/Somebody else changed this meanwhile/)).toBeTruthy();
    expect(dialog().queryByText(UNSURE)).toBeNull();
    await vi.waitFor(() => expect(dialog().getAllByRole('button', { name: 'Close' }).every((b) => !(b as HTMLButtonElement).disabled)).toBe(true));
    await save();
    await vi.waitFor(() => expect(writes().at(-1)?.body).toMatchObject({ rationale: 'Signs the accounts', isActive: false, rowVersion: 3 }));
  });
});

describe('salary bands', () => {
  const BANDS = { companyId: COMPANY, asOf: '2027-02-01', bands: [{ id: 'b1', gradeId: 'g1', gradeCode: 'G1', gradeName: { en: 'Officer' }, currencyCode: 'PKR', validFrom: '2027-01-01', validTo: null, minimum: 1000, midpoint: 1500, maximum: 2000 }], gradesWithoutBand: [] };

  it('R-3084 a whole day can be typed; the page asks once, by a press', async () => {
    serve((_m, u) => (u.includes('/comp/bands') ? json(BANDS) : json({ items: [], next: null })));
    show(<SalaryBandsScreen />, shell(['hrm.comp.bands.read', 'hrm.salary_bands.read']));
    await screen.findByRole('table', { name: /Bands in force on/ });
    const before = sent.filter((c) => c.url.includes('/comp/bands')).length;
    await day(/Bands on this day/, '2027-12-25');
    expect(sent.filter((c) => c.url.includes('/comp/bands')).length).toBe(before);
    await press('Show');
    await vi.waitFor(() => expect(sent.filter((c) => c.url.includes('/comp/bands')).slice(before).map((c) => c.url)).toEqual([expect.stringContaining('asOf=2027-12-25')]));
  });

  it('R-3095 ranges that start later and cannot be read are said to be missing', async () => {
    serve((_m, u) => (u.includes('/comp/bands') ? json(BANDS) : problem('errors.server', 502)));
    show(<SalaryBandsScreen />, shell(['hrm.comp.bands.read', 'hrm.salary_bands.read']));
    await screen.findByRole('table', { name: /Bands in force on/ });
    expect(await screen.findByText(/start later could not be read/)).toBeTruthy();
  });

  it('R-3093 the report says of a hidden range that it is not shown, with both ratios', async () => {
    serve((_m, u) => (u.includes('/band-report') ? json({ asOf: '2027-02-01', basisComponentCode: 'BASIC', summary: { total: 1, below: 1, inside: 0, above: 0, noBand: 0, noSalary: 0 }, rows: [{ employmentId: 'e1', employeeNo: 'E-001', gradeId: 'g1', status: 'below', currencyCode: 'PKR', salary: 800 }] })
      : u.includes('/comp/bands') ? json(BANDS) : u.includes('/pay-components') ? json({ items: [{ id: 'c1', code: 'BASIC', kind: 'earning', isActive: true }], next: null }) : json({ items: [], next: null })));
    show(<SalaryBandsScreen />, shell(['hrm.comp.bands.read', 'hrm.salary_bands.read', 'hrm.pay.compensation.read', 'hrm.pay_components.read']));
    await userEvent.click(await screen.findByRole('tab', { name: 'Outside the band' }));
    await press(/Pay component to compare/);
    await userEvent.click(await screen.findByRole('option', { name: 'BASIC' }));
    await press('Show');
    expect(within(await screen.findByRole('table', { name: /BASIC against the band/ })).getAllByText('Not shown to you').length).toBe(4);
  });
});
