// Can every shipped role do what the pages it opens ask of the server? (part G1 of Release 1, CR-231, R-3254, R-3267)
// The reader of `endpoint-pages.mjs` follows each page of the menu to its requests; the server's list says which right each request needs (`EndpointPagesTests`, ERP_ENDPOINTS_OUT)
// and which rights each shipped role holds (ERP_ROLES_OUT). A page a role may open and that asks for something the role may not have is a finding: it needs the right, a page that does
// not ask, an answer that carries what it needs, or a line with a reason in `build/role-pages-reviewed.txt`. How to use it: `docs/runbooks/endpoint-pages.md`.
//   node build/endpoint-pages.mjs --endpoints <file> --roles <file>     both checks with one reading of the source (about half a minute)
//   node build/role-pages.mjs --self-test                              the check on a small made-up application
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { match, readCalls, readEndpoints, viaFetch } from './endpoint-pages.mjs';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const ts = createRequire(join(REPO, 'web/package.json'))('typescript');
const LIST = join(REPO, 'build/role-pages-reviewed.txt');
const MODULES = [
  { file: 'web/apps/web/src/modules/kernel.ts', name: 'kernelComponents', menu: 'src/Platform/Erp.Kernel.Infrastructure/Access/menu.json' },
  { file: 'web/apps/web/src/modules/hrm.ts', name: 'hrmComponents', menu: 'src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/menu.json' },
];

/** The pages: what each module's list of components names, the tiles of the home page with their own right, and the frame around every page (its bell, its menu of the person). */
export const pageRoots = (modules, frame = []) => ({ source, strip }) => {
  const out = [];
  for (const m of modules) {
    const visit = (n) => {
      if (ts.isVariableDeclaration(n) && n.name.getText() === m.name) for (const p of strip(n.initializer).properties) if (p.name) out.push({ id: p.name.text, node: ts.isShorthandPropertyAssignment(p) ? p.name : p.initializer });
      if (ts.isCallExpression(n) && n.expression.getText() === 'registerHomeWidget' && ts.isObjectLiteralExpression(n.arguments[0])) {
        const text = (key) => { const p = n.arguments[0].properties.find((x) => x.name?.getText() === key); return p && ts.isStringLiteral(p.initializer) ? p.initializer.text : null; };
        out.push({ id: `tile:${text('id')}`, permission: text('permission'), node: n });
      }
      ts.forEachChild(n, visit);
    };
    visit(source(m.file));
  }
  for (const [id, file, name] of frame) {
    const node = source(file).statements.find((s) => ts.isFunctionDeclaration(s) && s.name?.text === name);
    if (!node) throw new Error(`${file} has no function ${name}`);
    out.push({ id, permission: null, node });
  }
  return out;
};

export const readRoles = (content) => {
  const roles = new Map();
  for (const line of content.split('\n').filter(Boolean)) { const [role, permission] = line.split(' '); (roles.get(role) ?? roles.set(role, new Set()).get(role)).add(permission); }
  return roles;
};

/** Reviewed lines: `[code] why` opens a group; each line is `page right role role ...`. */
export function readReviewed(content) {
  const groups = [];
  for (const [n, raw] of content.split('\n').entries()) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const head = /^\[([a-z0-9-]+)\]\s*(.*)$/i.exec(line);
    if (head) { groups.push({ code: head[1], why: head[2], entries: [] }); continue; }
    const [page, permission, ...roles] = line.split(/\s+/);
    if (!groups.length || !roles.length) throw new Error(`role-pages-reviewed.txt, line ${n + 1}: expected "page right role ..." under a [group]`);
    groups.at(-1).entries.push({ page, permission, roles });
  }
  return groups;
}

/**
 * What each role lacks on the pages it opens. A reading always counts, also behind a question for the right (`can('x.read')`): a list that is empty and a bell that is missing were just such
 * questions. A change counts only when the page never names the right it needs: a button that shows itself to holders only is what it should be.
 */
