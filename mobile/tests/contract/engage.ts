// The requests, announcements, polls, surveys and search scenarios of the contract tests (slice S1.71a Build item 6), run by tests/Erp.IntegrationTests/Mobile/EngageContractTests.cs against
// a real host of a customer with an HR user and an employee with a phone. They use the app's real client layer: a request and a helpdesk ticket written without a connection are made
// once when it returns, a letter request is never queued, the engagement reads are read by the app's readers, and search finds only the person's own.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  categoryId: string;
  letterKind: string;
  announcementId: string;
  pollId: string;
  surveyId: string;
}

async function engageWorld(w: World) {
  const s = (await w.ask('engage_setup')) as Setup;
  w.tokens.current = { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession };
  const api = w.newApi();
  const c = w.client as any;
  const { DatabaseSync } = await import('node:sqlite');
  const db = new DatabaseSync(':memory:');
  const port: any = {
    async run(sql: string, params: unknown[] = []) { db.prepare(sql).run(...(params as never[])); },
    async all(sql: string, params: unknown[] = []) { return db.prepare(sql).all(...(params as never[])) as never[]; },
    async transaction<T>(steps: (tx: unknown) => Promise<T>) { db.exec('begin'); try { const r = await steps(port); db.exec('commit'); return r; } catch (e) { db.exec('rollback'); throw e; } },
  };
  const store = new c.OfflineStore(port);
  await store.open();
  const outbox = new c.Outbox(api, c.outboxStoreOf(store), w.clock, () => randomUUID());
  return { s, api, c, outbox };
}

