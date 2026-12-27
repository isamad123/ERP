// The leave scenarios of the contract tests (slice S1.68b Build item 12; R-1019, R-1077), run by tests/Erp.IntegrationTests/Mobile/LeaveContractTests.cs against a real host of a
// customer with an employee, a line manager, a leave type with a policy and a granted balance. They use the app's real client layer (leave.ts): the summary, the history, the
// preview, applying, a draft, the approver's decision and the server's refusals as the app reads them. The app never decides: every verdict below is the server's.
import assert from 'node:assert/strict';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  managerToken: string;
  managerSession: string;
  typeId: string;
  noPolicyTypeId: string;
  today: string;
}

const addDays = (iso: string, days: number) => new Date(Date.parse(`${iso}T00:00:00Z`) + days * 86_400_000).toISOString().slice(0, 10);

async function leaveWorld(w: World) {
  const s = (await w.ask('leave_setup')) as Setup;
  const as = (who: 'employee' | 'manager') => {
    w.tokens.current = who === 'employee'
      ? { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession }
      : { accessToken: s.managerToken, refreshToken: 'contract-no-refresh', sessionId: s.managerSession };
    return w.newApi();
  };
  return { s, as, c: w.client as any };
}

const input = (s: Setup, day: string, extra: Record<string, unknown> = {}) => ({ leaveTypeId: s.typeId, startDate: day, endDate: day, reason: 'Contract test', ...extra });