export function lacking({ pages, menu, endpoints, roles }) {
  const found = new Map();
  for (const page of pages) {
    const screen = menu.get(page.id);
    const opens = screen ? [screen.permission, ...(screen.orPermissions ?? [])].filter(Boolean) : page.permission ? [page.permission] : [];
    if (!screen && page.permission === undefined) continue; // a component without a menu entry: `menu-manifest.test.ts` says so
    const openers = [...roles.keys()].filter((r) => opens.length === 0 || opens.some((p) => roles.get(r).has(p)));
    for (const call of page.calls) {
      if (!call.path.startsWith('/api/')) continue;
      const hit = match(call, endpoints);
      if (!hit.length || hit.some((e) => !e.permission)) continue;
      const rights = [...new Set(hit.map((e) => e.permission))].sort();
      if (hit.every((e) => e.method !== 'GET') && rights.some((p) => page.marks.has(p))) continue;
      const without = openers.filter((r) => !rights.some((p) => roles.get(r).has(p)));
      if (!without.length) continue;
      const key = `${page.id} ${rights.join('|')}`;
      const entry = found.get(key) ?? found.set(key, { page: page.id, permission: rights.join('|'), roles: new Set(), at: `${call.method} ${call.path} (${call.at})`, asks: rights.some((p) => page.marks.has(p)) }).get(key);
      for (const r of without) entry.roles.add(r);
    }
  }
  return [...found.values()].map((f) => ({ ...f, roles: [...f.roles] }));
}

export function compareRoles({ findings, groups }) {
  const failures = [];
  const open = new Map(findings.flatMap((f) => f.roles.map((r) => [`${f.page} ${f.permission} ${r}`, f])));
  const listed = new Set();
  for (const g of groups) {
    if (!g.why) failures.push(`role-pages-reviewed.txt: the group [${g.code}] gives no reason.`);
    for (const e of g.entries) for (const r of e.roles) {
      const key = `${e.page} ${e.permission} ${r}`;
      if (listed.has(key)) failures.push(`role-pages-reviewed.txt: "${key}" stands twice.`);
      listed.add(key);
      if (!open.has(key)) failures.push(`role-pages-reviewed.txt: the page "${e.page}" no longer lacks ${e.permission} for the role ${r} ([${g.code}]): take the role off the line.`);
    }
  }
  for (const f of findings) {
    const roles = f.roles.filter((r) => !listed.has(`${f.page} ${f.permission} ${r}`));
    if (roles.length) failures.push(`page "${f.page}": the role${roles.length > 1 ? 's' : ''} ${roles.join(', ')} open${roles.length > 1 ? '' : 's'} it but may not ${f.at}, which needs ${f.permission}.`);
  }
  return failures;
}

const menuOf = (files) => new Map(files.flatMap((f) => JSON.parse(readFileSync(f, 'utf8')).screens).map((s) => [s.id, s]));

/** What `endpoint-pages.mjs` hands to the reader of the source, and what it does with the answer. */
export const roleOptions = (roles) => ({ roots: pageRoots(MODULES, [['frame', 'web/apps/web/src/shell/Shell.tsx', 'ShellLayout']]), marks: new Set([...roles.values()].flatMap((s) => [...s])), apart: MODULES.map((m) => m.file) });
export const checkRoles = ({ pages, endpoints, roles, list = readFileSync(LIST, 'utf8') }) => {
  const findings = lacking({ pages, menu: menuOf(MODULES.map((m) => join(REPO, m.menu))), endpoints, roles });
  return { findings, failures: compareRoles({ findings, groups: readReviewed(list) }) };
};

