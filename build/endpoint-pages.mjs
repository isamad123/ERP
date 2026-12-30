// Which server addresses do the web pages (and the phone app) call? (slice S1.98 Goal B, CR-224, R-2308)
// Reads the TypeScript source with the compiler, follows every request from the page that makes it, through helper functions, constants and the list and form engine,
// to the network call, and compares what it finds with the server's own list of endpoints. An endpoint nobody calls fails until it stands on the reviewed list
// `build/endpoints-without-page.txt` with a reason, so a function can never again stay without a page unnoticed. How to use it: `docs/runbooks/endpoint-pages.md`.
//   node build/endpoint-pages.mjs --endpoints <file>    compare (the file is written by the test EndpointPagesTests with ERP_ENDPOINTS_OUT=<file>);
//                               with --roles <file> (ERP_ROLES_OUT) also what each shipped role lacks on the pages it opens (role-pages.mjs)
//   node build/endpoint-pages.mjs --self-test           the check on a small made-up application
//   options: --calls (print every call found), --list <file> (another reviewed list)
import { readFileSync, existsSync, mkdtempSync, mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { tmpdir } from 'node:os';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const ts = createRequire(join(REPO, 'web/package.json'))('typescript');

// ---------------------------------------------------------------------- what a request looks like

const WHOLE = 64; // alternatives of one address kept before the check gives up on naming them
const HOLE = Object.freeze({ hole: true });
const NONE = Object.freeze({ hole: true, none: true }); // nothing was given: what follows `??` counts, else no text
const text = (s) => [[s]];
const unknown = () => [[HOLE]];
const none = () => [[NONE]];
const isNone = (value) => value.length === 1 && value[0].length === 1 && value[0][0].none;
const key = (alt) => alt.map((p) => (typeof p === 'string' ? p : p.none ? '\u0004' : p.hole ? '\u0001' : `\u0002${idOf(p.param)}.${(p.path ?? []).join('.')}${p.or ? `?${p.or.map(key).join('|')}` : ''}\u0003`)).join('');
const uniq = (alts) => { const seen = new Map(); for (const a of alts) seen.set(key(a), a); return [...seen.values()]; };
const join2 = (a, b) => { const out = []; for (const x of a) for (const y of b) out.push(merge([...x, ...y])); return cap(uniq(out)); };
const cap = (alts) => (alts.length > WHOLE ? [[...(typeof alts[0][0] === 'string' ? [alts[0][0]] : []), HOLE]] : alts);
const merge = (parts) => parts.reduce((all, p) => { if (typeof p === 'string' && typeof all.at(-1) === 'string') all[all.length - 1] += p; else if (p !== '') all.push(p); return all; }, []);
const ids = new Map();
const idOf = (node) => { if (!ids.has(node)) ids.set(node, ids.size); return ids.get(node); };
const paramsIn = (value) => value.flatMap((a) => a.filter((p) => p.param));

/**
 * One program: its entries, the functions whose arguments are a request (`seeds`: file ending and name to a reader of the arguments) and the components of the list and form
 * engine. Answers the calls that code reached from an entry makes: `{ method, path, at }` with `{}` where a value stands.
 * With `roots` (a function that is given the program's source files and a finder, and answers `[{ id, node }]`) it answers beside them, for each root, the calls reached from it
 * alone and the texts of `marks` (a set) written in that code: what one page asks for, and which rights it names itself (`role-pages.mjs`).
 */
export function readCalls({ root, tsconfig, files, entries, seeds, engine = {}, skip = [], queued = null, paths = {} }, { roots = null, marks = null, apart = [] } = {}) {
  const config = ts.readConfigFile(tsconfig, ts.sys.readFile).config;
  const options = { ...ts.parseJsonConfigFileContent({ ...config, files: [], include: [] }, ts.sys, dirname(tsconfig)).options, noEmit: true, allowJs: false };
  if (Object.keys(paths).length) { options.baseUrl = root; options.paths = { ...options.paths, ...paths }; }
  const program = ts.createProgram(files, options);
  const checker = program.getTypeChecker();
  const own = (sf) => sf && !sf.fileName.includes('/node_modules/') && !sf.isDeclarationFile;
  const where = (node) => { const sf = node.getSourceFile(); const p = sf.getLineAndCharacterOfPosition(node.getStart()); return `${relative(root, sf.fileName)}:${p.line + 1}:${p.character + 1}`; };

  const real = (symbol) => (symbol && symbol.flags & ts.SymbolFlags.Alias ? checker.getAliasedSymbol(symbol) : symbol);
  const symbolAt = (node) => {
    if (ts.isIdentifier(node) && node.parent && ts.isShorthandPropertyAssignment(node.parent)) return real(checker.getShorthandAssignmentValueSymbol(node.parent));
    return real(checker.getSymbolAtLocation(node));
  };
  const strip = (e) => { while (e && (ts.isParenthesizedExpression(e) || ts.isAsExpression(e) || ts.isSatisfiesExpression(e) || ts.isNonNullExpression(e) || ts.isTypeAssertionExpression(e) || ts.isAwaitExpression(e))) e = e.expression; return e; };
  const isFn = (n) => !!n && (ts.isFunctionDeclaration(n) || ts.isArrowFunction(n) || ts.isFunctionExpression(n) || ts.isMethodDeclaration(n) || ts.isGetAccessor(n));

  /** The function a declaration stands for: itself, the arrow it is initialised with, or what `lazy`, `memo` and `useCallback` were given. */
  const functionOf = (d) => {
    if (!d) return null;
    if (isFn(d)) return d.body ? d : null;
    if (ts.isVariableDeclaration(d) || ts.isPropertyAssignment(d) || ts.isPropertyDeclaration(d)) {
      let init = strip(d.initializer);
      if (init && ts.isCallExpression(init) && /^(useCallback|memo|forwardRef|useEvent)$/.test(init.expression.getText().split('.').at(-1))) init = strip(init.arguments[0]);
      if (isFn(init)) return init;
      if (init && (ts.isIdentifier(init) || ts.isPropertyAccessExpression(init))) return functionOf(declarationOf(init));
      return null;
    }
    if (ts.isShorthandPropertyAssignment(d)) return functionOf(real(checker.getShorthandAssignmentValueSymbol(d))?.valueDeclaration);
    if (ts.isBindingElement(d)) return null;
    if (ts.isExportAssignment(d)) { const e = strip(d.expression); return isFn(e) ? e : functionOf(declarationOf(e)); }
    return null;
  };
  /** A member of an interface stands for the properties written against that interface (an api object typed by its interface). */
  const written = new Map();
  let alone = false; // one page is being followed: a property many places write (the cells of a table) leads to the page's own by itself, and never to those of the others
  const declarationsOf = (symbol) => {
    const list = (symbol?.declarations ?? []).filter((d) => own(d.getSourceFile()));
    return list.flatMap((d) => (ts.isPropertySignature(d) || ts.isMethodSignature(d) ? (alone && written.get(d)?.length > 1 ? [d] : written.get(d) ?? [d]) : [d]));
  };
  /** What a call or a mention may stand for; `api[action]` stands for each member the type of `action` names. */
  const targetsOf = (node) => {
    if (ts.isElementAccessExpression(node)) {
      const type = checker.getTypeAtLocation(node.expression);
      return (literalsOf(checker.getTypeAtLocation(node.argumentExpression)) ?? []).flatMap((n) => declarationsOf(real(type.getProperty(n))));
    }
    return declarationsOf(symbolAt(ts.isPropertyAccessExpression(node) ? node.name : node));
  };
  const declarationOf = (node) => targetsOf(node)[0];

  // -------------------------------------------------------------------- values: an address as alternatives of text, unknown pieces and parameters

  const literalsOf = (type) => {
    if (type.isStringLiteral()) return [type.value];
    if (type.isNumberLiteral()) return null;
    if (type.isUnion()) {
      const parts = type.types.filter((t) => !(t.flags & (ts.TypeFlags.Undefined | ts.TypeFlags.Null)));
      if (parts.length && parts.every((t) => t.isStringLiteral())) return parts.map((t) => t.value);
    }
    return null;
  };
  const byType = (e) => { const l = literalsOf(checker.getTypeAtLocation(e)); return l && l.length <= WHOLE ? l.map((v) => [v]) : null; };
  const paramOf = (d) => { // a parameter, or a piece taken out of one: ({ metadata }) => ...
    const path = [];
    let n = d;
    while (ts.isBindingElement(n)) {
      if (n.dotDotDotToken || !ts.isObjectBindingPattern(n.parent)) return null;
      const name = n.propertyName ?? n.name;
      if (!ts.isIdentifier(name)) return null;
      path.unshift(name.text);
      n = n.parent.parent;
    }
    return ts.isParameter(n) ? { param: n, path } : null;
  };
  let depth = 0;
  const evaluate = (raw) => {
    const e = strip(raw);
    if (!e) return unknown();
    if (depth > 40) return unknown();
    depth += 1;
    try {
      if (ts.isStringLiteralLike(e)) return text(e.text);
      if (ts.isNumericLiteral(e)) return text(e.text);
      if (ts.isTemplateExpression(e)) return e.templateSpans.reduce((all, s) => join2(all, join2(evaluate(s.expression), text(s.literal.text))), text(e.head.text));
      if (ts.isBinaryExpression(e)) {
        const op = e.operatorToken.kind;
        if (op === ts.SyntaxKind.PlusToken) return join2(evaluate(e.left), evaluate(e.right));
        if (op === ts.SyntaxKind.QuestionQuestionToken || op === ts.SyntaxKind.BarBarToken) return otherwise(evaluate(e.left), evaluate(e.right));
        if (op === ts.SyntaxKind.AmpersandAmpersandToken) return evaluate(e.right);
        return byType(e) ?? unknown();
      }
      if (ts.isConditionalExpression(e)) return cap(uniq([...evaluate(e.whenTrue), ...evaluate(e.whenFalse)]));
      if (ts.isCallExpression(e)) {
        const callee = e.expression;
        const name = callee.getText();
        if (/^(encodeURIComponent|String|encodeURI)$/.test(name)) return evaluate(e.arguments[0]);
        if (ts.isPropertyAccessExpression(callee) && /^(trim|toString|toLowerCase)$/.test(callee.name.text) && checker.getTypeAtLocation(callee.expression).flags & ts.TypeFlags.StringLike) return evaluate(callee.expression);
        const fn = functionOf(declarationOf(callee));
        if (fn) return substitute(returned(fn), fn, e.arguments);
        return byType(e) ?? unknown();
      }
      const v = valueAt(e, []);
      return v.some((a) => a.includes(HOLE) || a.includes(NONE)) ? byType(e) ?? v : v;
    } finally { depth -= 1; }
  };
  /** `given ?? instead`: which of the two counts is known once the parameter is. */
  const otherwise = (given, instead) => {
    if (isNone(given)) return instead;
    if (given.length === 1 && given[0].length === 1) {
      const p = given[0][0];
      if (typeof p === 'string') return p === '' ? instead : given;
      if (p.param) return [[{ ...p, or: p.or ? otherwise(p.or, instead) : instead }]];
    }
    return cap(uniq([...given, ...instead]));
  };
  /** What stands at `expression.a.b`: through object literals, constants, imported JSON and parameters. */
  const valueAt = (raw, path) => {
    const e = strip(raw);
    if (!e) return unknown();
    if (depth > 40) return unknown();
    depth += 1;
    try {
      if (path.length === 0 && !ts.isIdentifier(e) && !ts.isPropertyAccessExpression(e) && !ts.isElementAccessExpression(e)) return evaluate(e);
      if (ts.isPropertyAccessExpression(e)) {
        const d = declarationOf(e);
        if (d && ts.isPropertyAssignment(d)) return valueAt(d.initializer, path);
        return valueAt(e.expression, [e.name.text, ...path]);
      }
      if (ts.isElementAccessExpression(e)) { // MAP[kind]: every value of the map
        const base = objectOf(e.expression);
        return base ? cap(uniq(base.properties.flatMap((p) => (ts.isPropertyAssignment(p) ? valueAt(p.initializer, path) : unknown())))) : unknown();
      }
      if (ts.isObjectLiteralExpression(e)) {
        const p = e.properties.find((x) => x.name && (ts.isIdentifier(x.name) || ts.isStringLiteral(x.name)) && x.name.text === path[0]);
        if (p && ts.isPropertyAssignment(p)) return valueAt(p.initializer, path.slice(1));
        if (p && ts.isShorthandPropertyAssignment(p)) return valueAt(p.name, path.slice(1));
        for (const s of e.properties.filter(ts.isSpreadAssignment)) { const v = valueAt(s.expression, path); if (!isNone(v)) return v; }
        return none();
      }
      if (ts.isIdentifier(e)) {
        const d = declarationsOf(symbolAt(e))[0];
        if (!d) return unknown();
        if (ts.isSourceFile(d)) { // imported JSON
          const s = d.statements[0];
          return s && ts.isExpressionStatement(s) ? valueAt(s.expression, path) : unknown();
        }
        const p = ts.isParameter(d) || ts.isBindingElement(d) ? paramOf(d) : null;
        if (p) return [[{ param: p.param, path: [...p.path, ...path] }]];
        if (ts.isVariableDeclaration(d) && d.initializer) {
          if (ts.isVariableDeclarationList(d.parent) && d.parent.flags & ts.NodeFlags.Const) return valueAt(d.initializer, path);
          return uniq([...valueAt(d.initializer, path), ...assignments(d).flatMap((a) => valueAt(a, path))]);
        }
        if (ts.isExportAssignment(d)) return valueAt(d.expression, path);
      }
      return unknown();
    } finally { depth -= 1; }
  };
  const assignments = (d) => { // let path = ...; path = ...
    const found = [];
    const symbol = checker.getSymbolAtLocation(d.name);
    const scope = enclosing(d) ?? d.getSourceFile();
    const visit = (n) => { if (ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.EqualsToken && checker.getSymbolAtLocation(n.left) === symbol) found.push(n.right); ts.forEachChild(n, visit); };
    visit(scope);
    return found;
  };
  const objectOf = (raw) => {
    const e = strip(raw);
    if (!e) return null;
    if (ts.isObjectLiteralExpression(e)) return e;
    if (!ts.isIdentifier(e) && !ts.isPropertyAccessExpression(e)) return null;
    const d = declarationOf(e);
    return d && (ts.isVariableDeclaration(d) || ts.isPropertyAssignment(d)) ? objectOf(d.initializer) : null;
  };
  const enclosing = (n) => { let p = n.parent; while (p && !isFn(p)) p = p.parent; return p ?? null; };

  const returnedCache = new Map();
  const returned = (fn) => {
    if (returnedCache.has(fn)) return returnedCache.get(fn);
    returnedCache.set(fn, unknown());
    const found = [];
    if (!ts.isBlock(fn.body)) found.push(...evaluate(fn.body));
    else {
      const visit = (n) => { if (isFn(n)) return; if (ts.isReturnStatement(n) && n.expression) found.push(...evaluate(n.expression)); ts.forEachChild(n, visit); };
      visit(fn.body);
    }
    const value = found.length ? cap(uniq(found)) : unknown();
    returnedCache.set(fn, value);
    return value;
  };
  /** The value with the function's own parameters replaced by what this call passes. `args` is a list of expressions, or the attributes of a component. */
  const substitute = (value, fn, args) => cap(uniq(value.flatMap((alt) => alt.reduce((all, part) => {
    if (!part.param || part.param.parent !== fn) return all.map((a) => merge([...a, part]));
    const i = fn.parameters.indexOf(part.param);
    let v;
    if (args.attributes) v = attribute(args, part.path);
    else if (args[i]) v = part.path.length ? valueAt(args[i], part.path) : evaluate(args[i]);
    else v = part.param.initializer ? valueAt(part.param.initializer, part.path) : none();
    if (part.or) v = otherwise(v, substitute(part.or, fn, args));
    if (v.length === 1 && v[0].length === 1 && v[0][0] === HOLE) v = typed(part) ?? v; // what is passed cannot be read, but the parameter names its values: 'approve' | 'reject'
    return join2(all, v);
  }, [[]]))));
  const typed = (part) => {
    let type = checker.getTypeAtLocation(part.param);
    for (const p of part.path) { const s = checker.getNonNullableType(type).getProperty(p); type = s ? checker.getTypeOfSymbolAtLocation(s, part.param) : checker.getAnyType(); }
    const l = literalsOf(type);
    return l && l.length <= WHOLE ? l.map((x) => [x]) : null;
  };
  const attribute = (node, path) => {
    const a = node.attributes.properties.find((p) => ts.isJsxAttribute(p) && p.name.getText() === path[0]);
    if (a) return a.initializer ? (ts.isStringLiteral(a.initializer) ? text(a.initializer.text) : valueAt(a.initializer.expression, path.slice(1))) : unknown();
    const spread = node.attributes.properties.find(ts.isJsxSpreadAttribute);
    return spread ? valueAt(spread.expression, path) : none();
  };

  // -------------------------------------------------------------------- the pieces of code that are reached or not

  /** The smallest piece that can be left unused by itself: a declaration of a file, or one function of an object of functions (an api client, what a hook returns). */
  const pieceOf = (node) => {
    for (let n = node; n; n = n.parent) {
      if (lazyMember(n)) return n;
      if (n.parent && ts.isSourceFile(n.parent)) {
        if (ts.isVariableStatement(n)) return node === n ? n : declarationWithin(node, n);
        return n;
      }
    }
    return node;
  };
  const declarationWithin = (node, statement) => { let n = node; while (n && n !== statement) { if (ts.isVariableDeclaration(n) && n.parent.parent === statement) return n; n = n.parent; } return statement; };
  const lazyMember = (n) => {
    if ((ts.isMethodDeclaration(n) || ts.isGetAccessor(n) || (ts.isPropertyDeclaration(n) && isFn(strip(n.initializer)))) && ts.isClassLike(n.parent)) return true;
    if (!(ts.isPropertyAssignment(n) || ts.isMethodDeclaration(n)) || !ts.isObjectLiteralExpression(n.parent)) return false;
    if (ts.isPropertyAssignment(n)) { const i = strip(n.initializer); if (!isFn(i) && !ts.isObjectLiteralExpression(i)) return false; }
    let o = n.parent.parent; // the object is a constant of the file, inside such an object, or what a function of the file returns
    while (ts.isAsExpression(o) || ts.isSatisfiesExpression(o) || ts.isParenthesizedExpression(o)) o = o.parent;
    if (ts.isPropertyAssignment(o)) return lazyMember(o);
    if (ts.isVariableDeclaration(o)) return ts.isSourceFile(o.parent.parent.parent);
    return false;
  };

  // Members written against an interface: linked by the type an object literal is given.
  const sources = program.getSourceFiles().filter((sf) => own(sf) && !sf.fileName.endsWith('.json'));
  for (const sf of sources) {
    const visit = (n) => {
      if (ts.isObjectLiteralExpression(n) && n.properties.some((p) => (ts.isPropertyAssignment(p) && isFn(strip(p.initializer))) || ts.isMethodDeclaration(p) || ts.isShorthandPropertyAssignment(p))) {
        const type = checker.getContextualType(n);
        if (type) for (const p of n.properties) {
          if (!p.name || !ts.isIdentifier(p.name) || !functionOf(p)) continue;
          for (const d of type.getProperty(p.name.text)?.declarations ?? []) if ((ts.isPropertySignature(d) || ts.isMethodSignature(d)) && own(d.getSourceFile())) (written.get(d) ?? written.set(d, []).get(d)).push(p);
        }
      }
      if (ts.isClassLike(n)) for (const h of n.heritageClauses ?? []) for (const t of h.types) for (const m of n.members) {
        if (!m.name || !ts.isIdentifier(m.name)) continue;
        for (const d of checker.getTypeAtLocation(t).getProperty(m.name.text)?.declarations ?? []) if ((ts.isPropertySignature(d) || ts.isMethodSignature(d)) && own(d.getSourceFile())) (written.get(d) ?? written.set(d, []).get(d)).push(m);
      }
      ts.forEachChild(n, visit);
    };
    visit(sf);
  }

  // -------------------------------------------------------------------- requests: direct ones, and those a called function makes with what it is given

  const seedOf = (callee) => {
    const name = ts.isPropertyAccessExpression(callee) ? callee.name.text : callee.getText();
    for (const s of seeds) {
      if (s.name !== name) continue;
      if (!s.file) { if (!ts.isPropertyAccessExpression(callee) && !declarationsOf(symbolAt(callee)).length) return s; continue; }
      const symbol = symbolAt(ts.isPropertyAccessExpression(callee) ? callee.name : callee);
      if ((symbol?.declarations ?? []).some((d) => d.getSourceFile().fileName.includes(s.file))) return s;
    }
    return null;
  };
  const read = (value) => ({ evaluate: (e) => (e ? evaluate(e) : null), valueAt: (e, p) => (e ? valueAt(e, p) : null) })[value];
  /** An address of the server that the browser would open by itself: worked out like the address of a request, so a constant or a helper hides nothing. */
  const toServer = (e) => !!e && evaluate(e).some((alt) => typeof alt[0] === 'string' && alt[0].startsWith('/api/'));
  /** `canDelete={false}`: the page says itself that nobody can do it. */
  const isFalse = (node, name) => { const a = node.attributes.properties.find((p) => ts.isJsxAttribute(p) && p.name.getText() === name); return !!a?.initializer && ts.isJsxExpression(a.initializer) && strip(a.initializer.expression)?.kind === ts.SyntaxKind.FalseKeyword; };
  const itemsCache = new Map();
  const links = [];
  const working = []; // functions being read now: one that leads back to such a function is read again later, when that one is known (`lowest` is how far back it led)
  let lowest = Infinity;
  /** Every request made inside the node, with the parameters of the functions around it still open. */
  const itemsOf = (node) => {
    if (itemsCache.has(node)) return itemsCache.get(node);
    if (working.includes(node)) { lowest = Math.min(lowest, working.indexOf(node)); return []; } // a function that calls itself adds nothing new
    if (node.name && [...skip, ...seeds.map((x) => `${x.file}#${x.name}`)].some((x) => { const [file, name] = x.split('#'); return name === node.name.getText() && node.getSourceFile().fileName.endsWith(file); })) return [];
    const before = lowest;
    lowest = Infinity;
    working.push(node);
    const items = [];
    const add = (method, path, at) => items.push({ method, path, at });
    const visit = (n) => {
      if (n !== node && lazyMember(n)) return;
      if (ts.isCallExpression(n)) {
        if (/^((window|globalThis)\.)?(open|location\.(assign|replace))$/.test(n.expression.getText()) && toServer(n.arguments[0])) links.push(where(n));
        const seed = seedOf(n.expression);
        if (seed) for (const r of seed.read(n.arguments, { evaluate: read('evaluate'), valueAt: read('valueAt'), text })) add(r.method, r.path, n);
        else {
          for (const d of targetsOf(n.expression)) calledWith(functionOf(d), n.arguments, n);
        }
      } else if (queued && ts.isObjectLiteralExpression(n) && queued.every((k) => n.properties.some((p) => p.name?.getText() === k))) {
        add(n.properties.some((p) => p.name?.getText() === 'method') ? valueAt(n, ['method']) : text('POST'), valueAt(n, ['path']), n); // a request kept for later
      } else if (ts.isJsxAttribute(n) && /^(href|src|action)$/.test(n.name.getText()) && n.initializer && toServer(ts.isStringLiteral(n.initializer) ? n.initializer : n.initializer.expression)) {
        links.push(where(n)); // the browser itself would ask, without the session: the server refuses it
      } else if (ts.isJsxOpeningElement(n) || ts.isJsxSelfClosingElement(n)) {
        const name = n.tagName.getText();
        if (engine[name]) { const route = attribute(n, ['metadata', 'route']); for (const [method, rest, unless] of engine[name]) if (!unless || !isFalse(n, unless)) add(text(method), join2(route, text(rest).map((a) => a.flatMap((s) => s.split('{}').flatMap((x, i) => (i ? [HOLE, x] : [x])).filter((x) => x !== '')))), n); }
        else if (!/^[a-z]/.test(name)) for (const d of declarationsOf(symbolAt(n.tagName))) calledWith(functionOf(d), n, n);
      }
      ts.forEachChild(n, visit);
    };
    const calledWith = (fn, args, at) => {
      if (!fn) return;
      const home = pieceOf(fn);
      // The requests of a function in the same piece are found there already; only what its own parameters decide is worked out for this call.
      for (const i of itemsOf(fn)) if ([...paramsIn(i.method), ...paramsIn(i.path)].some((p) => p.param.parent === fn)) add(substitute(i.method, fn, args), substitute(i.path, fn, args), home === pieceOf(at) ? at : i.at === undefined ? at : at);
    };
    visit(node);
    working.pop();
    if (lowest >= working.length) itemsCache.set(node, items);
    lowest = Math.min(before, lowest >= working.length ? Infinity : lowest);
    return items;
  };

  // -------------------------------------------------------------------- from the entries to everything they lead to

  const asValue = new Set(); // functions handed on by name: their parameters are given somewhere the check cannot see
  const walk = (start, without = []) => { // `without`: files whose own statements do not count (the lists of all pages)
    const reachedPieces = new Set();
  const reachedFiles = new Set();
  const queue = [];
  const reachFile = (sf) => {
    if (!own(sf) || reachedFiles.has(sf) || sf.fileName.endsWith('.json') || without.some((f) => sf.fileName.endsWith(f))) return;
    reachedFiles.add(sf);
    for (const s of sf.statements) {
      if (ts.isImportDeclaration(s) || (ts.isExportDeclaration(s) && s.moduleSpecifier)) {
        if (s.importClause?.isTypeOnly || s.isTypeOnly) continue;
        reachFile(moduleAt(s.moduleSpecifier));
      } else if (!ts.isFunctionDeclaration(s) && !ts.isClassDeclaration(s) && !ts.isVariableStatement(s) && !ts.isInterfaceDeclaration(s) && !ts.isTypeAliasDeclaration(s) && !ts.isExportAssignment(s) && !ts.isExportDeclaration(s)) reachPiece(s);
      else if (ts.isVariableStatement(s) && s.declarationList.declarations.some((d) => d.initializer && ts.isCallExpression(strip(d.initializer)) && /^register/.test(strip(d.initializer).expression.getText()))) reachPiece(s);
    }
  };
  const moduleAt = (specifier) => checker.getSymbolAtLocation(specifier)?.declarations?.find(ts.isSourceFile);
  const reachPiece = (p) => { if (!reachedPieces.has(p)) { reachedPieces.add(p); queue.push(p); } };
  const reachDeclaration = (d) => {
    if (!own(d.getSourceFile()) || ts.isSourceFile(d) || without.some((f) => d.getSourceFile().fileName.endsWith(f))) return;
    reachFile(d.getSourceFile());
    reachPiece(pieceOf(d));
  };
  start({ reachFile, reachPiece });
  /** What a file loaded later is loaded for: the names taken out of it, or its default export (a lazy page). What `.then((m) => m.x)` uses is found by itself. */
  const reachTaken = (load, sf) => {
    let p = load.parent;
    while (ts.isAwaitExpression(p) || ts.isAsExpression(p) || ts.isParenthesizedExpression(p)) p = p.parent;
    if (alone && ts.isPropertyAccessExpression(p) && p.name.text === 'then') return; // one page of a file that holds several
    const names = ts.isVariableDeclaration(p) && ts.isObjectBindingPattern(p.name) ? p.name.elements.map((e) => (e.propertyName ?? e.name).getText()) : load.expression.kind === ts.SyntaxKind.ImportKeyword ? ['default'] : null;
    const symbol = checker.getSymbolAtLocation(sf);
    for (const s of symbol ? checker.getExportsOfModule(symbol) : []) if (!names || names.includes(s.name)) for (const d of declarationsOf(real(s))) { reachDeclaration(d); const fn = functionOf(d); if (fn) asValue.add(fn); }
  };
  while (queue.length) {
    const piece = queue.pop();
    const visit = (n) => {
      if (n !== piece && lazyMember(n)) { if (spreadOrPassed(n)) reachPiece(n); return; }
      if (ts.isTypeNode(n) && !ts.isExpressionWithTypeArguments(n)) return;
      if (ts.isCallExpression(n) && n.expression.kind === ts.SyntaxKind.ImportKeyword) {
        const sf = moduleAt(n.arguments[0]);
        if (sf) {
          reachFile(sf);
          reachTaken(n, sf);
        }
      }
      if (ts.isCallExpression(n) && n.expression.getText() === 'require' && n.arguments[0] && ts.isStringLiteral(n.arguments[0])) { // the app loads a screen when it is first opened
        const sf = ts.resolveModuleName(n.arguments[0].text, n.getSourceFile().fileName, options, ts.sys).resolvedModule;
        const file = sf && program.getSourceFile(sf.resolvedFileName);
        if (file) { reachFile(file); reachTaken(n, file); }
      }
      if (ts.isElementAccessExpression(n)) for (const d of targetsOf(n)) {
        reachDeclaration(d);
        const p = n.parent;
        if (!(ts.isCallExpression(p) && p.expression === n)) { const fn = functionOf(d); if (fn) asValue.add(fn); }
      }
      if (ts.isIdentifier(n) && !(ts.isPropertyAssignment(n.parent) && n.parent.name === n)) {
        for (const d of declarationsOf(symbolAt(n))) {
          if (ts.isInterfaceDeclaration(d) || ts.isTypeAliasDeclaration(d) || ts.isImportSpecifier(d)) continue;
          reachDeclaration(d);
          if (!isCallee(n)) { const fn = functionOf(d); if (fn) asValue.add(fn); }
        }
      }
      ts.forEachChild(n, visit);
    };
    visit(piece);
  }
  return { reachedPieces, reachedFiles };
  };
  function isCallee(n) {
    let e = n;
    while (e.parent && ((ts.isPropertyAccessExpression(e.parent) && e.parent.name === e) || ts.isNonNullExpression(e.parent) || ts.isParenthesizedExpression(e.parent))) e = e.parent;
    const p = e.parent;
    return !!p && ((ts.isCallExpression(p) && p.expression === e) || ((ts.isJsxOpeningElement(p) || ts.isJsxSelfClosingElement(p) || ts.isJsxClosingElement(p)) && p.tagName === e) || ts.isImportSpecifier(p) || ts.isExportSpecifier(p) || p.name === n);
  }
  function spreadOrPassed() { return false; }

  // -------------------------------------------------------------------- the calls themselves

  const { reachedPieces, reachedFiles } = walk(({ reachFile, reachPiece }) => {
    for (const e of entries) {
      const sf = program.getSourceFile(e);
      if (!sf) throw new Error(`entry not found: ${e}`);
      reachFile(sf);
      const all = (n) => { if (ts.isSourceFile(n.parent) || lazyMember(n)) reachPiece(n); ts.forEachChild(n, all); };
      for (const s of sf.statements) all(s);
    }
  });
  const open = (value) => value.flatMap((alt) => alt.reduce((all, part) => {
    if (!part.param) return all.map((a) => merge([...a, part]));
    const fn = part.param.parent;
    // A named function whose every use is a call is counted at those calls; anything else (a handler, a function handed on) is given values the check cannot see.
    if (isFn(fn) && named(fn) && !asValue.has(fn)) return [];
    const v = typed(part) ?? unknown();
    return join2(all, part.or ? cap(uniq([...v, ...open(part.or)])) : v);
  }, [[]]));
  const named = (fn) => ts.isFunctionDeclaration(fn) || ts.isMethodDeclaration(fn) || (fn.parent && (ts.isVariableDeclaration(fn.parent) || lazyMember(fn.parent))) || (fn.parent && ts.isCallExpression(fn.parent) && ts.isVariableDeclaration(fn.parent.parent) && /^(useCallback|memo|forwardRef)$/.test(fn.parent.expression.getText()));
  const callsCache = new Map();
  const callsOf = (piece) => {
    if (!callsCache.has(piece)) {
      callsCache.set(piece, itemsOf(piece).flatMap((i) => {
        const methods = open(i.method).map(show);
        return open(i.path).flatMap((p) => methods.map((m) => ({ method: m, path: address(show(p)), at: where(i.at) })));
      }));
    }
    return callsCache.get(piece);
  };
  const callsIn = (pieces) => {
    const calls = new Map();
    for (const piece of pieces) for (const c of callsOf(piece)) { const k = `${c.method} ${c.path} ${c.at}`; if (!calls.has(k)) calls.set(k, c); }
    return calls;
  };
  const calls = callsIn(reachedPieces);
  const marksCache = new Map();
  const marksOf = (piece) => {
    if (!marksCache.has(piece)) {
      const found = new Set();
      const visit = (n) => { if (n !== piece && lazyMember(n)) return; if (ts.isStringLiteralLike(n) && marks.has(n.text)) found.add(n.text); ts.forEachChild(n, visit); };
      visit(piece);
      marksCache.set(piece, found);
    }
    return marksCache.get(piece);
  };
  alone = true;
  if (roots) { itemsCache.clear(); callsCache.clear(); }
  const pages = roots ? roots({ source: (file) => program.getSourceFile(join(root, file)), strip }).map(({ id, node, ...rest }) => {
    // The page alone: from its own declaration, not from the file that lists the pages.
    const from = walk(({ reachPiece }) => reachPiece(ts.isIdentifier(node) ? pieceOf(declarationOf(node)) : node), apart);
    return { id, ...rest, calls: [...callsIn(from.reachedPieces).values()], marks: marks ? new Set([...from.reachedPieces].flatMap((p) => [...marksOf(p)])) : new Set() };
  }) : null;
  return { pages, links: [...new Set(links)], calls: [...calls.values()].sort((a, b) => (a.path + a.method < b.path + b.method ? -1 : 1)), files: sources.length, reached: reachedFiles.size, unreached: sources.filter((sf) => !reachedFiles.has(sf)).map((sf) => relative(root, sf.fileName)) };
}

/** A value that is not given is no text (`${suffix}`), but a whole segment of an address is never empty: there it is a value nobody could read. */
const show = (alt) => alt.map((p) => (typeof p === 'string' ? p : p.none ? '\u0004' : '{}')).join('').replace(/\/\u0004/g, '/{}').replaceAll('\u0004', '');
/** Without the query: what follows a question mark, or a value glued to the end of a whole segment (`/api/x${query(...)}`). */
const address = (p) => { const path = p.split(/[?&]/)[0]; return path.replace(/([^/{}])(\{\})+$/, '$1').replace(/(\{\}){2,}$/, '{}').replace(/(.)\/+$/, '$1'); };

// ---------------------------------------------------------------------- comparing

const pattern = (p) => p.replace(/\/+$/, '').split('/').map((s) => (s.startsWith('{') ? '{}' : s.toLowerCase()));
/** The endpoints a call reaches. A value stands for a parameter of the route; only when no route fits so does it stand for a written word of one. */
export function match(call, endpoints) {
  const a = call.path.toLowerCase().split('/');
  const fits = (e, loose) => e.segments.length === a.length && e.segments.every((s, i) => s === '{}' || s === a[i] || (loose && a[i].includes('{}') && new RegExp(`^${a[i].split('{}').map((x) => x.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('[^/]*')}$`).test(s)));
  const same = endpoints.filter((e) => call.method === '{}' || e.method === call.method || e.method === '*');
  // The route the server takes: a written word before a parameter.
  const strict = same.filter((e) => fits(e, false));
  if (strict.length) {
    const rank = (e) => e.segments.filter((s, i) => s === '{}' && a[i] !== '{}').length;
    const best = Math.min(...strict.map(rank));
    return strict.filter((e) => rank(e) === best);
  }
  return same.filter((e) => fits(e, true));
}

export function readEndpoints(content) {
  return content.split('\n').filter(Boolean).map((l) => { const [method, path, ...flags] = l.split(' '); return { method, path, key: `${method} ${path}`, generated: flags.includes('generated'), permission: flags.find((f) => f.startsWith('permission='))?.slice(11) ?? null, segments: pattern(path) }; });
}

/** The reviewed list: `[code] why` opens a group, each line of it is one endpoint. */
export function readList(content) {
  const groups = [];
  for (const [n, raw] of content.split('\n').entries()) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const head = /^\[([a-z0-9.-]+)\]\s*(.*)$/i.exec(line);
    if (head) { groups.push({ code: head[1], why: head[2], entries: [] }); continue; }
    if (!groups.length) throw new Error(`line ${n + 1}: an endpoint before the first [group]`);
    groups.at(-1).entries.push(line);
  }
  return groups;
}