export const engageScenarios: Record<string, (w: World) => Promise<void>> = {
  // FR-HRM-NTF-09, FR-HRM-NTF-04: the notices are read and marked, and a phone-alert choice is kept by the server with the names of its kinds.
  async notices_and_alert_choices(w) {
    const { api, c } = await engageWorld(w);
    const page = await c.fetchNotices(api, 0);
    const mine = page.items.find((n: any) => n.title === 'Your request was approved');
    assert.ok(mine && !mine.read && mine.link === '/approvals', JSON.stringify(page.items));
    await c.markNoticeRead(api, mine.id);
    assert.equal((await c.fetchNotices(api, 0)).items.find((n: any) => n.id === mine.id).read, true);
    await c.markAllNoticesRead(api);
    assert.equal((await c.fetchNotices(api, 0)).unread, 0);
    const choices = await c.fetchPushChoices(api);
    const pay = choices.find((x: any) => x.group === 'pay');
    assert.ok(pay && pay.enabled && pay.names.en === 'Pay' && pay.names.ur.length > 0, JSON.stringify(choices));
    await api.json('PUT', '/api/ntf/centre/preferences', { preferences: [{ eventGroup: 'pay', channel: 'push', enabled: false }] });
    assert.equal((await c.fetchPushChoices(api)).find((x: any) => x.group === 'pay').enabled, false);
  },

  async request_and_ticket_written_offline_are_made_once(w) {
    const { s, api, c, outbox } = await engageWorld(w);
    const kinds = await c.fetchServiceKinds(api);
    const plain = kinds.find((k: any) => !k.isLetter);
    assert.ok(plain, 'a plain kind');
    w.network.cut();
    await outbox.enqueue(c.serviceCommand(plain.code, 'Please help', 'en'));
    await outbox.enqueue({ ...c.ticketCommand(s.categoryId, 'Payslip question', 'Where is my payslip?'), capturedAt: new Date(w.clock.now().getTime() + 1) }); // after the request, also within one millisecond
    await outbox.flush(true);
    assert.equal((await outbox.list()).filter((i: any) => i.state === 'captured').length, 2);
    w.network.restore();
    await outbox.flush(true);
    const items = await outbox.list();
    assert.deepEqual(items.map((i: any) => i.state), ['accepted', 'accepted'], JSON.stringify(items));
    // the same keys again answer the first result: nothing is made twice
    for (const item of items) await api.command(item.method, item.path, { ...(item.command === c.SERVICE_COMMAND ? { kind: plain.code, note: 'Please help', language: 'en' } : { categoryId: s.categoryId, subject: 'Payslip question', body: 'Where is my payslip?', channel: 'mobile' }) }, { idempotencyKey: item.key, capturedAt: new Date(item.capturedAt) });
    const requests = await c.fetchServiceRequests(api);
    assert.equal(requests.length, 1);
    assert.equal(requests[0].status, 'submitted');
    const tickets = await c.fetchMyTickets(api);
    assert.equal(tickets.length, 1);
    await c.replyTicket(api, tickets[0].id, 'Thank you');
    const thread = await c.fetchTicket(api, tickets[0].id);
    assert.equal(thread.messages.length, 2);
    // the test's clock stands still, so the two messages have one capture time and no order between them
    assert.deepEqual(thread.messages.map((m: any) => m.body).sort(), ['Thank you', 'Where is my payslip?']);
    assert.equal((await c.fetchCategories(api)).length, 1);
    // a queued letter request is refused in words the app has, and nothing is made
    await assert.rejects(() => api.command('POST', '/api/hrm/me/service-requests', { kind: s.letterKind, note: null, language: 'en' }, { idempotencyKey: randomUUID() }), (e: any) => e.code === 'errors.sync.online_only');
    assert.equal((await c.fetchServiceRequests(api)).length, 1);
    const groups = await c.fetchSearch(api, requests[0].requestNo);
    assert.equal(groups.find((g: any) => g.kind === 'requests')?.items.length, 1, JSON.stringify(groups));
    const found = await c.fetchSearch(api, 'Paysl');
    assert.equal(found.find((g: any) => g.kind === 'helpdesk')?.items.length, 1, JSON.stringify(found));
    await c.cancelServiceRequest(api, requests[0].id);
  },

  async announcements_polls_and_surveys_read_and_answer(w) {
    const { s, api, c } = await engageWorld(w);
    const [news] = await c.fetchAnnouncements(api);
    assert.equal(news.id, s.announcementId);
    assert.equal(news.requiresAck, true);
    assert.deepEqual(news.lines, ['The office is closed.']);
    await c.acknowledgeAnnouncement(api, news.id);
    assert.ok((await c.fetchAnnouncements(api))[0].acknowledgedAt);
    const [poll] = await c.fetchMyPolls(api);
    assert.equal(poll.id, s.pollId);
    assert.equal(poll.options.length, 2);
    await c.vote(api, poll.id, ['yes']);
    assert.equal((await c.fetchMyPolls(api))[0].voted, true);
    const [survey] = await c.fetchMySurveys(api);
    assert.equal(survey.id, s.surveyId);
    assert.equal(survey.questions[0].type, 'rating');
    await c.respondSurvey(api, survey.id, { q1: 4 });
    assert.equal((await c.fetchMySurveys(api))[0].completed, true);
    await assert.rejects(() => c.respondSurvey(api, survey.id, { q1: 5 }), (e: any) => e.code === 'errors.hrm.engagement.already_answered');
    assert.deepEqual(await c.fetchMyPublications(api), []);
  },

  // MOB-79, -110, -111, -130, -141, -150 (S1.76a, for the frozen contract): what a person who has none of it yet reads. The lists are there and empty, pay asks for the password first, and what
  // does not exist is refused in the server's words.
  async reads_of_a_person_with_nothing_yet(w) {
    const { api, c } = await engageWorld(w);
    assert.equal((await c.fetchDirectory(api, '')).enabled, true);
    assert.ok(Array.isArray(await c.fetchReturnedReviews(api)));
    const today = w.clock.now().toISOString().slice(0, 10);
    assert.ok(Array.isArray(await c.fetchOwnPositions(api, today)));
    for (const path of ['/api/hrm/me/internal-jobs?page=1&pageSize=20', '/api/hrm/me/internal-applications', '/api/wf/inbox?limit=20', '/api/sync/entities']) assert.equal((await api.json('GET', path)).status, 200, path);
    const refused = async (call: Promise<unknown>, status: number, code?: string) => assert.rejects(call, (e: any) => { assert.equal(e.status, status, e.code); if (code) assert.equal(e.code, code); return true; });
    await refused(c.fetchMyBenefits(api), 403, 'errors.iam.step_up.required');
    await refused(c.fetchMyDeclarations(api), 403, 'errors.iam.step_up.required');
    const nobody = '019c0000-0000-7000-8000-000000000009';
    for (const [method, path, body] of [
      ['GET', `/api/hrm/me/internal-jobs/${nobody}`, undefined], ['POST', `/api/hrm/me/internal-applications/${nobody}/withdraw`, {}], ['POST', `/api/hrm/leave-requests/${nobody}/cancel`, { reason: 'x', rowVersion: 1 }],
      ['POST', `/api/hrm/letters/${nobody}/acknowledge`, { rowVersion: 1 }], ['POST', `/api/hrm/policy-publications/${nobody}/acknowledge`, {}], ['POST', `/api/hrm/helpdesk/tickets/${nobody}/rating`, { score: 4, comment: null }],
    ] as const) await refused(api.json(method, path, body), 404);
  },
};