function selfTest() {
  const root = mkdtempSync(join(tmpdir(), 'role-pages-'));
  const write = (name, content) => { mkdirSync(dirname(join(root, name)), { recursive: true }); writeFileSync(join(root, name), content); };
  try {
    write('tsconfig.json', '{"compilerOptions":{"strict":true,"module":"esnext","moduleResolution":"bundler","jsx":"preserve","lib":["es2022","dom"],"types":[]}}');
    write('jsx.d.ts', 'declare namespace JSX { interface IntrinsicElements { [name: string]: unknown } type Element = unknown }');
    write('parts.tsx', `
      export const can = (right: string) => right.length > 0;
      interface Column { cell: () => unknown }
      export function Table({ columns }: { columns: Column[] }) { return <p>{columns.map((c) => c.cell())}</p>; }
      export function Bell() { void fetch('/api/notices'); return null; }
      export function Frame() { return can('notices.read') ? <Bell /> : null; }`);
    write('things.tsx', `
      import { can, Table } from './parts';
      export default function Things() {
        void fetch('/api/things'); if (can('grades.read')) void fetch('/api/grades');
        const save = () => fetch('/api/things', { method: 'POST' }); const drop = () => fetch('/api/things/1', { method: 'DELETE' });
        return <div>{can('things.create') && <button onClick={() => { void save(); }}>save</button>}<button onClick={() => { void drop(); }}>drop</button><Table columns={[{ cell: () => 'x' }]} /></div>;
      }`);
    write('others.tsx', `
      import { Table } from './parts';
      function Detail() { void fetch('/api/secrets'); return null; }
      export default function Others() { return <Table columns={[{ cell: () => <Detail /> }]} />; }`);
    write('tile.tsx', "export default function Tile() { void fetch('/api/grades'); return null; }");
    write('pages.ts', `
      const lazy = <T,>(load: () => Promise<{ default: T }>) => load;
      const registerHomeWidget = (w: { id: string; permission?: string; component: unknown }) => w;
      const Things = lazy(() => import('./things'));
      registerHomeWidget({ id: 'grades', permission: 'things.read', component: lazy(() => import('./tile')) });
      export const pages = { things: Things, others: lazy(() => import('./others')) };`);
    write('main.ts', "import { pages } from './pages'; import { Frame } from './parts'; void pages; void Frame;");
    const app = { root, tsconfig: join(root, 'tsconfig.json'), files: ['jsx.d.ts', 'main.ts'].map((f) => join(root, f)), entries: [join(root, 'main.ts')], seeds: [{ name: 'fetch', read: viaFetch }] };
    const roles = readRoles('clerk things.read\nclerk secrets.read\nboss things.read\nboss grades.read\nboss things.delete\nboss notices.read\nboss secrets.read\nguest notices.read');
    const { pages } = readCalls(app, { roots: pageRoots([{ file: 'pages.ts', name: 'pages' }], [['frame', 'parts.tsx', 'Frame']]), marks: new Set([...roles.values()].flatMap((s) => [...s]).concat('things.create')), apart: ['pages.ts'] });
    const endpoints = readEndpoints(['GET /api/things permission=things.read', 'POST /api/things permission=things.create', 'DELETE /api/things/{id} permission=things.delete', 'GET /api/grades permission=grades.read', 'GET /api/secrets permission=secrets.read', 'GET /api/notices permission=notices.read'].join('\n'));
    const menu = new Map([['things', { permission: 'things.read' }], ['others', { permission: 'closed', orPermissions: ['secrets.read'] }]]);
    const findings = lacking({ pages, menu, endpoints, roles });
    const expect = (what, given, wanted) => { if (JSON.stringify(given) !== JSON.stringify(wanted)) throw new Error(`self-test: ${what}\n  given:  ${JSON.stringify(given)}\n  wanted: ${JSON.stringify(wanted)}`); };
    expect('a reading behind a question counts, a change behind one does not, a page is not blamed for the table cells of another, a tile and the frame are pages too',
      findings.map((f) => `${f.page} ${f.permission} ${f.roles.join(' ')}`).sort(), ['frame notices.read clerk', 'things grades.read clerk', 'things things.delete clerk', 'tile:grades grades.read clerk']);
    const good = '[a] why\nthings grades.read clerk\nthings things.delete clerk\ntile:grades grades.read clerk\nframe notices.read clerk\n';
    const check = (list) => compareRoles({ findings, groups: readReviewed(list) });
    expect('everything reviewed', check(good), []);
    const one = (what, list, words) => { const f = check(list); if (f.length !== 1 || !words.every((w) => f[0].includes(w))) throw new Error(`self-test: ${what}: expected one finding with ${JSON.stringify(words)}, got ${JSON.stringify(f)}`); };
    one('a right a role lacks', good.replace('things grades.read clerk\n', ''), ['page "things"', 'clerk', 'grades.read']);
    one('a line for a role that has it now', good.replace('things grades.read clerk\n', 'things grades.read clerk boss\n'), ['no longer lacks', 'boss']);
    one('a line that stands twice', `${good}frame notices.read clerk\n`, ['stands twice']);
    one('a group without a reason', good.replace('[a] why', '[a]'), ['gives no reason']);
  } finally { rmSync(root, { recursive: true, force: true }); }
  console.log('role-pages self-test: passed');
}
if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) selfTest();