/** A slice that is building pages now. While one stands on the list, a line that has got its page is only noted, so that slices merge in any order; whoever finishes last removes the group. */
const COMING = /^S\d/;
export function compare({ endpoints, web, phone, groups, links = [] }) {
  const failures = [];
  const notes = [];
  const called = (calls, name) => {
    const hit = new Set();
    const placed = new Map(); // one place in the source may stand for several requests (`id ? 'PUT' : 'POST'`): it is wrong only when none of them is an address
    for (const c of calls) {
      const found = match(c, endpoints);
      if (!placed.has(c.at)) placed.set(c.at, { ok: false, c });
      if (found.length) placed.get(c.at).ok = true;
      for (const e of found) hit.add(e.key);
    }
    for (const { ok, c } of placed.values()) if (!ok) failures.push(c.path.startsWith('/api/') ? `${name}: ${c.method} ${c.path} (${c.at}) is not an address of the server.`
      : `${name}: the check cannot read the address of the request at ${c.at} ("${c.method} ${c.path}"). Write it so that its beginning can be read where it is used.`);
    return hit;
  };
  const byWeb = called(web, 'web');
  const byPhone = called(phone, 'phone app');
  for (const at of links) failures.push(`${at} links to an address of the server. A link carries no session, so the server refuses it: fetch the file with the client and show or save it.`);
  const known = new Map(endpoints.map((e) => [e.key, e]));
  const listed = new Map();
  const building = groups.some((g) => COMING.test(g.code));
  for (const g of groups) {
    if (!g.why) failures.push(`the list's group [${g.code}] gives no reason.`);
    for (const k of g.entries) {
      if (listed.has(k)) failures.push(`${k} stands twice on the list ([${listed.get(k).code}] and [${g.code}]).`);
      listed.set(k, g);
      const e = known.get(k);
      if (!e) failures.push(`${k} is on the list ([${g.code}]) but the server has no such endpoint any more: remove the line.`);
      else if (byWeb.has(k)) (building ? notes : failures).push(`${k} is on the list ([${g.code}]) but a page calls it now: remove the line.`);
      else if (g.code === 'phone' && !byPhone.has(k)) failures.push(`${k} is listed as [phone], but the phone app does not call it.`);
      else if (g.code === 'generated' && !(e.generated && e.method === 'GET')) failures.push(`${k} is listed as [generated], but it is not a generated read.`);
    }
  }
  const missing = endpoints.filter((e) => !byWeb.has(e.key) && !listed.has(e.key));
  for (const e of missing) failures.push(`${e.key}: no page calls it${byPhone.has(e.key) ? ' (the phone app does)' : ''}. Give it a page, or add the line to build/endpoints-without-page.txt under the reason that fits.`);
  return { failures, notes, byWeb, byPhone, missing, listed };
}

