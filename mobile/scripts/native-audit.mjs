#!/usr/bin/env node
// Known vulnerabilities of the native libraries in the release package (slice S1.76b; FR-HRM-MSEC-17): `pnpm audit` sees only the JavaScript packages. Every library Gradle
// resolved (the list written by build-android.mjs) is looked up in the public OSV database with its version, and so is each C library compiled into one of them, which the
// Maven name does not reveal (`nativeSources` of native-dependencies.json). Any advisory fails the build unless it is in `acceptedAdvisories` with its reason, its register
// number and a last day; after that day it fails again. Fails closed: no list, no answer or an answer of another length is a failure. Only public library names and versions
// are sent. Usage: node scripts/native-audit.mjs <list> | --self-test
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const URL_BATCH = 'https://api.osv.dev/v1/querybatch';

/** `group:artifact` → the version that ships (Gradle writes `asked -> chosen` when another library asks for a newer one). */
export function resolvedVersions(text) {
  const found = new Map();
  for (const m of text.matchAll(/([a-zA-Z0-9._-]+:[a-zA-Z0-9._-]+)(?::(?:\{strictly )?([0-9][^\s},]*)\}?)?(?: -> (?:[a-zA-Z0-9._-]+:[a-zA-Z0-9._-]+:)?([0-9][^\s]*))?/g)) {
    const version = m[3] ?? m[2];
    if (version) found.set(`${m[1]}@${version}`, { name: m[1], version });
  }
  return [...found.values()];
}

/**
 * The questions for OSV: the Gradle libraries, then the C libraries inside them. Gradle's list does not show the carrier of a C library that another library links at build
 * time (`compileOnly`, yet its .so ships), so `declared` gives the text of the build file that names it: another version there is a problem of the configuration.
 */
export function questions(libraries, sources, declared) {
  const problems = [];
  for (const s of sources) if (!new RegExp(`['"]${s.artifact.replace(/[.]/g, '\\.')}['"]`).test(declared(s.declaredIn) ?? '')) problems.push(`${s.name}: ${s.declaredIn} does not name ${s.artifact} any more; update nativeSources in native-dependencies.json`);
  return {
    problems,
    list: [
      ...libraries.map((l) => ({ label: `${l.name}:${l.version}`, query: { package: { ecosystem: 'Maven', name: l.name }, version: l.version } })),
      ...sources.map((s) => ({ label: s.artifact, query: { package: { ecosystem: 'Maven', name: s.artifact.split(':').slice(0, 2).join(':') }, version: s.artifact.split(':')[2] } })),
      ...sources.map((s) => ({ label: s.artifact, query: { package: { ecosystem: 'GIT', name: s.repository }, version: s.tag } })),
    ],
  };
}

/** What fails the build: an advisory nobody accepted, or one whose last day has passed. `today` is `yyyy-mm-dd`. */
export function auditProblems(list, results, accepted, today) {
  if (!Array.isArray(results) || results.length !== list.length) return ['the vulnerability database gave no usable answer'];
  const problems = [];
  results.forEach((r, i) => {
    if (r.next_page_token) problems.push(`${list[i].label}: the answer is not complete`);
    for (const v of r.vulns ?? []) {
      const a = accepted.find((x) => x.id === v.id && x.artifact === list[i].label);
      if (!a) problems.push(`${list[i].label}: ${v.id} (https://osv.dev/vulnerability/${v.id})`);
      else if (!a.reason || !a.register || !/^\d{4}-\d{2}-\d{2}$/.test(a.until ?? '')) problems.push(`${list[i].label}: ${v.id} is accepted without a reason, a register number or a last day`);
      else if (a.until < today) problems.push(`${list[i].label}: ${v.id} was accepted until ${a.until} (${a.register}); update the library or decide again`);
    }
  });
  return problems;
}

