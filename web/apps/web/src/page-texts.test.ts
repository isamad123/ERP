// Every page finds the texts it asks for (slice G33, R-3474; FR-HRM-PRF-03, FR-HRM-PRF-04): the texts of a page are lazy catalogues, registered by the files the page imports. A shared part that asks for
// a text of another area's catalogue without importing it works only for somebody who opened that area before, and stops the whole page for everybody else. The other tests do not see it: they run several
// pages in one process. So this one reads the sources: it follows the imports of every file
// that is loaded on demand and compares the texts asked for with the catalogues loaded on every way to it.
// @vitest-environment node
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import ts from 'typescript';
import { describe, expect, it } from 'vitest';

const SRC = dirname(fileURLToPath(import.meta.url));
const WEB = resolve(SRC, '../../..');
const MESSAGES = join(WEB, 'packages/i18n/messages');

/** What one declaration of a file asks for: texts, beginnings of texts (`prefix.${word}`) and the names it uses. */
interface Part { words: Set<string>; beginnings: Set<string>; uses: Set<string> }
interface Source {
  imports: string[]; lazy: string[]; catalogues: string[];
  /** The declarations by name; `` holds what runs when the file is loaded. */
  parts: Map<string, Part>;
  /** A name of this file that comes from another one: which file and which name there (`*` for all of it). */
  from: Map<string, { file: string; name: string }>;
  /** Files whose names this one passes on whole. */
  passesOn: string[];
}

const textsOf = (name: string): string[] => Object.keys(JSON.parse(readFileSync(join(MESSAGES, `${name}.en.json`), 'utf8')) as Record<string, string>);
const catalogues = new Map(readdirSync(MESSAGES).filter((f) => f.endsWith('.en.json')).map((f) => [f.slice(0, -8), textsOf(f.slice(0, -8))] as const));
const core = Object.keys(JSON.parse(readFileSync(join(MESSAGES, 'en.json'), 'utf8')) as Record<string, string>);
const everyText = new Set([...core, ...[...catalogues.values()].flat()]);

const PACKAGES: Record<string, string> = {
  '@erp/ui': 'packages/ui/src/index.ts', '@erp/ui/map': 'packages/ui/src/components/MapView.tsx', '@erp/engine': 'packages/engine/src/index.ts', '@erp/i18n': 'packages/i18n/src/index.tsx',
};

function resolved(from: string, name: string): string | null {
  const base = PACKAGES[name] ? join(WEB, PACKAGES[name]) : name.startsWith('.') ? resolve(dirname(from), name) : null;
  if (!base) return null;
  return [base, `${base}.ts`, `${base}.tsx`, join(base, 'index.ts'), join(base, 'index.tsx')].find((p) => existsSync(p) && statSync(p).isFile() && /\.tsx?$/.test(p)) ?? null;
}

const files = new Map<string, Source>();
function read(file: string): Source {
  const known = files.get(file);
  if (known) return known;
  const source: Source = { imports: [], lazy: [], catalogues: [], parts: new Map(), from: new Map(), passesOn: [] };
  files.set(file, source);
  const target = (name: string, lazy: boolean): string | null => {
    const catalogue = /^(?:@erp\/i18n|\.\.?)\/messages\/(.+)\.en\.json$/.exec(name)?.[1];
    if (catalogue) source.catalogues.push(catalogue);
    const found = catalogue ? null : resolved(file, name);
    if (found) (lazy ? source.lazy : source.imports).push(found);
    return found;
  };
  const part = (name: string): Part => {
    const p = source.parts.get(name) ?? { words: new Set<string>(), beginnings: new Set<string>(), uses: new Set<string>() };
    source.parts.set(name, p);
    return p;
  };
  const visit = (node: ts.Node, into: Part): void => {
    if (ts.isTypeNode(node)) return;
    if (ts.isIdentifier(node)) into.uses.add(node.text);
    if (ts.isCallExpression(node) && node.expression.kind === ts.SyntaxKind.ImportKeyword && node.arguments[0] && ts.isStringLiteral(node.arguments[0])) target(node.arguments[0].text, true);
    if (ts.isStringLiteralLike(node) && everyText.has(node.text)) into.words.add(node.text);
    if (ts.isTemplateExpression(node) && /^[a-z][A-Za-z0-9]*\.([A-Za-z0-9_-]+\.)*$/.test(node.head.text)) into.beginnings.add(node.head.text);
    ts.forEachChild(node, (child) => visit(child, into));
  };
  for (const s of ts.createSourceFile(file, readFileSync(file, 'utf8'), ts.ScriptTarget.Latest, true, file.endsWith('x') ? ts.ScriptKind.TSX : ts.ScriptKind.TS).statements) {
    if (ts.isInterfaceDeclaration(s) || ts.isTypeAliasDeclaration(s)) continue;
    if (ts.isImportDeclaration(s)) {
      if (s.importClause?.isTypeOnly || !ts.isStringLiteral(s.moduleSpecifier)) continue;
      const found = target(s.moduleSpecifier.text, false);
      if (!found || !s.importClause) continue;
      if (s.importClause.name) source.from.set(s.importClause.name.text, { file: found, name: 'default' });
      const names = s.importClause.namedBindings;
      if (names && ts.isNamespaceImport(names)) source.from.set(names.name.text, { file: found, name: '*' });
      if (names && ts.isNamedImports(names)) for (const n of names.elements) if (!n.isTypeOnly) source.from.set(n.name.text, { file: found, name: (n.propertyName ?? n.name).text });
    } else if (ts.isExportDeclaration(s)) {
      if (s.isTypeOnly) continue;
      const found = s.moduleSpecifier && ts.isStringLiteral(s.moduleSpecifier) ? target(s.moduleSpecifier.text, false) : null;
      if (found && !s.exportClause) source.passesOn.push(found);
      if (s.exportClause && ts.isNamedExports(s.exportClause)) {
        for (const n of s.exportClause.elements) {
          const inner = (n.propertyName ?? n.name).text;
          if (found) source.from.set(n.name.text, { file: found, name: inner });
          else if (inner !== n.name.text) part(n.name.text).uses.add(inner);
        }
      }
    } else if (ts.isVariableStatement(s)) {
      for (const d of s.declarationList.declarations) {
        const names: string[] = [];
        const collect = (n: ts.BindingName): void => { if (ts.isIdentifier(n)) names.push(n.text); else for (const e of n.elements) if (ts.isBindingElement(e)) collect(e.name); };
        collect(d.name);
        for (const n of names) visit(d, part(n));
      }
    } else if (ts.isFunctionDeclaration(s) || ts.isClassDeclaration(s) || ts.isEnumDeclaration(s)) {
      const isDefault = ts.canHaveModifiers(s) && ts.getModifiers(s)?.some((m) => m.kind === ts.SyntaxKind.DefaultKeyword);
      visit(s, part(s.name?.text ?? 'default'));
      if (isDefault && s.name) part('default').uses.add(s.name.text);
    } else visit(s, part(ts.isExportAssignment(s) ? 'default' : ''));
  }
  return source;
}

