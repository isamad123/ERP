import { act, fireEvent, render, screen } from '@testing-library/react-native';
import { AppState } from 'react-native';
import type { AppStateStatus } from 'react-native';
import { exactJson, readPaySummary } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { LookProvider } from '../shell/ui';
import { secureHolders } from '../files/secure';
import type { PayController } from './controller';
import { PayScreen } from './screens';

const secureCalls: boolean[] = [];
jest.mock('../../modules/erp-security/src', () => ({
  setSecureWindow: async (on: boolean) => { secureCalls.push(on); return true; },
  renderPdfPage: async () => null,
}));

const summary = readPaySummary(exactJson(JSON.stringify({
  employmentId: 'e1', employeeNo: 'E-1', amountsHidden: false,
  payslips: [{ id: 's1', runNo: 'PR-1', runKind: 'regular', taxYear: 2027, periodNo: 3, startDate: '2026-09-01', endDate: '2026-09-30', paymentDate: '2026-09-30', currencyCode: 'PKR', net: 1 }],
  breakdown: {
    payslipId: 's1', taxYear: 2027, periodNo: 3, currencyCode: 'PKR', paidDays: 30, earnings: [{ code: 'BASIC', name: { en: 'Basic salary', ur: 'بنیادی تنخواہ' }, amount: 2, ytd: 3 }],
    deductions: [{ code: 'TAX', name: { en: 'Income tax', ur: 'انکم ٹیکس' }, amount: 4, ytd: 5 }], employer: [], others: [], gross: 2, totalDeductions: 4, net: 1,
    yearToDate: { gross: 3, deductions: 5, net: 6, taxableIncome: 3, tax: 5, periods: 3 },
  },
  salaryHistory: null, loans: [{ id: 'l1', loanNo: 'L-1', status: 'active', typeName: { en: 'Car loan' }, currencyCode: 'PKR', installments: 10, installmentsLeft: 4, principal: 7, balance: 8 }],
  claims: [], certificates: { items: [] }, mobile: { cachePayrollMinutes: 0, idleMaskSeconds: 0, downloadAllowed: false },
}).replace('"net":1}],"breakdown"', '"net":45678.9000}],"breakdown"')));

function fake(overrides: Partial<Record<keyof PayController, unknown>> = {}): PayController & Record<string, jest.Mock> {
  return {
    load: jest.fn(async () => ({ kind: 'server', value: summary })),
    prove: jest.fn(async () => ({ kind: 'ok' })),
    openPayslip: jest.fn(async () => ({ kind: 'refused', code: 'errors.data.not_found' })),
    openCertificate: jest.fn(async () => ({ kind: 'offline' })),
    sharePayslip: jest.fn(async () => ({ kind: 'not_allowed' })),
    ...overrides,
  } as unknown as PayController & Record<string, jest.Mock>;
}

const clock = { now: () => new Date('2026-12-15T04:00:00Z') };
const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

