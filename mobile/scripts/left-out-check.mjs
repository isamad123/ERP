// What a release leaves out of React Native (apps/app/left-out.js, S1.81e R-2261) must not be asked for by any module of the finished bundle: the app's own, or a library's after an update. A
// module left out is empty at run time, so a component it held would be missing only on the phone. Reads the sources size-report.mjs lists; used by budget.mjs --features (CI).
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';

const { REACT_NATIVE } = createRequire(import.meta.url)('../apps/app/left-out.js');
const bare = (code) => code.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:'"])\/\/.*$/gm, '$1');

/** Problems of one module's text: a component left out by name, or React Native taken whole (then nobody can tell what is used). */
export function leftOutProblems(path, text) {
  const code = bare(text);
  const problems = [];
  for (const [, types, names] of code.matchAll(/(?:import|export)\s+(type\s+)?\{([^}]*)\}\s*from\s*['"]react-native['"]/g)) {
    if (types) continue;
    for (const part of names.split(',').map((n) => n.trim()).filter((n) => n && !n.startsWith('type '))) if (REACT_NATIVE[part.split(/\s+as\s+/)[0]]) problems.push(`${path} uses ${part}, which a release leaves out`);
  }
  for (const [, name] of code.matchAll(/require\(\s*['"]react-native['"]\s*\)\s*\.\s*(\w+)/g)) if (REACT_NATIVE[name]) problems.push(`${path} uses ${name}, which a release leaves out`);
  if (/import\s*\*\s*as\s+\w+\s+from\s*['"]react-native['"]|import\s+(?!type\b)\w+\s*(?:,\s*\{[^}]*\}\s*)?from\s*['"]react-native['"]|import\(\s*['"]react-native['"]\s*\)|export\s*\*\s*from\s*['"]react-native['"]|require\(\s*['"]react-native['"]\s*\)(?!\s*\.)/.test(code)) problems.push(`${path} takes react-native whole: name what it needs (apps/app/left-out.js)`);
  return problems;
}

/** Every module of the bundle but React Native's own; the parts left out must not be in it either. */
export function bundleProblems(paths, read = (p) => readFileSync(p, 'utf8')) {
  const foreign = paths.filter((p) => /\.(jsx?|tsx?|mjs)$/.test(p) && !/node_modules\/(react-native|@react-native)\//.test(p));
  const there = Object.entries(REACT_NATIVE).filter(([, module]) => paths.some((p) => p.includes(`/react-native/${module.slice(2)}.`))).map(([name]) => `${name} is in the bundle although a release leaves it out`);
  return [...there, ...foreign.flatMap((p) => leftOutProblems(p, read(p)))];
}
