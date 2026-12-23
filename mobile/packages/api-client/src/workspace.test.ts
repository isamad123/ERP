// Client tests of slice S1.69d (FR-HRM-MUX-02, WSP-01 to -11, -27 to -33): the readers keep only what the server says, a contact link is only a plain number or address, and the kept dashboard
// holds only the cacheable tiles, never pay or a link to people, for the company's hours with its time, and is removed when the clock was set back or the hours pass.
import { ExecutiveCache, cacheableDashboardText, contactLinks, pickName, readExecDashboard, readTeamDay, workspaceReasonCode } from './index.ts';
import type { KeyValueStore } from './index.ts';

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k) => data.get(k) ?? null, set: async (k, v) => { data.set(k, v); }, remove: async (k) => { data.delete(k); } };
}
const at = (iso: string) => ({ now: () => new Date(iso) });

const DASHBOARD = {
  generatedAt: '2026-12-18T08:00:00Z', today: '2026-12-18', from: '2026-09-18', to: '2026-12-18', floor: 5, mobile: { cacheHours: 72 },
  tiles: [
    { code: 'headcount', unit: 'people', asOf: '2026-12-18', cacheable: true, available: true, people: 13, suppressed: false, values: { people: '13' }, individual: { report: 'hr.employee_master', query: {} }, definition: { fieldClass: null } },
    { code: 'department_headcount', unit: 'people', asOf: '2026-12-18', cacheable: true, available: true, people: 13, suppressed: false, breakdown: { level: 'department', groups: [{ key: 'a', name: { en: 'Operations' }, people: 6, suppressed: false }, { key: 'b', name: null, people: null, suppressed: true }], rest: { people: null, suppressed: true } } },
    { code: 'compensation', unit: 'PKR', asOf: '2026-12-18', cacheable: false, available: true, values: { gross: '1000000.0000' }, definition: { fieldClass: 'salary' } },
    { code: 'task_completion', unit: 'tasks', asOf: '2026-12-18', cacheable: false, available: true, people: 4 },
  ],
  map: { offered: true, companies: ['c1'] },
};

describe('the team and the readers (WSP-01, -02, -10)', () => {
  it('a day item keeps the server status and a contact only where the server gave one; an unknown status is "no policy", never a made-up one', () => {
    const day = readTeamDay({ asOf: '2026-12-18', totals: { headcount: 3, present: 2 }, page: 1, pageSize: 25, total: 3, items: [
      { employmentId: 'e1', employeeNo: 'E1', name: 'Amna', status: 'late', contact: { phone: '+92 300 1234567', email: 'a@x.pk' } },
      { employmentId: 'e2', employeeNo: 'E2', name: null, status: 'surprise' },
    ] });
    expect(day.headcount).toBe(3);
    expect(day.items[0]).toMatchObject({ status: 'late', phone: '+92 300 1234567', email: 'a@x.pk' });
    expect(day.items[1]).toMatchObject({ status: 'no_policy', phone: null, email: null });
  });

  it('WSP-10: a call or a message is a tel: or mailto: link of the phone, and only for a plain number or address', () => {
    expect(contactLinks({ phone: '+92 (300) 123-4567', email: 'a@x.pk' })).toEqual({ tel: 'tel:+923001234567', mailto: 'mailto:a@x.pk' });
    expect(contactLinks({ phone: 'javascript:alert(1)', email: 'a b@x.pk' })).toEqual({ tel: null, mailto: null });
    expect(contactLinks({ phone: null, email: null })).toEqual({ tel: null, mailto: null });
  });

  it('a name is chosen in the person language, else English', () => {
    expect(pickName({ en: 'Leave', ur: 'چھٹی' }, 'ur')).toBe('چھٹی');
    expect(pickName({ en: 'Leave' }, 'ur')).toBe('Leave');
    expect(pickName(null, 'en')).toBe('');
  });

  it('a refusal becomes a plain-language code; an unknown code is generic, never raw', () => {
    expect(workspaceReasonCode('errors.workflow.own_request')).toBe('own_request');
    expect(workspaceReasonCode('errors.workflow.bulk_count_mismatch')).toBe('bulk_count');
    expect(workspaceReasonCode('errors.something.new')).toBe('generic');
    expect(workspaceReasonCode(null)).toBe('generic');
  });
});

describe('the last executive dashboard kept for offline use (WSP-32)', () => {
  it('keeps only the cacheable tiles, never pay or the link to the people, and never the map', () => {
    const kept = JSON.parse(cacheableDashboardText(JSON.stringify(DASHBOARD)) as string) as { tiles: Record<string, unknown>[]; map: { offered: boolean } };
    expect(kept.tiles.map((t) => t.code)).toEqual(['headcount', 'department_headcount']);
    expect(kept.tiles.every((t) => !('individual' in t))).toBe(true);
    expect(kept.map.offered).toBe(false);
    expect(JSON.stringify(kept)).not.toContain('1000000');
  });

  it('is kept for the hours the company allows, shown with its own time, and read back as the same figures', async () => {
    const kv = memory();
    const cache = new ExecutiveCache(kv);
    expect(await cache.save(JSON.stringify(DASHBOARD), 72, at('2026-12-18T08:05:00Z'))).toBe('kept');
    const read = await cache.read(at('2026-12-19T08:05:00Z'));
    expect(read?.dashboard.generatedAt).toBe('2026-12-18T08:00:00Z');
    expect(read?.dashboard.tiles.map((t) => t.code)).toEqual(['headcount', 'department_headcount']);
    expect(read?.dashboard.tiles[1]?.groups[1]).toMatchObject({ people: null, suppressed: true }); // a hidden group stays hidden, never zero
    expect(read?.dashboard.map.offered).toBe(false);
  });

  it('0 hours keeps nothing and removes what an earlier setting kept; the hours passing remove it too', async () => {
    const kv = memory();
    const cache = new ExecutiveCache(kv);
    await cache.save(JSON.stringify(DASHBOARD), 72, at('2026-12-18T08:05:00Z'));
    expect(await cache.save(JSON.stringify(DASHBOARD), 0, at('2026-12-18T08:06:00Z'))).toBe('not_kept');
    expect(kv.data.size).toBe(0);
    await cache.save(JSON.stringify(DASHBOARD), 1, at('2026-12-18T08:05:00Z'));
    expect(await cache.read(at('2026-12-18T09:06:00Z'))).toBeNull();
    expect(kv.data.size).toBe(0);
  });

  it('a copy saved "later" than now (the clock was set back) and a damaged copy are not trusted and are removed', async () => {
    const kv = memory();
    const cache = new ExecutiveCache(kv);
    await cache.save(JSON.stringify(DASHBOARD), 72, at('2026-12-18T08:05:00Z'));
    expect(await cache.read(at('2026-12-17T08:05:00Z'))).toBeNull();
    kv.data.set(ExecutiveCache.key, '{not json');
    expect(await cache.read(at('2026-12-18T08:06:00Z'))).toBeNull();
    expect(kv.data.size).toBe(0);
  });

  it('the dashboard reader bounds the hours the server names and ignores a tile without a code', () => {
    expect(readExecDashboard({ ...DASHBOARD, mobile: { cacheHours: 9999 } }).cacheHours).toBe(168);
    expect(readExecDashboard({ ...DASHBOARD, mobile: {} }).cacheHours).toBe(0);
    expect(readExecDashboard(DASHBOARD).tiles.find((t) => t.code === 'compensation')?.isPay).toBe(true);
  });
});