/** The declarations a page reaches: all of its own file, and of every other file only what is used, and what runs when the file is loaded. */
function asked(page: string): { file: string; part: Part }[] {
  const seen = new Set<string>();
  const out: { file: string; part: Part }[] = [];
  const next: [string, string][] = [[page, '*'], ...[...together(page)].map((f): [string, string] => [f, ''])];
  for (let step = next.pop(); step; step = next.pop()) {
    const [file, name] = step;
    if (seen.has(`${file}#${name}`)) continue;
    seen.add(`${file}#${name}`);
    const source = read(file);
    if (name === '*') {
      next.push(...[...source.parts.keys(), ...source.from.keys()].map((n): [string, string] => [file, n]), ...source.passesOn.map((f): [string, string] => [f, '*']));
      continue;
    }
    const own = source.parts.get(name);
    const other = source.from.get(name);
    if (own) { out.push({ file, part: own }); for (const used of own.uses) if (source.parts.has(used) || source.from.has(used)) next.push([file, used]); }
    else if (other) next.push([other.file, other.name]);
    else next.push(...source.passesOn.map((f): [string, string] => [f, name]));
  }
  return out;
}

/** The file and everything it imports at once. */
function together(start: string): Set<string> {
  const seen = new Set<string>();
  const next = [start];
  for (let file = next.pop(); file; file = next.pop()) {
    if (seen.has(file)) continue;
    seen.add(file);
    next.push(...read(file).imports);
  }
  return seen;
}

const cataloguesIn = (of: Set<string>): Set<string> => new Set([...of].flatMap((f) => read(f).catalogues));

/** What each file loaded on demand can count on: its own catalogues and those loaded on every way that leads to it. */
function loadedOnEveryWay(roots: string[], ready: Set<string>): Map<string, Set<string>> {
  const loaded = new Map<string, Set<string>>(roots.map((r) => [r, new Set([...ready, ...cataloguesIn(together(r))])]));
  for (let changed = true; changed;) {
    changed = false;
    for (const [from, has] of [...loaded]) {
      for (const page of new Set([...together(from)].flatMap((f) => read(f).lazy))) {
        const own = cataloguesIn(together(page));
        const before = loaded.get(page);
        const now = new Set([...own, ...[...has].filter((c) => !before || before.has(c))]);
        if (roots.includes(page) || (before && before.size === now.size)) continue;
        loaded.set(page, now);
        changed = true;
      }
    }
  }
  return loaded;
}

function missing(page: string, loaded: Set<string>): string[] {
  const has = new Set([...core, ...[...loaded].flatMap((c) => catalogues.get(c) ?? [])]);
  const out: string[] = [];
  for (const { file, part: { words, beginnings } } of asked(page)) {
    for (const w of words) if (!has.has(w)) out.push(`${relative(SRC, page)}: ${w} (asked for in ${relative(SRC, file)})`);
    for (const b of beginnings) if ([...everyText].some((k) => k.startsWith(b)) && ![...has].some((k) => k.startsWith(b))) out.push(`${relative(SRC, page)}: ${b}… (asked for in ${relative(SRC, file)})`);
  }
  return out;
}

describe('G33: a page loads the texts it asks for', () => {
  const modules = join(SRC, 'modules/all.ts');
  const app = loadedOnEveryWay([join(SRC, 'main.tsx'), modules], cataloguesIn(together(modules)));
  const others = new Map([...loadedOnEveryWay([join(SRC, 'platform/main.tsx')], new Set()), ...loadedOnEveryWay([join(SRC, 'report/main.tsx')], new Set())]);

  it('finds the pages and their catalogues', () => {
    expect(app.size).toBeGreaterThan(150);
    expect([...(app.get(join(SRC, 'modules/hrm/reviews.tsx')) ?? [])]).toContain('reviews');
  });

  it('on every way that leads to it, not only after another page', () => {
    expect([...new Set([...app, ...others].flatMap(([page, loaded]) => missing(page, loaded)))]).toEqual([]);
  });
});
