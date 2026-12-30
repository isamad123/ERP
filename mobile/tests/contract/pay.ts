// The pay scenarios of the contract tests (slice S1.68d Build items 18, 20 and 22; R-1210 to R-1215), run by tests/Erp.IntegrationTests/Mobile/PayContractTests.cs against a real host of a
// customer with a locked payroll run and the payslips of two employees, each with a device-bound phone session. They use the app's real client layer (pay.ts): the summary and a payslip's file
// only after a fresh proof, exact amounts, another person's payslip "not found", the proof running out, and nothing of pay kept on the phone while the company's minutes are 0 (MD-27).
import assert from 'node:assert/strict';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  strangerToken: string;
  strangerSession: string;
  employmentId: string;
  slipId: string;
  strangerSlipId: string;
  net: string;
}

/** A decimal's digits without trailing zeros of the fraction, so "45000.0000" and "45000" compare as the same exact value (never through a float). */
const exact = (v: string) => (v.includes('.') ? v.replace(/0+$/, '').replace(/\.$/, '') : v);

export const payScenarios: Record<string, (w: World) => Promise<void>> = {
  // MOB-80, MOB-81, PAY-40, MSEC-09, MD-27: the summary and the file open only after a fresh proof; amounts are exact; another person's payslip is "not found"; the proof runs out.
  async pay_summary_step_up_payslip_file_and_another_persons_slip(w) {
    const s = (await w.ask('pay_setup')) as Setup;
    const c = w.client as any;
    w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession };
    const api = w.newApi();

    await assert.rejects(c.fetchPaySummary(api), (error: any) => {
      assert.equal(error.status, 403);
      assert.equal(c.payReason(error.code), 'step_up');
      return true;
    });
    await w.ask('pay_step_up', { session: s.employeeSession, minutesAgo: 0 });
    const summary = await c.fetchPaySummary(api);
    assert.equal(summary.employmentId, s.employmentId);
    assert.equal(summary.payslips.length, 1);
    assert.equal(summary.payslips[0].id, s.slipId);
    assert.equal(typeof summary.payslips[0].net, 'string', 'money is read as exact text');
    assert.equal(exact(summary.payslips[0].net), exact(s.net));
    assert.equal(summary.breakdown.payslipId, s.slipId);
    assert.ok(summary.breakdown.earnings.length > 0);
    assert.equal(exact(summary.breakdown.yearToDate.net), exact(s.net));
    // G1 (R-3265): the role Employee reads the history of its own salary.
    assert.ok(summary.salaryHistory.length > 0, 'the own salary history is answered');
    assert.equal(typeof summary.salaryHistory[0].grossAmount, 'string', 'money is read as exact text');
    assert.deepEqual(summary.mobile, { cachePayrollMinutes: 0, idleMaskSeconds: 0, downloadAllowed: false });

    // MD-27: the company's minutes are 0, so the cache keeps nothing and removes what was there.
    const cache = new c.PayCache(w.kv);
    await w.kv.set(c.PayCache.key, 'left over');
    assert.equal(await cache.save(await c.fetchPaySummaryText(api), summary.mobile.cachePayrollMinutes, w.clock.now()), 'not_kept');
    assert.equal(w.kv.map.size, 0);

    const pdf = await c.fetchPayslipFile(api, s.slipId, false);
    assert.equal(Buffer.from(pdf.slice(0, 4)).toString('latin1'), '%PDF');

    // Another person's payslip and breakdown are "not found", also with a fresh proof.
    w.tokens.current = { accessToken: s.strangerToken, refreshToken: 'contract-no-refresh', sessionId: s.strangerSession };
    const stranger = w.newApi();
    await w.ask('pay_step_up', { session: s.strangerSession, minutesAgo: 0 });
    await assert.rejects(c.fetchPayslipFile(stranger, s.slipId, false), (error: any) => error.status === 404 && c.payReason(error.code) === 'not_found');
    await assert.rejects(c.fetchPaySummary(stranger, { payslipId: s.slipId }), (error: any) => error.status === 404);
    const own = await c.fetchPaySummary(stranger);
    assert.equal(own.payslips[0].id, s.strangerSlipId);

    // The proof lasts the company's step-up minutes: an older one is asked again, for the summary and the file alike.
    w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession }; // the token store is shared by both clients
    await w.ask('pay_step_up', { session: s.employeeSession, minutesAgo: 6 });
    await assert.rejects(c.fetchPaySummary(api), (error: any) => c.payReason(error.code) === 'step_up');
    await assert.rejects(c.fetchPayslipFile(api, s.slipId, false), (error: any) => c.payReason(error.code) === 'step_up');
  },
};
