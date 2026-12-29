// The income tax screens (slice S1.36b; FR-HRM-PAY-19 to PAY-22, GHR-06, GHR-08, FR-XM-32): the employee's declarations (no rule, no employment, the form, decided lines read only, a waiting
// declaration, the save and submit bodies, a refusal in the server's words), the verifier's queue and one declaration with its line decisions, the statutory tables with a new version (applied and
// held), the preview over a run (nothing saved), previous-employer income (held for a second person), the plain-language tax explanation, the denied states and the texts in both languages.
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import en from '@erp/i18n/messages/tax.en.json';
import ur from '@erp/i18n/messages/tax.ur.json';
import { json, posts, problem, sent, serve, shell, show, type Body } from '../hrm/leave-test-kit';
import MyTaxPage from './my-tax';
import TaxScreen from './tax';
import PreviousIncomePanel from './tax-previous';
import TaxExplained from './tax-explain';
import { checkDrafts, compareDecimal, fieldProblems, rowBodies, emptyRow } from './tax-model';

const D = '0190a000-0000-7000-8000-00000000d001';
const LINE = (o: Record<string, unknown> = {}) => ({ id: 'l1', kind: 'zakat', declaredAmount: '25000.00', verifiedAmount: null, status: 'pending', reason: null, decidedAt: null, fileIds: ['f1'], ...o });
const DECL = (o: Record<string, unknown> = {}) => ({
  id: D, companyId: 'c', employmentId: 'e1', employeeNo: 'E-001', taxYear: 2026, status: 'draft', submittedAt: null, decidedAt: null, rejectReason: null, instanceId: null, rowVersion: 1,
  amountsShown: true, canDecide: false, lines: [LINE()], ...o,
});
const MINE = (o: Record<string, unknown> = {}) => ({ employmentId: 'e1', employeeNo: 'E-001', companyId: 'c', currentTaxYear: 2026, creditKinds: ['zakat', 'donation'], declarations: [DECL()], ...o });
const FILES = [{ id: 'f1', fileName: 'receipt.pdf' }, { id: 'f2', fileName: 'second.pdf' }];

function serveTax(handler: (m: string, u: string, b: Body) => Response | undefined) {
  serve((method, url, body) => {
    const own = handler(method, url, body);
    if (own) return own;
    if (url.includes('/api/doc/attachments') && method === 'GET') return json(FILES);
    return json({});
  });
}

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-19 my tax declarations', () => {
  it('says that no tax rule applies yet when the server has no current tax year', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? json(MINE({ currentTaxYear: null, creditKinds: [], declarations: [] })) : undefined));
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    expect(await screen.findByText('No tax rule applies to you yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Send for verification' })).toBeNull();
  });

  it('says that no employment is linked when the server refuses for that reason', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? problem('errors.hrm.tax.no_employment', 400) : undefined));
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    expect(await screen.findByText(/No current employment is linked to your sign-in/)).toBeTruthy();
  });

  it('a denied answer shows the denied state', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? problem('errors.auth.forbidden', 403) : undefined));
    show(<MyTaxPage />, shell([]));
    expect(await screen.findByText('You do not have access to tax declarations.')).toBeTruthy();
  });

  it('edits the pending lines and saves all of them with their files, never the decided ones', async () => {
    const decided = LINE({ id: 'l0', kind: 'donation', declaredAmount: '1000.00', verifiedAmount: '800.00', status: 'verified', reason: 'Only part of the receipt is eligible', decidedAt: '2026-11-01T00:00:00Z', fileIds: [] });
    serveTax((m, u) => {
      if (u.endsWith('/api/hrm/me/tax-declarations') && m === 'GET') return json(MINE({ declarations: [DECL({ lines: [decided, LINE()] })] }));
      if (u.endsWith('/api/hrm/me/tax-declarations/2026') && m === 'PUT') return json(DECL());
      return undefined;
    });
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    const done = await screen.findByRole('table', { name: 'Lines already decided' });
    expect(within(done).getByText('800.00')).toBeTruthy();
    expect(within(done).getByText('Only part of the receipt is eligible')).toBeTruthy();
    const amount = screen.getByRole('textbox', { name: /Declared amount/ });
    expect((amount as HTMLInputElement).value).toBe('25000.00');
    await userEvent.clear(amount);
    await userEvent.type(amount, '30000.5');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ employmentId: 'e1', lines: [{ id: 'l1', kind: 'zakat', declaredAmount: 30000.5, fileIds: ['f1'] }] });
  });

  it('a new line with no amount is not sent', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? json(MINE({ declarations: [] })) : undefined));
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    await userEvent.click(await screen.findByRole('button', { name: 'Add a line' }));
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/Type an amount above zero/)).toBeTruthy();
    expect(sent.some((c) => c.method === 'PUT')).toBe(false);
  });

  it('sends the saved declaration and shows a refusal in the server words', async () => {
    serveTax((m, u) => {
      if (u.endsWith('/api/hrm/me/tax-declarations') && m === 'GET') return json(MINE());
      if (u.includes('/submit')) return problem('errors.hrm.tax.proof_required');
      return undefined;
    });
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    await userEvent.click(await screen.findByRole('button', { name: 'Send for verification' }));
    expect(await screen.findByText('Every line needs a proof file that has passed the virus check.')).toBeTruthy();
    expect(posts().find((p) => p.url.includes('/submit'))?.url).toContain('/api/hrm/me/tax-declarations/2026/submit?employmentId=e1');
  });

  it('a declaration waiting for verification is read only', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? json(MINE({ declarations: [DECL({ status: 'submitted', submittedAt: '2026-11-20T05:00:00Z' })] })) : undefined));
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    expect(await screen.findByText(/You can change it once it is decided or returned to you/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
    expect(screen.queryByRole('textbox', { name: /Declared amount/ })).toBeNull();
  });
});