describe('pay screens (S1.68d; FR-HRM-MOB-80, -81, MSEC-10, MUX-05, MUX-08)', () => {
  for (const language of ['en', 'ur'] as const) {
    it(`MOB-80 (${language}): the payslips show the period and the exact net; the layout follows the language's direction; every text is from the catalogue`, async () => {
      await wrap(language, <PayScreen controller={fake()} clock={clock} initial={null} />);
      expect(await screen.findByText(translate(language, 'py.payslip.open'))).toBeTruthy();
      expect(rendered()).toContain('2027');
      expect(rendered()).toContain('45,678.90');
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
      expect(rendered()).not.toMatch(/py\.[a-z_.]+/); // no catalogue key leaks as text
    });
  }

  it('MSEC-10: the secure-window flag is held while a pay screen is open and given back when it closes (no screenshot, blank in recent apps)', async () => {
    secureCalls.length = 0;
    const view = await wrap('en', <PayScreen controller={fake()} clock={clock} initial={null} />);
    expect(secureHolders()).toBe(1);
    expect(secureCalls).toEqual([true]);
    await act(async () => view.unmount());
    expect(secureHolders()).toBe(0);
    expect(secureCalls).toEqual([true, false]);
  });

  it('MOB-81: amounts hide at once when the app goes to the background; "Show amounts" reads the pay again (a run-out proof is asked again)', async () => {
    let listener: ((s: AppStateStatus) => void) | null = null;
    const spy = jest.spyOn(AppState, 'addEventListener').mockImplementation((_type, l) => { listener = l as (s: AppStateStatus) => void; return { remove: () => undefined } as ReturnType<typeof AppState.addEventListener>; });
    const c = fake();
    await wrap('en', <PayScreen controller={c} clock={clock} initial={null} />);
    expect(await screen.findByText('PKR 45,678.90')).toBeTruthy();
    await act(async () => listener?.('background'));
    expect(screen.queryByText('PKR 45,678.90')).toBeNull();
    expect(screen.getByText(translate('en', 'py.masked.title'))).toBeTruthy();
    expect(c.load).toHaveBeenCalledTimes(1);
    await fireEvent.press(screen.getByLabelText(translate('en', 'py.masked.show')));
    expect(await screen.findByText('PKR 45,678.90')).toBeTruthy();
    expect(c.load).toHaveBeenCalledTimes(2); // read again, not only unmasked (review S1.68d L4)
    spy.mockRestore();
  });

  it('MOB-81 (review S1.68d M2): the payslip PDF is gone from the screen while amounts are masked', async () => {
    let listener: ((s: AppStateStatus) => void) | null = null;
    const spy = jest.spyOn(AppState, 'addEventListener').mockImplementation((_type, l) => { listener = l as (s: AppStateStatus) => void; return { remove: () => undefined } as ReturnType<typeof AppState.addEventListener>; });
    const c = fake({ openPayslip: jest.fn(async () => ({ kind: 'file', bytes: new Uint8Array([37, 80, 68, 70]) })) });
    await wrap('en', <PayScreen controller={c} clock={clock} initial="s1" />);
    await fireEvent.press(await screen.findByLabelText(translate('en', 'py.payslip.pdf')));
    expect(await screen.findByText(translate('en', 'fl.viewer.unavailable'))).toBeTruthy(); // the viewer is open (the test's renderer gives no page)
    await act(async () => listener?.('background'));
    expect(screen.queryByText(translate('en', 'fl.viewer.loading'))).toBeNull();
    expect(screen.queryByText(translate('en', 'fl.viewer.unavailable'))).toBeNull();
    expect(screen.getByText(translate('en', 'py.masked.title'))).toBeTruthy();
    spy.mockRestore();
  });

  it('MOB-81: the server asks for a fresh proof first; the password goes to the controller once and the pay opens', async () => {
    const load = jest.fn().mockResolvedValueOnce({ kind: 'needs_proof' }).mockResolvedValue({ kind: 'server', value: summary });
    const c = fake({ load });
    await wrap('en', <PayScreen controller={c} clock={clock} initial={null} />);
    await fireEvent.changeText(await screen.findByLabelText(translate('en', 'py.proof.password')), 'secret');
    await fireEvent.press(screen.getByLabelText(translate('en', 'py.proof.confirm')));
    expect(c.prove).toHaveBeenCalledWith({ password: 'secret' });
    expect(await screen.findByText('PKR 45,678.90')).toBeTruthy();
  });

  it('GHR-06: an amount the person\'s role may not read says "not shown", never zero', async () => {
    const hidden = readPaySummary({ amountsHidden: true, payslips: [{ id: 's1', taxYear: 2027, periodNo: 3, startDate: '2026-09-01', endDate: '2026-09-30', currencyCode: 'PKR' }], mobile: {} });
    await wrap('en', <PayScreen controller={fake({ load: jest.fn(async () => ({ kind: 'server', value: hidden })) })} clock={clock} initial={null} />);
    expect(await screen.findByText(translate('en', 'py.amount.not_shown'))).toBeTruthy();
    expect(screen.getByText(translate('en', 'py.amounts_hidden'))).toBeTruthy();
    expect(rendered()).not.toContain('0.00');
  });

  it('MOB-80: a payslip shows earnings, deductions, totals and year to date; the loans tab shows balance and installments left; the PDF refusal is in plain words', async () => {
    const c = fake();
    await wrap('en', <PayScreen controller={c} clock={clock} initial="s1" />);
    expect(await screen.findByText('Basic salary')).toBeTruthy();
    expect(screen.getAllByText('Income tax').length).toBe(2); // the deduction line and the year-to-date tax
    expect(screen.getByText(translate('en', 'py.ytd.periods', { count: 3 }))).toBeTruthy();
    await fireEvent.press(screen.getByLabelText(translate('en', 'py.payslip.pdf')));
    expect(c.openPayslip).toHaveBeenCalledWith('s1');
    expect(await screen.findByText(translate('en', 'py.reason.not_found'))).toBeTruthy();
    expect(screen.queryByLabelText(translate('en', 'py.share.protected'))).toBeNull(); // the company does not let it leave the app
    await fireEvent.press(screen.getByLabelText(translate('en', 'py.back')));
    await fireEvent.press(await screen.findByLabelText(translate('en', 'py.tab.loans')));
    expect(screen.getByText(translate('en', 'py.loan.left', { count: 4, total: '10' }))).toBeTruthy();
    expect(screen.getByText('PKR 8.00')).toBeTruthy();
  });
});