// ---------------------------------------------------------------------- the two applications of this repository

/** The first two arguments are the method and the address. */
const methodPath = (args, r) => [{ method: r.evaluate(args[0]), path: r.evaluate(args[1]) }];
export const viaFetch = (args, r) => { const m = args[1] ? r.valueAt(args[1], ['method']) : r.text('GET'); return [{ method: m, path: r.evaluate(args[0]) }]; };
const viaRequest = (args, r) => [{ method: r.valueAt(args[0], ['method']), path: r.valueAt(args[0], ['path']) }];

const files = (folder) => ts.sys.readDirectory(join(REPO, folder), ['.ts', '.tsx'], ['**/node_modules', '**/*.d.ts'], undefined).filter((f) => !/\.test\.tsx?$|test-support|\.spec\.ts$/.test(f));
const vite = () => ts.sys.readDirectory(join(REPO, 'web/apps/web'), ['.d.ts'], ['**/node_modules'], undefined);

export const webApplication = () => ({
  root: REPO, tsconfig: join(REPO, 'web/tsconfig.json'), files: [...files('web/apps/web/src'), ...vite()],
  entries: ['main.tsx', 'platform/main.tsx', 'report/main.tsx'].map((f) => join(REPO, 'web/apps/web/src', f)),
  seeds: [
    { name: 'fetch', read: viaFetch },
    { name: 'send', file: 'web/packages/engine/src/data.ts', read: methodPath },
    { name: 'send', file: 'web/apps/web/src/api/client.ts', read: methodPath },
    { name: 'requestJson', file: 'web/apps/web/src/api/client.ts', read: methodPath },
    { name: 'sendText', file: 'web/apps/web/src/api/client.ts', read: methodPath },
    { name: 'request', file: 'web/generated/api/http.ts', read: methodPath },
  ],
  engine: {
    ListPage: [['GET', '']],
    FormPage: [['GET', '/{}'], ['POST', '', 'canCreate'], ['PUT', '/{}', 'canUpdate'], ['DELETE', '/{}', 'canDelete']],
  },
  skip: ['engine/src/data.ts#tableClient', 'api/client.ts#configureGeneratedClient', 'api/http.ts#fetcher'], // what the two components above and the generated client stand for
});