describe('FR-HRM-PAY-19 S1.54c G3 the count of a per-unit credit', () => {
  const EDU = (o: Record<string, unknown> = {}) => LINE({ kind: 'test_education', declaredAmount: '2000000.00', declaredUnits: 2, ...o });

  it('asks for the count only for a kind of a per-unit credit, checks it and sends it', async () => {
    serveTax((m, u) => {
      if (u.endsWith('/api/hrm/me/tax-declarations') && m === 'GET') return json(MINE({ creditKinds: ['zakat', 'test_education'], unitKinds: ['test_education'], declarations: [DECL({ lines: [EDU()] })] }));
      if (u.endsWith('/api/hrm/me/tax-declarations/2026') && m === 'PUT') return json(DECL({ lines: [EDU()] }));
      return undefined;
    });
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    const count = await screen.findByRole('textbox', { name: /Number \(for example of children\)/ });
    expect((count as HTMLInputElement).value).toBe('2');
    await userEvent.clear(count);
    await userEvent.type(count, '0');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Type a whole number from 1 to 99.')).toBeTruthy();
    expect(sent.some((c) => c.method === 'PUT')).toBe(false);
    await userEvent.clear(count);
    await userEvent.type(count, '3');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent.some((c) => c.method === 'PUT')).toBe(true));
    expect(sent.find((c) => c.method === 'PUT')?.body).toEqual({ employmentId: 'e1', lines: [{ id: 'l1', kind: 'test_education', declaredAmount: 2000000, fileIds: ['f1'], units: 3 }] });
  });

  it('a count typed for a per-unit kind never blocks the save after the line moves to another kind (review S1.54c finding 5)', () => {
    const drafts = [{ key: 'new-0', kind: 'zakat', amount: '1000', fileIds: [], units: '2' }];
    expect(checkDrafts(drafts, ['zakat', 'education'], ['education']).size).toBe(0);
    expect(checkDrafts([{ ...drafts[0]!, kind: 'education', units: '' }], ['zakat', 'education'], ['education']).get('new-0')).toEqual({ units: true });
  });

  it('a kind without a per-unit credit has no count field', async () => {
    serveTax((_m, u) => (u.endsWith('/api/hrm/me/tax-declarations') ? json(MINE({ unitKinds: ['test_education'] })) : undefined));
    show(<MyTaxPage />, shell(['hrm.tax_declarations.declare']));
    expect(await screen.findByRole('textbox', { name: /Declared amount/ })).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: /Number \(for example of children\)/ })).toBeNull();
  });

  it('the verifier verifies a count not above the declared one, with a reason when fewer, and sees the count beside the kind', async () => {
    serveTax((_m, u) => {
      if (u.includes('/api/hrm/tax-declaration-views/')) return json(DECL({ status: 'submitted', canDecide: true, lines: [EDU()] }));
      if (u.includes('/decide')) return json(DECL({ status: 'submitted', canDecide: true, lines: [EDU({ status: 'verified', verifiedAmount: '2000000.00', verifiedUnits: 1, reason: 'One child left school' })] }));
      return undefined;
    });
    show(<TaxScreen />, shell(['hrm.tax_declarations.read', 'hrm.pay.tax.verify']), `/declarations/${D}`);
    expect(await screen.findByText('(2 declared)')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Verify the line test_education' }));
    const dialog = await screen.findByRole('dialog', { name: 'Verify test_education' });
    const count = within(dialog).getByRole('textbox', { name: /Verified number/ });
    await userEvent.clear(count);
    await userEvent.type(count, '3');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    expect(await within(dialog).findByText('Type a whole number from 0 to 2.')).toBeTruthy();
    await userEvent.clear(count);
    await userEvent.type(count, '1');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    expect(await within(dialog).findByText('Give a reason.')).toBeTruthy();
    expect(posts().some((p) => p.url.includes('/decide'))).toBe(false);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'One child left school');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    await waitFor(() => expect(posts().some((p) => p.url.includes('/decide'))).toBe(true));
    expect(posts().find((p) => p.url.includes('/decide'))?.body).toEqual({ decision: 'verify', verifiedAmount: 2000000, verifiedUnits: 1, reason: 'One child left school' });
    expect(await screen.findByText('(1 of 2 verified)')).toBeTruthy();
  });
});

