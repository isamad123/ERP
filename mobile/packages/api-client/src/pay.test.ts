import { PayCache, exactJson, payReason, readPaySummary } from './pay.ts';
import type { KeyValueStore } from './types.ts';

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k) => data.get(k) ?? null, set: async (k, v) => { data.set(k, v); }, remove: async (k) => { data.delete(k); } };
}

const TEXT = JSON.stringify({
  employmentId: 'e1', employeeNo: 'E-1', amountsHidden: false,
  payslips: [{ id: 's1', runNo: 'PR-1', runKind: 'regular', taxYear: 2027, periodNo: 3, startDate: '2026-09-01', endDate: '2026-09-30', currencyCode: 'PKR', net: 0 }],
  breakdown: { payslipId: 's1', taxYear: 2027, periodNo: 3, currencyCode: 'PKR', earnings: [{ code: 'BASIC', name: { en: 'Basic' }, amount: 0, ytd: 0 }], deductions: [], employer: [], others: [], gross: 0, totalDeductions: 0, net: 0,
    yearToDate: { gross: 0, deductions: 0, net: 0, taxableIncome: 0, tax: 0, periods: 3 } },
  salaryHistory: null, loans: [{ id: 'l1', loanNo: 'L-1', status: 'active', currencyCode: 'PKR', installments: 10, installmentsLeft: 4 }], claims: [], certificates: { items: [{ id: 'c1', taxYear: 2026, versionNo: 2, provisional: false }] },
  mobile: { cachePayrollMinutes: 0, idleMaskSeconds: 30, downloadAllowed: true },
}).replace('"net":0}],"breakdown"', '"net":123456789012345.6789}],"breakdown"').replace('"amount":0,"ytd":0', '"amount":50000.0000,"ytd":150000.0000');

describe('pay client layer (S1.68d; FR-HRM-MOB-80, -81, MD-27, R-1210 to R-1213)', () => {
  it('MOB-80: money is read digit for digit, never through a floating-point number; a section the server left out stays null', () => {
    const s = readPaySummary(exactJson(TEXT));
    expect(s.payslips[0]?.net).toBe('123456789012345.6789'); // a JS number would give 123456789012345.67
    expect(s.breakdown?.earnings[0]).toMatchObject({ code: 'BASIC', amount: '50000.0000', ytd: '150000.0000' });
    expect(s.breakdown?.yearToDate?.periods).toBe(3);
    expect(s.salaryHistory).toBeNull();
    expect(s.loans?.[0]).toMatchObject({ loanNo: 'L-1', principal: null, balance: null, installmentsLeft: 4 });
    expect(s.certificates).toEqual([{ id: 'c1', taxYear: 2026, versionNo: 2, provisional: false, createdAt: null }]);
    expect(s.mobile).toEqual({ cachePayrollMinutes: 0, idleMaskSeconds: 30, downloadAllowed: true });
    expect(s.employments).toBeNull();
    const two = readPaySummary({ employments: [{ employmentId: 'e1', employeeNo: 'E-1' }, { employmentId: 'e0', employeeNo: 'E-0' }], payslips: [{ id: 's0', employmentId: 'e0', employeeNo: 'E-0' }] });
    expect(two.employments).toHaveLength(2);
    expect(two.payslips[0]).toMatchObject({ employmentId: 'e0', employeeNo: 'E-0' });
    // a member that only looks like money in its name is not touched
    expect(exactJson('{"taxYear":2027,"tax":12.5}')).toEqual({ taxYear: 2027, tax: '12.5' });
  });

  it('MOB-81: an amount the field rules hide is null (shown as "not shown"), never zero', () => {
    const s = readPaySummary({ amountsHidden: true, payslips: [{ id: 's1', taxYear: 2027, periodNo: 1 }], breakdown: { payslipId: 's1', earnings: [{ code: 'BASIC', name: {} }] } });
    expect(s.amountsHidden).toBe(true);
    expect(s.payslips[0]?.net).toBeNull();
    expect(s.breakdown?.earnings[0]?.amount).toBeNull();
    expect(s.breakdown?.gross).toBeNull();
  });

  it('MD-27: with 0 minutes nothing of pay is written and anything left from before is removed; with minutes it lasts exactly that long', async () => {
    const kv = memory();
    const cache = new PayCache(kv);
    const now = new Date('2026-12-15T04:00:00Z');
    kv.data.set(PayCache.key, 'left from an earlier setting');
    expect(await cache.save(TEXT, 0, now)).toBe('not_kept');
    expect(kv.data.size).toBe(0);
    expect(await cache.read(now)).toBeNull();

    expect(await cache.save(TEXT, 5, now)).toBe('kept');
    const kept = await cache.read(new Date('2026-12-15T04:04:59Z'));
    expect(kept?.summary.payslips[0]?.net).toBe('123456789012345.6789');
    expect(await cache.read(new Date('2026-12-15T04:05:00Z'))).toBeNull();
    expect(kv.data.size).toBe(0); // read past its minutes removes it
    // review S1.68d L1: a summary saved "later" than now (the phone's clock was set back) is not trusted
    await cache.save(TEXT, 30, now);
    expect(await cache.read(new Date('2026-12-15T03:50:00Z'))).toBeNull();
    expect(kv.data.size).toBe(0);
    await cache.save(TEXT, 5, now);
    await cache.clear();
    expect(kv.data.size).toBe(0);
  });

  it('MUX-08: refusals are plain reasons', () => {
    expect(payReason('errors.iam.step_up.required')).toBe('step_up');
    expect(payReason('errors.iam.device.not_trusted')).toBe('not_trusted');
    expect(payReason('errors.data.not_found')).toBe('not_found');
    expect(payReason('errors.hrm.payslip.password_not_set')).toBe('password_not_set');
    expect(payReason('errors.something.new')).toBe('generic');
  });
});
