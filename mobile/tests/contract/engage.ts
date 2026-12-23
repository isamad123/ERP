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
  async request_and_ticket_written_offline_are_made_once(w) {
    const { s, api, c, outbox } = await engageWorld(w);
    const kinds = await c.fetchServiceKinds(api);
    const plain = kinds.find((k: any) => !k.isLetter);
    assert.ok(plain, 'a plain kind');
    w.network.cut();
    await outbox.enqueue(c.serviceCommand(plain.code, 'Please help', 'en'));
    await outbox.enqueue(c.ticketCommand(s.categoryId, 'Payslip question', 'Where is my payslip?'));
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
};