describe('FR-HRM-PAY-19 FR-XM-32 the verifier', () => {
  const QUEUE = { total: 1, page: 1, pageSize: 50, items: [{ id: D, companyId: 'c', employmentId: 'e1', employeeNo: 'E-001', taxYear: 2026, status: 'submitted', submittedAt: '2026-11-20T05:00:00Z', decidedAt: null, pending: 1, verified: 0, rejected: 0 }] };

  it('lists declarations sent for verification with a way to each', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/tax-declaration-queue') ? json(QUEUE) : undefined));
    show(<TaxScreen />, shell(['hrm.tax_declarations.read']));
    const table = await screen.findByRole('table', { name: 'Tax declarations' });
    expect(within(table).getByText('E-001')).toBeTruthy();
    expect(within(table).getByRole('link', { name: 'Open the declaration of E-001 for tax year 2026' }).getAttribute('href')).toBe(`/payroll/tax/declarations/${D}`);
    expect(sent[0]?.url).toContain('status=submitted');
  });

  it('verifies a line for less than declared only with a reason, and sends the decision', async () => {
    serveTax((_m, u) => {
      if (u.includes('/api/hrm/tax-declaration-views/')) return json(DECL({ status: 'submitted', canDecide: true }));
      if (u.includes('/decide')) return json(DECL({ status: 'submitted', canDecide: true, lines: [LINE({ status: 'verified', verifiedAmount: '20000.00', reason: 'Partly eligible' })] }));
      return undefined;
    });
    show(<TaxScreen />, shell(['hrm.tax_declarations.read', 'hrm.pay.tax.verify']), `/declarations/${D}`);
    expect(await screen.findByRole('heading', { name: 'Tax declaration of E-001 for tax year 2026' })).toBeTruthy();
    expect(await screen.findByText('receipt.pdf')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Verify the line zakat' }));
    const dialog = await screen.findByRole('dialog', { name: 'Verify zakat' });
    const amount = within(dialog).getByRole('textbox', { name: /Verified amount/ });
    await userEvent.clear(amount);
    await userEvent.type(amount, '20000');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    expect(await within(dialog).findByText('Give a reason.')).toBeTruthy();
    expect(posts().some((p) => p.url.includes('/decide'))).toBe(false);
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Partly eligible');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    await waitFor(() => expect(posts().some((p) => p.url.includes('/decide'))).toBe(true));
    const call = posts().find((p) => p.url.includes('/decide'));
    expect(call?.url).toContain(`/api/hrm/tax-declarations/${D}/lines/l1/decide`);
    expect(call?.body).toEqual({ decision: 'verify', verifiedAmount: 20000, reason: 'Partly eligible' });
    expect(await screen.findByText('Every line is decided')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Go to Approvals' }).getAttribute('href')).toBe('/approvals');
  });

  it('a verified amount above the declared amount is refused before it is sent', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/tax-declaration-views/') ? json(DECL({ status: 'submitted', canDecide: true })) : undefined));
    show(<TaxScreen />, shell(['hrm.tax_declarations.read', 'hrm.pay.tax.verify']), `/declarations/${D}`);
    await userEvent.click(await screen.findByRole('button', { name: 'Verify the line zakat' }));
    const dialog = await screen.findByRole('dialog', { name: 'Verify zakat' });
    const amount = within(dialog).getByRole('textbox', { name: /Verified amount/ });
    await userEvent.clear(amount);
    await userEvent.type(amount, '25000.01');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Verify' }));
    expect(await within(dialog).findByText(/from zero up to the declared amount/)).toBeTruthy();
    expect(posts().some((p) => p.url.includes('/decide'))).toBe(false);
  });

  it('rejecting needs a reason; without the right to decide there are no buttons; hidden amounts are said', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/tax-declaration-views/') ? json(DECL({ status: 'submitted', canDecide: false, amountsShown: false, lines: [LINE({ declaredAmount: null })] })) : undefined));
    show(<TaxScreen />, shell(['hrm.tax_declarations.read']), `/declarations/${D}`);
    expect(await screen.findByText(/Amounts are hidden/)).toBeTruthy();
    expect(screen.getByText('Hidden')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Reject the line zakat' })).toBeNull();
    expect(screen.getByText(/You can read this declaration but not decide its lines/)).toBeTruthy();
  });

  it('a declaration outside the person\'s scope is said as not found', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/tax-declaration-views/') ? problem('errors.data.not_found', 404) : undefined));
    show(<TaxScreen />, shell(['hrm.tax_declarations.read']), `/declarations/${D}`);
    expect(await screen.findByText(/This declaration does not exist/)).toBeTruthy();
  });

  it('without any tax permission the screen is denied', () => {
    serveTax(() => undefined);
    show(<TaxScreen />, shell([]));
    expect(screen.getByText('You do not have access to the income tax screens.')).toBeTruthy();
  });
});