async function ask(queries) {
  let last;
  for (let attempt = 0; attempt < 4; attempt++) {
    if (attempt > 0) await new Promise((done) => setTimeout(done, 2000 * 2 ** attempt));
    try {
      const answer = await fetch(URL_BATCH, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ queries }), signal: AbortSignal.timeout(30_000) });
      if (answer.ok) return (await answer.json()).results;
      last = `status ${answer.status}`;
    } catch (error) {
      last = error instanceof Error ? error.message : 'no answer';
    }
  }
  throw new Error(`the vulnerability database could not be asked: ${last}`);
}

if (process.argv[2] === '--self-test') {
  const failures = [];
  const libs = resolvedVersions('+--- a.b:c:1.0\n|    \\--- d.e:f:2.0 -> 2.1 (*)\n+--- g.h:i -> 3.0\n+--- j.k:l:{strictly 4.0} -> 4.0 (c)\n+--- project :expo');
  if (libs.map((l) => `${l.name}:${l.version}`).join(' ') !== 'a.b:c:1.0 d.e:f:2.1 g.h:i:3.0 j.k:l:4.0') failures.push(`the list was read as ${JSON.stringify(libs)}`);
  const sources = [{ name: 'C', repository: 'https://example.org/c', tag: 'c-1', artifact: 'm.n:o:1.0-1', declaredIn: 'x/build.gradle' }];
  const file = (name) => (name === 'x/build.gradle' ? "compileOnly 'm.n:o:1.0-1'" : null);
  const q = questions(libs, sources, file);
  if (q.problems.length !== 0 || q.list.length !== 6) failures.push('the questions are wrong');
  if (questions(libs, [{ ...sources[0], artifact: 'm.n:o:1.0' }], file).problems.length !== 1) failures.push('an outdated C library entry was not caught');
  if (questions(libs, [{ ...sources[0], declaredIn: 'gone' }], file).problems.length !== 1) failures.push('a C library whose build file is gone was not caught');
  const hit = [{}, { vulns: [{ id: 'X-1' }] }, {}, {}, {}, {}];
  const accepted = [{ id: 'X-1', artifact: 'd.e:f:2.1', reason: 'r', register: 'R-1', until: '2027-01-31' }];
  if (auditProblems(q.list, hit, [], '2027-01-01').length !== 1) failures.push('an advisory was not caught');
  if (auditProblems(q.list, hit, accepted, '2027-01-31').length !== 0) failures.push('an accepted advisory was refused');
  if (auditProblems(q.list, hit, accepted, '2027-02-01').length !== 1) failures.push('an acceptance that ran out was not caught');
  if (auditProblems(q.list, hit, [{ ...accepted[0], reason: '' }], '2027-01-01').length !== 1) failures.push('an acceptance without a reason was not caught');
  if (auditProblems(q.list, hit, [{ ...accepted[0], artifact: 'a.b:c:1.0' }], '2027-01-01').length !== 1) failures.push('an acceptance for another library was used');
  if (auditProblems(q.list, undefined, [], '2027-01-01').length !== 1 || auditProblems(q.list, [{}], [], '2027-01-01').length !== 1) failures.push('a missing answer passed');
  if (failures.length) { console.error('native-audit self-test FAILED:\n  ' + failures.join('\n  ')); process.exit(1); }
  console.log('native-audit self-test passed');
} else {
  const config = JSON.parse(readFileSync(join(root, 'native-dependencies.json'), 'utf8'));
  const libraries = resolvedVersions(readFileSync(process.argv[2], 'utf8'));
  if (libraries.length < 50) { console.error(`only ${libraries.length} native libraries in the list: it could not be read`); process.exit(1); }
  const { problems, list } = questions(libraries, config.nativeSources, (name) => (existsSync(join(root, name)) ? readFileSync(join(root, name), 'utf8') : null));
  problems.push(...auditProblems(list, await ask(list.map((l) => l.query)), config.acceptedAdvisories, new Date().toISOString().slice(0, 10)));
  if (problems.length) { console.error('known vulnerabilities in the native libraries of the release package:\n  ' + problems.join('\n  ')); process.exit(1); }
  console.log(`native vulnerability check passed (${list.length} libraries asked, ${config.acceptedAdvisories.length} accepted advisories)`);
}
