import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { isAsk, Referrer, resolve, unexplained } from '../replay/fixture.ts';
import type { Call, Fixture } from '../replay/fixture.ts';
import { breaks, merge, shapeOf } from '../replay/shape.ts';

const repo = join(__dirname, '..', '..', '..');
const frozen = join(repo, 'tests', 'Contracts', 'mobile');

describe('the frozen form of an answer (S1.76a, FR-HRM-ROA-02, API-01)', () => {
  const answer = { id: '019c0000-0000-7000-8000-000000000001', status: 'submitted', at: '2026-12-23T08:00:00Z', day: '2026-12-23', days: 2, open: true, note: null, lines: [{ code: 'a', extra: 1 }, { code: 'b' }] };

  it('names each field\'s kind, fixes the words the app decides by, and none inside a list', () => {
    expect(shapeOf(answer)).toEqual({ id: 'uuid', status: '=submitted', at: 'instant', day: 'date', days: 'number', open: 'boolean', note: 'any', lines: [{ code: 'text', 'extra?': 'number' }] });
    expect(shapeOf({ items: [{ status: 'late' }] })).toEqual({ items: [{ status: 'text' }] });
    expect(shapeOf({ status: 409, title: 'errors.sync.conflict' })).toEqual({ status: 'number', title: '=errors.sync.conflict' });
  });

  it('two recordings freeze only what they have in common', () => {
    expect(merge(shapeOf({ status: 'late', a: 1, list: [] }), shapeOf({ status: 'present', b: 'x', list: [1] }))).toEqual({ status: 'text', 'a?': 'number', 'b?': 'text', list: ['any'] });
    expect(merge(shapeOf({ x: null }), shapeOf({ x: 3 }))).toEqual({ x: 'any' });
  });

  it.each([
    ['a field gone', { ...answer, days: undefined }, '$.days'],
    ['another kind', { ...answer, days: '2' }, '$.days: number before, now text'],
    ['another word', { ...answer, status: 'sent' }, '$.status: "submitted" before, now "sent"'],
    ['a value now empty', { ...answer, at: null }, '$.at: instant before, now null'],
    ['a list now empty', { ...answer, lines: [] }, '$.lines: held items before, now empty'],
    ['a field of an item gone', { ...answer, lines: [{ code: 'a' }, {}] }, '$.lines[1].code: gone'],
    ['a list instead of an object', [], '$: an object before, now a list'],
  ])('%s breaks it, and the place is named', (_what, now, place) => {
    const found = breaks(shapeOf(answer), JSON.parse(JSON.stringify(now)));
    expect(found).toHaveLength(1);
    expect(found[0]).toContain(place);
  });

  it('a new field, a value where there was none, and an optional field that is missing do not', () => {
    expect(breaks(shapeOf(answer), { ...answer, more: 'x', note: 'words', lines: [{ code: 'c' }] })).toEqual([]);
  });
});