const TABLE = (o: Record<string, unknown> = {}) => ({
  id: 'tv1', code: 'test.slabs', kind: 'slab', companyId: null, source: 'tenant', packVersion: null, validFrom: '2026-07-01', validTo: null, description: { en: 'Test slabs' }, fixedReason: 'used by a pay run',
  rows: [{ seq: 1, lowerBound: '0', upperBound: '600000', fixedAmount: '0', rate: '0', key: null, currencyCode: 'PKR' }, { seq: 2, lowerBound: '600000', upperBound: null, fixedAmount: null, rate: '0.05', key: null, currencyCode: 'PKR' }], ...o,
});

describe('FR-HRM-PAY-21 statutory tables', () => {
  it('lists versions by code, says why one is fixed, and shows its rows; no statutory value is supplied', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/pay/tax/tables') ? json({ items: [TABLE(), TABLE({ id: 'tv0', validFrom: '2025-07-01', validTo: '2026-06-30', fixedReason: 'effective', source: 'pack', packVersion: '1.0.0' })] }) : undefined));
    show(<TaxScreen />, shell(['hrm.statutory_tables.read']));
    expect(await screen.findByText('The product supplies no tax values')).toBeTruthy();
    const versions = await screen.findByRole('table', { name: 'Versions of test.slabs' });
    expect(within(versions).getByText('Fixed: used by a pay run')).toBeTruthy();
    expect(within(versions).getByText('Country pack 1.0.0')).toBeTruthy();
    await userEvent.click(within(versions).getAllByRole('button', { name: /Show the 2 rows of test.slabs/ })[1]!);
    const rows = await screen.findByRole('table', { name: /Rows of test.slabs/ });
    expect(within(rows).getAllByText('600,000').length).toBe(2);
    expect(within(rows).getByText('0.05')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New version' })).toBeNull();
  });

  it('adds a new version with exact decimals and says when it waits for a second payroll manager', async () => {
    serveTax((m, u) => {
      if (u.includes('/api/hrm/pay/tax/tables') && m === 'POST') return json({ status: 'pending', requestId: 'req-7' }, 202);
      if (u.includes('/api/hrm/pay/tax/tables')) return json({ items: [] });
      return undefined;
    });
    show(<TaxScreen />, shell(['hrm.statutory_tables.read', 'hrm.statutory_tables.create']));
    await userEvent.click(await screen.findByRole('button', { name: 'New version' }));
    const dialog = await screen.findByRole('dialog', { name: 'New table version' });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Table code/ }), 'test.slabs');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Description in English/ }), 'Test slabs');
    for (const [name, value] of [['month', '07'], ['day', '01'], ['year', '2027']] as const) {
      await userEvent.type(within(dialog).getByRole('spinbutton', { name: new RegExp(name, 'i') }), value);
    }
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Up to, row 1' }), '600000');
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Rate, row 1' }), '0.025');
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Currency, row 1' }), 'pkr');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save the version' }));
    await waitFor(() => expect(posts().some((p) => p.url.endsWith('/api/hrm/pay/tax/tables'))).toBe(true));
    expect(posts().find((p) => p.url.endsWith('/api/hrm/pay/tax/tables'))?.body).toEqual({
      code: 'test.slabs', kind: 'slab', validFrom: '2027-07-01', description: { en: 'Test slabs' }, rows: [{ seq: 1, upperBound: 600000, rate: 0.025, currencyCode: 'PKR' }],
    });
    expect(await screen.findByText(/applies once another payroll manager approves it/)).toBeTruthy();
  });

  it('an incomplete version is not sent', async () => {
    serveTax((_m, u) => (u.includes('/api/hrm/pay/tax/tables') ? json({ items: [] }) : undefined));
    show(<TaxScreen />, shell(['hrm.statutory_tables.read', 'hrm.statutory_tables.create']));
    expect(await screen.findByText('No statutory tables yet.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'New version' }));
    const dialog = await screen.findByRole('dialog', { name: 'New table version' });
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save the version' }));
    expect(await within(dialog).findByText(/Some values are missing/)).toBeTruthy();
    expect(posts().length).toBe(0);
  });
});

