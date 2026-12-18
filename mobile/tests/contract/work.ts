// The learning and performance scenarios of the contract tests (slice S1.71b Build item 12; R-1502), run by tests/Erp.IntegrationTests/Mobile/WorkContractTests.cs against a real host of a customer
// with an HR user, an approver, an employee with a phone, a course and an open session. They use the app's real client layer (learning.ts, performance.ts): the person's own learning,
// the catalogue, the server's enrolment check, the request that waits for approval, a withdrawal, and the performance reads of a person with no cycle. The app never decides: every
// verdict below is the server's.
import assert from 'node:assert/strict';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  courseId: string;
  sessionId: string;
}

async function workWorld(w: World) {
  const s = (await w.ask('work_setup')) as Setup;
  w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession };
  return { s, api: w.newApi(), c: w.client as any };
}

export const workScenarios: Record<string, (w: World) => Promise<void>> = {
  // MOB-120, LND-10: own learning is empty at first; the catalogue shows the open session with its seats; the server's check allows it; the request waits for approval, a second one is refused,
  // and once HR approves it shows as enrolled and may be withdrawn.
  async learning_catalogue_check_request_approve_and_withdraw(w) {
    const { s, api, c } = await workWorld(w);
    const mine = await c.fetchMyLearning(api);
    assert.equal(mine.enrolments.length, 0);
    assert.deepEqual(await c.fetchMyRequirements(api), []);
    assert.deepEqual(await c.fetchMyCertifications(api), []);
    const catalogue = await c.fetchCatalogue(api);
    const course = catalogue.find((x: any) => x.id === s.courseId);
    assert.ok(course, 'the course is in the catalogue');
    assert.equal(course.sessions.length, 1);
    assert.equal(course.sessions[0].seatsLeft, 5);
    assert.equal((await c.fetchCatalogue(api, 'zzz-no-such-course')).length, 0);
    const check = await c.checkEnrolment(api, s.sessionId);
    assert.equal(check.allowed, true, JSON.stringify(check));
    const asked = await c.requestEnrolment(api, s.sessionId);
    assert.equal(asked.status, 'nominated');
    assert.equal(asked.waitingForApproval, true);
    const waiting = await c.fetchMyLearning(api);
    assert.equal(waiting.enrolments.length, 1);
    assert.equal(waiting.enrolments[0].status, 'nominated');
    assert.deepEqual(c.learningChip('nominated'), { code: 'nominated', tone: 'wait' });
    await assert.rejects(() => c.requestEnrolment(api, s.sessionId), (e: any) => typeof e.code === 'string' && e.code.startsWith('errors.'));
    await w.ask('work_approve', { enrolmentId: asked.id });
    const enrolled = await c.fetchMyLearning(api);
    assert.equal(enrolled.enrolments[0].status, 'enrolled');
    assert.equal(enrolled.enrolments[0].canWithdraw, true);
    await c.withdrawEnrolment(api, asked.id);
    assert.equal((await c.fetchMyLearning(api)).enrolments[0].status, 'withdrawn');
  },

  // MOB-130, PRF-11: a person who is in no review cycle has no cycles or reviews, and the server answers a result of a participant they do not own with a refusal the app can read.
  async performance_reads_of_a_person_in_no_cycle(w) {
    const { api, c } = await workWorld(w);
    assert.deepEqual(await c.fetchMyCycles(api), []);
    assert.deepEqual(await c.fetchMyReviews(api), []);
    await assert.rejects(() => c.fetchMyResult(api, '019c0000-0000-7000-8000-000000000001'), (e: any) => e.status === 404 || e.status === 403);
    await assert.rejects(() => c.fetchReviewForm(api, '019c0000-0000-7000-8000-000000000002'), (e: any) => e.status === 404 || e.status === 403);
  },
};