/** The phone app: its client layer sends through one object, and its queue keeps a request as `{ method, path }`. Packages of others need not be installed. */
export const phoneApplication = () => ({
  root: REPO, tsconfig: join(REPO, 'mobile/tsconfig.json'), files: [...files('mobile/apps/app/src'), ...files('mobile/packages/api-client/src'), ...files('mobile/packages/i18n/src'), join(REPO, 'mobile/apps/app/index.ts')],
  // The functions of a build are chosen by a generated file; here every one of them is an entry.
  entries: [join(REPO, 'mobile/apps/app/index.ts'), ...files('mobile/apps/app/src/features').filter((f) => !/chosen|types/.test(f))],
  paths: { '@erp/mobile-api-client': ['mobile/packages/api-client/src/index.ts'], '@erp/mobile-i18n': ['mobile/packages/i18n/src/index.ts'], '@erp/mobile-theme': ['mobile/packages/theme/src/index.ts'] },
  seeds: [{ name: 'transport', file: 'mobile/packages/api-client/src/', read: viaRequest }],
  queued: ['command', 'path'], skip: ['src/outbox.ts#enqueue', 'src/outbox.ts#run', 'src/outbox.ts#resubmit'], // the queue sends what was put into it
});

// ---------------------------------------------------------------------- the check of the check