describe('FR-HRM-PAY-21 GHR-08 the preview', () => {
  it('previews a run with a chosen version and shows old, new and difference; nothing is saved', async () => {
    serveTax((_m, u) => {
      if (u.includes('/api/hrm/pay-runs')) return json({ items: [{ id: 'r1', runNo: 'PR-2026-11', companyId: 'c', status: 'calculated' }, { id: 'r0', runNo: 'PR-OLD', companyId: 'c', status: 'cancelled' }] });
      if (u.includes('/api/hrm/pay/tax/tables')) return json({ items: [TABLE()] });
      if (u.endsWith('/api/hrm/pay/tax/preview')) {
        return json({
          runId: 'r1', runNo: 'PR-2026-11', currencyCode: 'PKR', versions: [{ id: 'tv1', kind: 'table', code: 'test.slabs', validFrom: '2026-07-01' }], truncated: false,
          employees: [{ employmentId: 'e1', employeeNo: 'E-001', oldTax: '1000.00', newTax: '1250.50', difference: '250.50', oldProblem: null, newProblem: null }],
          totals: { employees: 1, oldTax: '1000.00', newTax: '1250.50', difference: '250.50' },
        });
      }
      return undefined;
    });
    show(<TaxScreen />, shell(['hrm.pay.tax.preview', 'hrm.statutory_tables.read']), '/?tab=preview');
    expect(await screen.findByText(/Nothing is saved/)).toBeTruthy();
    await userEvent.click(await screen.findByRole('button', { name: /Pay run/ }));
    expect(screen.queryByRole('option', { name: /PR-OLD/ })).toBeNull();
    await userEvent.click(await screen.findByRole('option', { name: /PR-2026-11/ }));
    await userEvent.click(await screen.findByRole('checkbox', { name: /test.slabs from/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    const table = await screen.findByRole('table', { name: 'Income tax per employee in PR-2026-11' });
    expect(posts().find((p) => p.url.endsWith('/preview'))?.body).toEqual({ runId: 'r1', versionIds: ['tv1'] });
    expect(within(table).getAllByText(/PKR.*250\.50/).length).toBeGreaterThan(0);
    await userEvent.click(within(table).getByRole('checkbox', { name: 'Choose E-001' }));
    await userEvent.click(screen.getByRole('button', { name: /Preview again for 1 chosen employee/ }));
    await waitFor(() => expect(posts().filter((p) => p.url.endsWith('/preview')).length).toBe(2));
    expect(posts().filter((p) => p.url.endsWith('/preview'))[1]?.body).toEqual({ runId: 'r1', versionIds: ['tv1'], employmentIds: ['e1'] });
  });

  it('FR_HRM_PAY_21 offers the tax rule versions by name, asks for a choice and sends the chosen one', async () => {
    serveTax((m, u) => {
      if (u.includes('/api/hrm/pay-runs')) return json({ items: [{ id: 'r1', runNo: 'PR-1', companyId: 'c', status: 'calculated' }] });
      if (u.endsWith('/api/hrm/pay/tax/rules')) return json({ items: [{ versionId: 'rv1', code: 'salaried', version: 2, validFrom: '2026-07-01', status: 'draft' }] });
      return m === 'POST' ? json({}, 500) : undefined;
    });
    show(<TaxScreen />, shell(['hrm.pay.tax.preview']), '/?tab=preview');
    expect(await screen.findByText(/You may not read the statutory tables/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    expect(posts().length).toBe(0);
    await userEvent.click(screen.getByRole('button', { name: /Pay run/ }));
    await userEvent.click(await screen.findByRole('option', { name: /PR-1/ }));
    await userEvent.click(screen.getByRole('button', { name: /Tax rule version/ }));
    await userEvent.click(await screen.findByRole('option', { name: /salaried v2/ }));
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    await waitFor(() => expect(posts().find((p) => p.url.endsWith('/preview'))?.body).toEqual({ runId: 'r1', versionIds: ['rv1'] }));
  });
});

describe('FR-HRM-PAY-22 previous-employer income', () => {
  const VIEW = { employmentId: 'e1', amountsShown: true, pending: [], items: [{ id: 'p1', taxYear: 2026, employerName: 'Earlier Co', taxableIncome: '400000.00', taxDeducted: '12000.00', fileId: 'f1', rowVersion: 3 }] };

  it('lists the income with its certificate and adds a record that waits for a second person', async () => {
    serveTax((m, u) => {
      if (u.includes('/previous-employer-income') && m === 'POST') return json({ status: 'pending', requestId: 'q1', action: 'add' }, 202);
      if (u.includes('/previous-employer-income')) return json(VIEW);
      return undefined;
    });
    show(<PreviousIncomePanel employmentId="e1" companyId="c" />, shell(['hrm.previous_employer_income.read', 'hrm.previous_employer_income.create']));
    const table = await screen.findByRole('table', { name: 'Income from previous employers' });
    expect(within(table).getByText('Earlier Co')).toBeTruthy();
    expect(within(table).getByText('400,000.00')).toBeTruthy();
    expect(await within(table).findByText('receipt.pdf')).toBeTruthy();
    expect(within(table).queryByRole('button', { name: /Change the income/ })).toBeNull();
    await userEvent.click(screen.getByRole('button', { name: 'Add previous-employer income' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add previous-employer income' });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Tax year/ }), '2026');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Employer/ }), 'Other Co');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Taxable income/ }), '150000');
    await userEvent.type(within(dialog).getByRole('textbox', { name: /^Tax deducted/ }), '0');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(posts().some((p) => p.url.includes('/previous-employer-income'))).toBe(true));
    expect(posts().find((p) => p.url.includes('/previous-employer-income'))?.body).toEqual({ action: 'add', taxYear: 2026, employerName: 'Other Co', taxableIncome: 150000, taxDeducted: 0 });
    expect(await screen.findByText('Your change applies once another person approves it.')).toBeTruthy();
  });

  it('hidden amounts are said, and a waiting change is listed', async () => {
    serveTax((_m, u) => (u.includes('/previous-employer-income') ? json({ ...VIEW, amountsShown: false, pending: [{ requestId: 'q1', requestedAt: '2026-11-20T05:00:00Z', mine: false }], items: [{ ...VIEW.items[0], taxableIncome: null, taxDeducted: null }] }) : undefined));
    show(<PreviousIncomePanel employmentId="e1" companyId="c" />, shell(['hrm.previous_employer_income.read']));
    expect(await screen.findByText(/Amounts are hidden/)).toBeTruthy();
    expect(screen.getAllByText('Hidden').length).toBe(2);
    expect(screen.getByText(/waits for approval/)).toBeTruthy();
  });
});

describe('FR-HRM-PAY-20 the tax explained in plain words', () => {
  it('says each figure of the working as a sentence', async () => {
    serveTax((_m, u) => (u.includes('/tax-explanation') ? json({
      resultId: 'res1', payRunId: 'r1', employmentId: 'e1', taxYear: 2026, amount: '1250.00', problem: null, rule: 'tax.test', ruleVersionId: 'v1', projection: 'remaining_months_equal',
      tables: [{ code: 'test.slabs', versionId: 'tv1', validFrom: '2026-07-01', kind: 'slab' }],
      breakdown: {
        thisPeriodRegular: '100000.00', thisPeriodInMonth: '0.00', thisPeriodAveraged: '0.00', thisPeriodSeparate: '0.00', thisPeriodExempt: '0.00', earlierTaxable: '400000.00', earlierSeparateIncome: '0.00',
        previousIncome: '50000.00', previousTax: '1000.00', projected: '700000.00', periodsLeft: 8, creditsAgainstIncome: '0.00', annualIncome: '1250000.00', creditsAgainstTax: '0.00',
        annualTax: '15000.00', averagedExtraTax: '0.00', taxDeducted: '5000.00', separateTax: '0.00', amount: '1250.00', trueUp: 'year_end', refund: false,
      },
    }) : undefined));
    show(<TaxExplained resultId="res1" currency="PKR" />, shell(['hrm.pay.trace.read']));
    const list = await screen.findByRole('list', { name: 'How the income tax was worked out' });
    expect(within(list).getByText(/Taxable pay this period: .?PKR 100,000\.00/)).toBeTruthy();
    expect(within(list).getByText(/Income expected in the rest of the year: .?PKR 700,000\.00/)).toBeTruthy();
    expect(within(list).getByText(/Annual tax on the year's income: .?PKR 15,000\.00/)).toBeTruthy();
    expect(within(list).getByText(/Tax already deducted this year \(here and by previous employers\)/)).toBeTruthy();
    expect(within(list).getByText('Spread over 8 periods including this one.')).toBeTruthy();
    expect(within(list).getByText(/Year-end adjustment/)).toBeTruthy();
    expect(within(list).queryByText(/Payments not taxed/)).toBeNull();
    expect(screen.getByText(/Tax rule tax.test, tax year 2026/)).toBeTruthy();
  });

  it('shows the problem in the server words', async () => {
    serveTax((_m, u) => (u.includes('/tax-explanation') ? json({ resultId: 'res1', payRunId: 'r1', employmentId: 'e1', taxYear: null, amount: null, problem: 'errors.hrm.tax.no_rule', rule: null, ruleVersionId: null, projection: null, tables: null, breakdown: null }) : undefined));
    show(<TaxExplained resultId="res1" currency="PKR" />, shell(['hrm.pay.trace.read']));
    expect(await screen.findByText('The tax could not be worked out')).toBeTruthy();
    expect(screen.getByText(/No income tax rule applies/)).toBeTruthy();
  });

  it('a refusal for the salary class shows the denied state', async () => {
    serveTax((_m, u) => (u.includes('/tax-explanation') ? problem('errors.hrm.tax.salary_class_required', 403) : undefined));
    show(<TaxExplained resultId="res1" currency="PKR" />, shell(['hrm.pay.trace.read']));
    expect(await screen.findByText('You may not see the tax working of this result.')).toBeTruthy();
  });
});

describe('the pure rules and the texts of the tax screens', () => {
  it('compares exact decimals and reads field errors by line', () => {
    expect(compareDecimal('25000.00', '25000')).toBe(0);
    expect(compareDecimal('25000.01', '25000')).toBe(1);
    expect(compareDecimal('999.9999', '1000')).toBe(-1);
    expect(fieldProblems({ 'lines[1].declaredAmount': ['errors.hrm.tax.amount_invalid'], lines: ['errors.hrm.tax.too_many_lines'] })).toEqual([
      { line: 2, field: 'declaredAmount', key: 'errors.hrm.tax.amount_invalid' }, { line: null, field: 'lines', key: 'errors.hrm.tax.too_many_lines' },
    ]);
    expect(rowBodies([{ ...emptyRow(0), lowerBound: ' 10 ', fixedAmount: '5' }])).toEqual([{ seq: 1, lowerBound: '10', fixedAmount: '5' }]);
  });

  it('every text exists in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    expect(Object.values(ur).every((v) => typeof v === 'string' && v.trim() !== '')).toBe(true);
  });
});
