// The workspace scenarios of the contract tests (slice S1.69d item 23; FR-HRM-MUX-02, WSP-06, -07, -27, -28, -32, -33), run by tests/Erp.IntegrationTests/Mobile/WorkspaceContractTests.cs against a real host of a customer
// with an HR administrator on a device-bound phone session and six employees. They use the app's real client layer (workspace.ts): the workspace switches, the executive dashboard with its
// floor, what the phone may keep of it, the definitions, the team's day, the inbox, the HR queues and the refusals of a bulk approval as the server words them. The app never decides.
import assert from 'node:assert/strict';
import type { World } from './harness.ts';

interface Setup {
  hrToken: string;
  hrSession: string;
  people: number;
}

async function workspaceWorld(w: World) {
  const s = (await w.ask('workspace_setup')) as Setup;
  w.tokens.current = { accessToken: s.hrToken, refreshToken: 'contract-no-refresh', sessionId: s.hrSession };
  return { s, api: w.newApi(), c: w.client as any };
}

const memory = () => {
  const data = new Map<string, string>();
  return { data, get: async (k: string) => data.get(k) ?? null, set: async (k: string, v: string) => { data.set(k, v); }, remove: async (k: string) => { data.delete(k); } };
};

export const workspaceScenarios: Record<string, (w: World) => Promise<void>> = {
  // MUX-02, SSP-10: every workspace is available for phones until the company switches it off.
  async workspace_flags_and_the_reads_of_the_three_workspaces(w) {
    const { api, c } = await workspaceWorld(w);
    assert.deepEqual(await c.fetchWorkspaceFlags(api), { manager: true, hr: true, executive: true });
    const day = await c.fetchTeamToday(api, { page: 1 });
    assert.equal(typeof day.headcount, 'number');
    assert.ok(Array.isArray(day.items));
    const inbox = await c.fetchInboxSummary(api);
    assert.equal(inbox.total, 0);
    assert.equal(inbox.bulkEnabled, false);
    assert.deepEqual(await c.fetchInbox(api, {}), []);
    assert.deepEqual(await c.fetchDelegations(api), []);
    const queue = await c.fetchHrWorkspace(api, { page: 1 });
    assert.ok(Array.isArray(queue.items) && Array.isArray(queue.sources));
    const workforce = await c.fetchWorkforce(api);
    assert.ok(workforce.headcount === null || workforce.headcount >= 6, JSON.stringify(workforce));
  },

  // WSP-27, -28, -32, -33: the dashboard is the server's, a figure is a count over the people the role covers, what the phone may keep holds only cacheable tiles and no link to people, and what
  // it keeps reads back the same.
  async executive_dashboard_is_the_servers_and_only_its_cacheable_tiles_are_kept(w) {
    const { s, api, c } = await workspaceWorld(w);
    const text = await c.fetchExecDashboardText(api);
    const dashboard = c.readExecDashboard(JSON.parse(text));
    assert.equal(dashboard.floor, 5);
    assert.equal(dashboard.cacheHours, 72);
    const headcount = dashboard.tiles.find((t: any) => t.code === 'headcount');
    assert.ok(headcount, 'the headcount tile is offered');
    assert.equal(headcount.suppressed, false);
    assert.ok(headcount.people >= s.people, `the headcount covers the company: ${headcount.people}`);
    // What the phone keeps: cacheable tiles only, nothing that links to the people, no pay, no map.
    const kept = JSON.parse(c.cacheableDashboardText(text));
    assert.ok(kept.tiles.length > 0 && kept.tiles.every((t: any) => t.cacheable === true));
    assert.ok(kept.tiles.every((t: any) => !('individual' in t)));
    assert.ok(!kept.tiles.some((t: any) => t.code === 'compensation'));
    assert.equal(kept.map.offered, false);
    const kv = memory();
    const cache = new c.ExecutiveCache(kv);
    assert.equal(await cache.save(text, dashboard.cacheHours, w.clock), 'kept');
    const back = await cache.read(w.clock);
    assert.deepEqual(back.dashboard.tiles.map((t: any) => t.code), kept.tiles.map((t: any) => t.code));
    assert.equal(await cache.save(text, 0, w.clock), 'not_kept');
    assert.equal(kv.data.size, 0);
    // The definitions are the registry's own entries.
    const definitions = await c.fetchExecDefinitions(api);
    assert.ok(definitions.some((d: any) => d.code === 'headcount'));
  },

  // WSP-06, -07, FR-XM-32: the server's refusals of a bulk approval are codes the app has plain words for (never the raw code).
  async bulk_refusals_are_the_servers_and_have_plain_words(w) {
    const { api, c } = await workspaceWorld(w);
    await assert.rejects(() => c.bulkCheck(api, []), (e: any) => {
      assert.match(e.code, /^errors\.workflow\./);
      assert.notEqual(c.workspaceReasonCode(e.code), 'generic', e.code);
      return true;
    });
    await assert.rejects(() => c.bulkApprove(api, ['019c0000-0000-7000-8000-000000000001'], '', 2), (e: any) => {
      assert.match(e.code, /^errors\.workflow\.(bulk_count_mismatch|bulk_disabled)$/);
      assert.notEqual(c.workspaceReasonCode(e.code), 'generic', e.code);
      return true;
    });
    // A task that is not the caller's is not found, never read.
    await assert.rejects(() => c.fetchInboxTaskDetail(api, '019c0000-0000-7000-8000-000000000002'), (e: any) => e.status === 404 || e.status === 403);
  },
};