/** A small application with every way an address is written here, and one fault of each kind. */
function selfTest() {
  const root = mkdtempSync(join(tmpdir(), 'endpoint-pages-'));
  const write = (name, content) => { mkdirSync(dirname(join(root, name)), { recursive: true }); writeFileSync(join(root, name), content); };
  try {
    write('tsconfig.json', '{"compilerOptions":{"strict":true,"module":"esnext","moduleResolution":"bundler","jsx":"preserve","lib":["es2022","dom"],"types":[],"resolveJsonModule":true}}');
    write('jsx.d.ts', 'declare namespace JSX { interface IntrinsicElements { [name: string]: unknown } type Element = unknown }');
    write('client.ts', `
      export async function send(method: string, path: string, body?: unknown) { return await fetch(path, { method, body: JSON.stringify(body) }); }
      const query = (v: Record<string, string>) => { const t = new URLSearchParams(v).toString(); return t ? \`?\${t}\` : ''; };
      const BASE = '/api/things';
      const enc = encodeURIComponent;
      const post = (path: string, body: unknown) => send('POST', \`\${BASE}\${path}\`, body);
      export const api = {
        list: (v: Record<string, string>) => send('GET', \`\${BASE}\${query(v)}\`),
        one: (id: string) => send('GET', \`\${BASE}/\${enc(id)}\`),
        save: (id: string | null, body: unknown) => send(id ? 'PUT' : 'POST', id ? \`\${BASE}/\${id}\` : BASE, body),
        act: (id: string, action: 'pause' | 'resume') => post(\`/\${id}/\${action}\`, {}),
        unused: (id: string) => send('DELETE', \`\${BASE}/\${id}\`),
      };
      export const run = { start: () => send('POST', '/api/run/start'), stop: () => send('POST', '/api/run/stop') };`);
    write('meta.json', '{"route":"/api/books"}');
    write('engine.tsx', 'export function FormPage(props: { metadata: { route: string }; canUpdate?: boolean; canDelete?: boolean }) { return <p>{props.metadata.route}</p>; }');
    write('page.tsx', `
      import { api, run, send } from './client';
      import { FormPage } from './engine';
      import meta from './meta.json';
      const FILES = '/api/file';
      const fileOf = (id: string) => \`\${FILES}/\${id}\`;
      function Row({ id, kind }: { id: string; kind: 'pause' | 'resume' }) { return <button onClick={() => api.act(id, kind)}>x</button>; }
      function load(options: { method?: string } = {}) { return fetch('/api/plain', { method: options.method ?? 'GET' }); }
      export default function Page({ what }: { what: 'start' | 'stop' }) {
        void api.list({}); void load(); const save = { fn: api.save }; void save; void run[what](); void send('GET', '/api/wrong');
        return <div><Row id="1" kind="pause" /><FormPage metadata={meta} canUpdate={what === 'start'} canDelete={false} /><a href="/api/file/1">file</a><a href={fileOf('1')}>file</a><a href="/things">page</a><button onClick={() => window.open(\`\${FILES}/1\`)}>file</button></div>;
      }
      export function Forgotten() { void api.one('1'); return null; }`);
    write('main.tsx', "const page = () => import('./page');\nvoid page;");
    const app = { root, tsconfig: join(root, 'tsconfig.json'), files: ['jsx.d.ts', 'main.tsx'].map((f) => join(root, f)), entries: [join(root, 'main.tsx')], seeds: [{ name: 'fetch', read: viaFetch }], engine: { FormPage: [['GET', '/{}'], ['PUT', '/{}', 'canUpdate'], ['DELETE', '/{}', 'canDelete']] } };
    const web = readCalls(app);
    const names = [...new Set(web.calls.map((c) => `${c.method} ${c.path}`))].sort();
    const expect = (what, given, wanted) => { if (JSON.stringify(given) !== JSON.stringify(wanted)) throw new Error(`self-test: ${what}\n  given:  ${JSON.stringify(given)}\n  wanted: ${JSON.stringify(wanted)}`); };
    expect('the calls of the made-up application (one of an unused client function and one of an unused component are left out)', names, [
      'GET /api/books/{}', 'GET /api/plain', 'GET /api/things', 'GET /api/wrong', 'POST /api/run/start', 'POST /api/run/stop', 'POST /api/things', 'POST /api/things/1/pause', 'POST /api/things/{}', 'PUT /api/books/{}', 'PUT /api/things', 'PUT /api/things/{}']);
    const endpoints = readEndpoints(['GET /api/things/', 'GET /api/things/{id:guid}', 'POST /api/things', 'PUT /api/things/{id:guid}', 'DELETE /api/things/{id:guid}', 'POST /api/things/{id:guid}/pause', 'POST /api/things/{id:guid}/resume', 'GET /api/books/{id:guid} generated',
      'PUT /api/books/{id:guid} generated', 'GET /api/plain', 'POST /api/run/start', 'POST /api/run/stop', 'GET /api/rows generated', 'POST /api/phone'].join('\n'));
    const check = (list, phone = []) => compare({ endpoints, web: web.calls, phone, links: web.links, groups: readList(list) }).failures;
    const phone = [{ method: 'POST', path: '/api/phone', at: 'app' }];
    const good = '[phone] the app\nPOST /api/phone\n[generated] rows\nGET /api/rows\n[1.3] later\nPOST /api/things/{id:guid}/resume\nDELETE /api/things/{id:guid}\n[related] elsewhere\nGET /api/things/{id:guid}\n';
    const always = check(good, phone);
    expect('a wrong address and a plain link are always found', always.map((f) => f.replace(/ \(.*| links.*/, '').replace(/(:\d+)+$/, '')).sort(), ['page.tsx', 'page.tsx', 'page.tsx', 'web: GET /api/wrong']);
    const more = (what, list, words, calls = phone) => { const found = check(list, calls).filter((f) => !always.includes(f)); if (found.length !== 1 || !found[0].includes(words)) throw new Error(`self-test: ${what}: expected one finding with "${words}", got ${JSON.stringify(found)}`); };
    more('an endpoint nobody calls', good.replace('DELETE /api/things/{id:guid}\n', ''), 'DELETE /api/things/{id:guid}: no page calls it.');
    more('one the phone calls says so', good.replace('POST /api/phone\n', ''), '(the phone app does)');
    more('a line for an endpoint a page calls', `${good}GET /api/plain\n`, 'a page calls it now');
    more('a line for an endpoint that is gone', `${good}GET /api/gone\n`, 'no such endpoint any more');
    more('a line that stands twice', `${good}GET /api/rows\n`, 'stands twice');
    more('a phone line the phone does not call', good, 'the phone app does not call it', []);
    more('a hand-written endpoint among the generated reads', good.replace('[1.3] later\nPOST /api/things/{id:guid}/resume\n', 'POST /api/things/{id:guid}/resume\n[1.3] later\n'), 'resume is listed as [generated]');
    expect('while a slice is building pages, a line that got its page is only noted', check(`${good}[S1.95] being built\nGET /api/plain\n`, phone), always);
  } finally { rmSync(root, { recursive: true, force: true }); }
  console.log('endpoint-pages self-test: passed');
}

const LIST = join(REPO, 'build/endpoints-without-page.txt');
const main = async () => {
  const arg = (name) => { const i = process.argv.indexOf(name); return i < 0 ? null : process.argv[i + 1]; };
  if (process.argv.includes('--self-test')) { selfTest(); return; }
  const from = arg('--endpoints');
  if (!from) { console.error('usage: node build/endpoint-pages.mjs --endpoints <file> | --self-test'); process.exit(2); }
  const endpoints = readEndpoints(readFileSync(from, 'utf8'));
  if (endpoints.length < 1500) throw new Error(`only ${endpoints.length} endpoints in ${from}: the list of the server is not complete`);
  // The same reading of the source also answers what every page asks for: does each shipped role that opens it hold those rights? (role-pages.mjs, R-3267)
  const forRoles = arg('--roles') ? await import('./role-pages.mjs') : null;
  const roles = forRoles?.readRoles(readFileSync(arg('--roles'), 'utf8'));
  const web = readCalls(webApplication(), forRoles ? forRoles.roleOptions(roles) : {});
  const phone = readCalls(phoneApplication());
  if (process.argv.includes('--calls')) for (const [name, r] of [['web', web], ['phone', phone]]) for (const c of r.calls) console.log(name, c.method, c.path, c.at);
  const result = compare({ endpoints, web: web.calls, phone: phone.calls, links: web.links, groups: readList(readFileSync(arg('--list') ?? LIST, 'utf8')) });
  console.log(`${endpoints.length} endpoints; ${result.byWeb.size} called by a page, ${result.byPhone.size} by the phone app, ${result.listed.size} on the reviewed list (${web.reached} of ${web.files} web files reached).`);
  for (const n of result.notes) console.log(`note: ${n}`);
  for (const f of result.failures) console.error(f);
  if (forRoles) {
    const answer = forRoles.checkRoles({ pages: web.pages, endpoints, roles });
    console.log(`${web.pages.length} pages and tiles compared with ${roles.size} shipped roles; ${answer.findings.length} rights are missing somewhere, each reviewed or named here.`);
    if (process.argv.includes('--findings')) for (const f of answer.findings) console.log(`${f.page} ${f.permission} ${f.roles.join(' ')}\t${f.asks ? 'asks for it itself; ' : ''}${f.at}`);
    for (const f of answer.failures) console.error(f);
    result.failures.push(...answer.failures);
  }
  if (result.failures.length) { console.error(`\n${result.failures.length} finding(s). What to do: docs/runbooks/endpoint-pages.md`); process.exit(1); }
};
if (process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1])) main().catch((e) => { console.error(e); process.exit(1); }); // not awaited: role-pages.mjs imports this file