describe('the frozen calls (S1.76a, FR-HRM-ROA-02)', () => {
  it('a value that came from a step is told as a reference and found again in another run', () => {
    const now = Date.parse('2026-12-23T08:00:00Z');
    const r = new Referrer();
    r.source('s0', { token: 'token-of-the-person', today: '2026-12-23', serverNow: '2026-12-23T08:00:10Z', task: 'b3f1c1f0-1111-4222-8333-444455556666' }, true);
    r.source('s1', { rowVersion: 7, dueDate: '2026-12-25' });
    const sent = { path: '/api/tasks/b3f1c1f0-1111-4222-8333-444455556666?month=2026-12', from: '2026-12-25', at: '2026-12-23T07:59:10.000Z', long: '2026-12-22T08:00:00.000Z', rowVersion: 7, key: r.key('k-1'), again: r.key('k-1'), title: 'note 0a1b2c3d-1111-4222-8333-444455556666' };
    const told = r.value(sent, now) as Record<string, unknown>;
    expect(told).toEqual({
      path: '/api/tasks/{{s0.task}}?month={{s0.today|7}}', from: '{{s0.today+2d}}', at: '{{s0.serverNow-60000}}', long: '{{now-86400000}}', rowVersion: '{{#s1.rowVersion}}', key: '{{key.1}}', again: '{{key.1}}', title: 'note {{key.2}}',
    });
    let n = 0;
    const other = { s0: { token: 't', today: '2027-01-30', serverNow: '2027-01-30T09:00:00Z', task: 'T2' }, s1: { rowVersion: 9 } };
    expect(resolve(told, other, Date.parse('2027-01-30T09:00:00Z'), () => `new-${(n += 1)}`)).toEqual({
      path: '/api/tasks/T2?month=2027-01', from: '2027-02-01', at: '2027-01-30T08:59:00.000Z', long: '2027-01-29T09:00:00.000Z', rowVersion: 9, key: 'new-1', again: 'new-1', title: 'note new-2',
    });
    expect(() => resolve('{{s4.id}}', other, now, () => '')).toThrow('s4.id');
  });

  it('a call that holds a value of the day is not frozen', () => {
    const call = (path: string): Fixture => ({ scenario: 'x', apiVersion: '1', steps: [{ method: 'GET', path, headers: {}, answer: { status: 200, headers: {} } }] });
    expect(unexplained(call('/api/x?from=2026-12-23'))).toHaveLength(1);
    expect(unexplained(call('/api/x/0a1b2c3d-1111-4222-8333-444455556666'))).toHaveLength(1);
    expect(unexplained(call('/api/x/019c0000-0000-7000-8000-000000000001?from={{s0.today}}'))).toEqual([]);
  });

  const releases = readdirSync(frozen, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name);

  it.each(releases)('release %s: every file is a whole fixture of its scenario, on the API version it names, with nothing of one day or one customer in it', (release) => {
    for (const file of readdirSync(join(frozen, release)).filter((f) => f.endsWith('.json') && f !== 'not-frozen.json')) {
      const fixture = JSON.parse(readFileSync(join(frozen, release, file), 'utf8')) as Fixture;
      expect(`${fixture.scenario}.json`).toBe(file);
      expect(unexplained(fixture)).toEqual([]);
      const calls = fixture.steps.filter((s): s is Call => !isAsk(s));
      expect(calls.length).toBeGreaterThan(0);
      for (const c of calls) expect(c.headers['api-version']).toBe(fixture.apiVersion);
    }
  });

  it('every address the app calls is in the newest frozen release, or is listed with the reason why not', () => {
    const release = releases.sort((a, b) => a.localeCompare(b, 'en', { numeric: true })).at(-1) as string;
    // An address without its query: values are `*`; what is glued to a word (`directory${q}`), or was cut inside a nested text, is the query.
    const shape = (path: string) => (path.split('?')[0] as string).replace(/\{\{[^}]*\}\}|\$\{[^}]*\}|[0-9a-f]{8}-[0-9a-f-]{27}/g, '*').replace(/\/\d+(?=\/|$)/g, '/*')
      .replace(/\$\{.*$/, '').replace(/\)\}$/, '').replace(/([a-z])\*$/, '$1').replace(/\/$/, '');
    const recorded = new Set<string>();
    for (const file of readdirSync(join(frozen, release)).filter((f) => f.endsWith('.json') && f !== 'not-frozen.json')) {
      for (const s of (JSON.parse(readFileSync(join(frozen, release, file), 'utf8')) as Fixture).steps) if (!isAsk(s)) recorded.add(shape(s.path));
    }
    const source = join(repo, 'mobile', 'packages', 'api-client', 'src');
    const called = new Set<string>();
    for (const file of readdirSync(source).filter((f) => f.endsWith('.ts') && !f.endsWith('.test.ts'))) {
      const code = readFileSync(join(source, file), 'utf8').replace(/^\s*(\/\/|\*|\/\*).*$/gm, '');
      const roots = new Map([...code.matchAll(/const (\w+) = '(\/api\/[^']+)'/g)].map((m) => [m[1] as string, m[2] as string]));
      for (const [, quoted, template] of code.matchAll(/'(\/api\/[^']+)'|`((?:\/api\/|\$\{\w+\}\/)[^`]+)`/g)) {
        let path = quoted ?? (template as string);
        for (const [name, value] of roots) path = path.replaceAll(`\${${name}}`, value);
        if (path.startsWith('/api/') && ![...roots.values()].includes(path)) called.add(shape(path));
      }
    }
    const matches = (path: string) => [...recorded].some((r) => new RegExp(`^${path.split('*').map((p) => p.replace(/[.\\+?()[\]{}|^$]/g, '\\$&')).join('[^/]*')}$`).test(r));
    const listed = JSON.parse(readFileSync(join(frozen, release, 'not-frozen.json'), 'utf8')) as Record<string, string>;
    const missing = [...called].filter((p) => !matches(p)).sort();
    expect(missing).toEqual(Object.keys(listed).filter((k) => k !== '_comment').sort());
    expect(Object.values(listed).every((why) => why.trim().length > 10)).toBe(true);
  });
});
