// The exit, grievance and asset scenarios of the contract tests (slice S1.71c Build item 17), run by tests/Erp.IntegrationTests/Mobile/ExitContractTests.cs against a real host. They use the
// app's real client layer: a resignation is sent, taken back, sent again and accepted; the exit form goes to HR and is never read back; a grievance is raised, listed without its words, not
// opened by the person who raised it, unknown to the person it is about, and nowhere in the phone's encrypted store after a full synchronisation; an asset is confirmed and asked back.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  otherToken: string;
  otherSession: string;
  otherEmployment: string;
  lastDay: string;
  assetId: string;
}

const SECRET = 'CONTRACT-SECRET nobody may read this';

async function exitWorld(w: World) {
  const s = (await w.ask('exit_setup')) as Setup;
  const as = (token: string, session: string) => { w.tokens.current = { accessToken: token, refreshToken: 'contract-no-refresh', sessionId: session }; };
  as(s.employeeToken, s.employeeSession);
  return { s, api: w.newApi(), c: w.client as any, as };
}

export const exitScenarios: Record<string, (w: World) => Promise<void>> = {
  async resignation_is_sent_taken_back_and_accepted_and_the_exit_form_is_never_read_back(w) {
    const { s, api, c } = await exitWorld(w);
    const before = await c.fetchExit(api);
    assert.equal(before.mayResign, true);
    assert.equal(before.notice.days, null, 'the test company has no notice policy');
    assert.equal((await c.fetchExit(api, s.lastDay)).notice.lastWorkingDay, s.lastDay);
    const reasons = await c.fetchExitReasons(api);
    assert.ok(reasons.length > 0 && reasons[0].label.en);
    await assert.rejects(() => c.resign(api, '', null, ''), (e: any) => e.code === 'errors.hrm.separations.no_notice_policy');
    await c.resign(api, s.lastDay, reasons[0].code, '');
    const sent = await c.fetchExit(api);
    assert.equal(sent.separation.status, 'submitted');
    assert.equal(sent.mayResign, false);
    await c.withdrawResignation(api, sent.separation.withdrawInstanceId);
    assert.equal((await c.fetchExit(api)).separation.status, 'withdrawn');
    await c.resign(api, s.lastDay, null, 'Moving away');
    await w.ask('exit_approve');
    const exit = await c.fetchExit(api);
    assert.equal(exit.separation.status, 'accepted');
    assert.equal(exit.separation.withdrawInstanceId, null);
    assert.deepEqual(exit.interview.map((i: any) => [i.kind, i.form]), [['form', 'not_started'], ['meeting', null]]);
    assert.equal(exit.checklist.total, 3);

    const [item, meeting] = exit.interview;
    const form = await c.openExitForm(api, item.itemId);
    assert.equal(form.canEdit, true);
    assert.deepEqual(form.blocks.map((b: any) => b.kind), ['section', 'long_text']);
    form.rowVersion = await c.saveExitForm(api, form, { why: SECRET });
    await c.submitExitForm(api, form.responseId);
    const back = await c.openExitForm(api, item.itemId);
    assert.equal(back.canEdit, false);
    assert.deepEqual([back.answers, back.blocks], [{}, []]);
    await assert.rejects(() => c.saveExitForm(api, back, { why: 'changed' }), (e: any) => e.status === 409);
    await c.markClearanceDone(api, { id: meeting.itemId, rowVersion: meeting.rowVersion }, 'After lunch');
    const after = await c.fetchExit(api);
    assert.deepEqual(after.interview.map((i: any) => [i.form, i.status]), [['sent', 'pending'], [null, 'done']]);
    assert.doesNotMatch(JSON.stringify(after), /CONTRACT-SECRET/);
    const tasks = (await c.fetchClearance(api)).items;
    await c.closeClearance(api, tasks.find((t: any) => t.isClearance), 'done');
    assert.equal((await c.fetchExit(api)).checklist.closed, 2);
  },

  async own_grievance_is_listed_without_its_words_and_never_reaches_the_store_or_another_phone(w) {
    const { s, api, c, as } = await exitWorld(w);
    const [kind] = await c.fetchCaseKinds(api);
    assert.equal(kind.lineManagerSees, true);
    const [own] = await c.fetchOwnEmployments(api);
    assert.ok((await c.fetchProfileSummary(api, own.id)).job.manager.employmentId);
    const number = await c.raiseCase(api, { typeId: kind.id, employmentId: own.id, respondentId: s.otherEmployment, text: SECRET });
    const [raised] = await c.fetchRaisedCases(api);
    assert.deepEqual([raised.caseNo, raised.status, raised.stage.en], [number, 'open', 'Intake']);
    assert.doesNotMatch(JSON.stringify(raised), /CONTRACT-SECRET/);
    // the person who raised it is a party: the case itself does not exist for them
    for (const path of ['', '/notes', '/members', '/stage-log']) await assert.rejects(() => api.json('GET', `/api/hrm/cases/${raised.id}${path}`), (e: any) => e.status === 404, path);

    // a full synchronisation of the phone's store: nothing the server offers for keeping is a case, an exit form or an asset, and the words are nowhere in it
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
    assert.equal((await new c.SyncCoordinator(api, store, outbox, w.clock).sync(true)).result, 'done');
    const entities = JSON.stringify((await api.json('GET', '/api/sync/entities')).body);
    assert.doesNotMatch(entities, /case|form_response|separation|asset|helpdesk/);
    const tables = db.prepare("select name from sqlite_master where type = 'table' and name not like 'sqlite_%'").all() as { name: string }[];
    const kept = tables.map((t) => JSON.stringify(db.prepare(`select * from "${t.name}"`).all())).join('\n');
    assert.ok(tables.length > 0);
    for (const word of ['CONTRACT-SECRET', number, raised.id]) assert.ok(!kept.includes(word), word);
    assert.deepEqual(await outbox.list(), []);

    // the person it is about learns nothing on their phone
    as(s.otherToken, s.otherSession);
    const other = w.newApi();
    assert.deepEqual(await c.fetchRaisedCases(other), []);
    await assert.rejects(() => other.json('GET', `/api/hrm/cases/${raised.id}`), (e: any) => e.status === 404);
    for (const path of ['/api/ntf/centre/items', '/api/hrm/me/exit', '/api/hrm/helpdesk/my-tickets']) {
      const answer = await other.json('GET', path).catch((e: any) => ({ body: { refused: e.status } }));
      assert.notEqual((answer.body as any).refused, 404, path); // a wrong address would prove nothing; the notification centre may be closed to a role (403)
      assert.ok(!JSON.stringify(answer.body).includes(number), path);
    }
  },

  async own_asset_is_confirmed_and_asked_back_once(w) {
    const { s, api, c } = await exitWorld(w);
    const mine = async () => (await c.fetchMyAssets(api)).find((a: any) => a.id === s.assetId);
    const asset = await mine();
    assert.deepEqual([asset.status, asset.type.en, asset.acknowledgedAt, asset.returnRequestedAt], ['issued', 'Laptop', null, null]);
    await c.acknowledgeAsset(api, asset.id);
    await assert.rejects(() => c.acknowledgeAsset(api, asset.id), (e: any) => e.code === 'errors.hrm.asset.already_acknowledged');
    await c.requestAssetReturn(api, asset.id, 'New one came');
    await assert.rejects(() => c.requestAssetReturn(api, asset.id, ''), (e: any) => e.code === 'errors.hrm.asset.return_already_asked');
    const after = await mine();
    assert.ok(after.acknowledgedAt && after.returnRequestedAt);
    assert.equal(after.status, 'issued');
  },
};