export const leaveScenarios: Record<string, (w: World) => Promise<void>> = {
  // MOB-50, MOB-51, MOB-52, LVE-04: the summary gives the balance, the preview the effect before sending, applying makes one request, and the history and the detail show it waiting.
  async leave_summary_preview_apply_and_track(w) {
    const { s, as, c } = await leaveWorld(w);
    const api = as('employee');
    const before = await c.fetchLeaveSummary(api);
    const type = before.balances.find((b: any) => b.leaveTypeId === s.typeId);
    assert.ok(type, 'the type is in the summary');
    assert.equal(type.balance, 10);
    assert.equal(type.pending, 0);
    assert.equal(type.policy.model, 'manual');
    assert.ok(Array.isArray(before.holidays), 'the holiday list is read (empty when the calendar has none)');
    const day = addDays(s.today, 2);
    const preview = await c.previewLeave(api, input(s, day));
    assert.equal(preview.allowed, true, JSON.stringify(preview));
    assert.equal(preview.balance, 10);
    assert.equal(preview.after, 9);
    assert.equal(preview.days.length, 1);
    assert.equal((await c.fetchLeaveHistory(api)).total, 0, 'a preview saves nothing');
    const saved = await c.createLeave(api, input(s, day), true);
    assert.equal(saved.status, 'submitted');
    assert.match(saved.requestNo, /^LV-/);
    const after = await c.fetchLeaveSummary(api);
    assert.equal(after.balances.find((b: any) => b.leaveTypeId === s.typeId).pending, 1);
    const history = await c.fetchLeaveHistory(api, { status: 'submitted' });
    assert.equal(history.total, 1);
    const row = history.items[0];
    assert.equal(row.id, saved.id);
    assert.deepEqual(c.leaveChip(row.status), { code: 'pending', tone: 'wait' });
    assert.deepEqual(row.actions, ['withdraw']);
    const detail = await c.fetchLeaveDetail(api, saved.id);
    assert.equal(detail.status, 'submitted');
    assert.equal(detail.requestNo, saved.requestNo);
    // the same day again: the server refuses, and the app reads the reason in plain words (MUX-08)
    await assert.rejects(c.createLeave(api, input(s, day), true), (error: any) => {
      assert.equal(error.code, 'errors.hrm.leave.request.overlap');
      assert.equal(c.leaveReasonCode(error.code), 'overlap');
      return true;
    });
    // withdrawn through the approvals, as the web does: no longer waiting
    await c.withdrawLeave(api, row.workflowInstanceId, 'Changed my mind');
    assert.equal((await c.fetchLeaveHistory(api, { status: 'submitted' })).total, 0);
  },

  // MOB-51, MOB-52, LVE-17, FR-XM-32: a draft is saved, changed and sent; the person cannot decide their own request; the line manager sees the task and the cover and approves it;
  // the person then sees it approved with the actions the server still offers.
  async leave_draft_send_and_manager_decides(w) {
    const { s, as, c } = await leaveWorld(w);
    const employee = as('employee');
    const day = addDays(s.today, 3);
    const draft = await c.createLeave(employee, input(s, day), false);
    assert.equal(draft.status, 'draft');
    let row = (await c.fetchLeaveHistory(employee, { status: 'draft' })).items[0];
    assert.deepEqual(row.actions, ['submit', 'edit', 'cancel']);
    const changed = await c.updateLeaveDraft(employee, draft.id, input(s, day, { reason: 'Changed the reason' }), draft.rowVersion);
    assert.equal(changed.status, 'draft');
    const sent = await c.submitLeave(employee, changed.id, changed.rowVersion);
    assert.equal(sent.status, 'submitted');
    const { taskId } = await w.ask('leave_task', { requestId: sent.id });
    // one's own request: the server refuses and nothing changes (FR-XM-32)
    await assert.rejects(c.decideTask(employee, taskId, 'approve', ''), (error: any) => {
      assert.ok(error.status >= 400, `a refusal, got ${error.status}`);
      return true;
    });
    assert.equal((await c.fetchLeaveDetail(employee, sent.id)).status, 'submitted');
    // the line manager's page: the task, the request and the team's cover
    const manager = as('manager');
    const task = await c.fetchTask(manager, taskId);
    assert.equal(task.documentId, sent.id);
    assert.ok(task.actions.includes('approve'), JSON.stringify(task));
    const detail = await c.fetchLeaveDetail(manager, task.documentId);
    assert.equal(detail.requestNo, sent.requestNo);
    const cover = await c.fetchCoverage(manager, task.documentId);
    assert.equal(typeof cover.teamKnown, 'boolean');
    const decided = await c.decideTask(manager, taskId, 'approve', 'Enjoy');
    assert.equal(decided.status, 'approved');
    // back on the person's phone
    const mine = as('employee');
    row = (await c.fetchLeaveHistory(mine, { status: 'approved' })).items[0];
    assert.equal(row.id, sent.id);
    assert.deepEqual(c.leaveChip(row.status), { code: 'approved', tone: 'ok' });
    assert.ok(row.actions.includes('cancel') && row.actions.includes('change'), `got ${row.actions}`);
    const summary = await c.fetchLeaveSummary(mine);
    assert.equal(summary.balances.find((b: any) => b.leaveTypeId === s.typeId).pending, 0);
    // the approver's comment reaches the person's own request page (MOB-52)
    const notes = await c.fetchDecisionNotes(mine, row.workflowInstanceId ?? (await c.fetchLeaveDetail(mine, sent.id)).workflowInstanceId);
    assert.ok(notes.some((n: any) => n.status === 'approved' && n.comment === 'Enjoy'), JSON.stringify(notes));
  },

  // S1.71d (R-2644, FR-KRN-WFL-07): the line manager asks before deciding, the person reads the question in their request and answers it, and the manager reads both.
  async leave_question_is_asked_and_answered(w) {
    const { s, as, c } = await leaveWorld(w);
    const employee = as('employee');
    const sent = await c.createLeave(employee, input(s, addDays(s.today, 4)), true);
    const { taskId } = await w.ask('leave_task', { requestId: sent.id });
    const manager = as('manager');
    assert.equal((await c.fetchTask(manager, taskId)).canAsk, true);
    await c.askQuestion(manager, taskId, 'Who covers you?');
    const mine = as('employee');
    const asked = await c.fetchAskedRequests(mine);
    assert.equal(asked.length, 1, JSON.stringify(asked));
    assert.equal(asked[0].questions[0].text, 'Who covers you?');
    await c.answerQuestion(mine, asked[0].id, 'Bilal does');
    assert.equal((await c.fetchAskedRequests(mine)).length, 0);
    assert.ok((await c.fetchQuestions(mine, asked[0].id)).some((q: any) => q.answer && q.text === 'Bilal does'));
    // a second answer finds no question
    await assert.rejects(c.answerQuestion(mine, asked[0].id, 'Again'), (error: any) => {
      assert.equal(error.code, 'errors.workflow.no_question');
      return true;
    });
    const back = as('manager');
    const task = await c.fetchTask(back, taskId);
    assert.deepEqual(task.questions.map((q: any) => [q.answer, q.text]), [[false, 'Who covers you?'], [true, 'Bilal does']]);
  },

  // MUX-08, LVE-04: the server's refusals reach the screen as readable reasons: no policy for a type, a bad filter, a stranger's request.
  async leave_refusals_are_readable(w) {
    const { s, as, c } = await leaveWorld(w);
    const api = as('employee');
    const summary = await c.fetchLeaveSummary(api);
    const none = summary.balances.find((b: any) => b.leaveTypeId === s.noPolicyTypeId);
    assert.ok(none && none.policy === null && none.noPolicy, 'a type no policy covers says so');
    const preview = await c.previewLeave(api, { leaveTypeId: s.noPolicyTypeId, startDate: addDays(s.today, 2), endDate: addDays(s.today, 2) });
    assert.equal(preview.allowed, false);
    assert.equal(c.leaveReasonCode(preview.error), 'no_policy');
    await assert.rejects(c.fetchLeaveHistory(api, { status: 'bogus' }), (error: any) => {
      assert.equal(error.status, 400);
      assert.match(JSON.stringify(error.extensions), /status_invalid/);
      return true;
    });
    await assert.rejects(c.fetchLeaveHistory(api, { from: addDays(s.today, 9), to: addDays(s.today, 2) }), (error: any) => error.status === 400);
    // a request id that is not the person's own is "not found" (never another person's data)
    await assert.rejects(c.fetchLeaveDetail(api, '00000000-0000-7000-8000-000000000001'), (error: any) => error.status === 404);
  },
};
