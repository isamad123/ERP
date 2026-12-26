// What a release bundle leaves out (apps/app/metro.config.js) must never be needed by the app: a module left out is empty at run time while the type check still knows its names (S1.76a, R-1971).
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';

const root = process.cwd();
const from = createRequire(join(root, 'apps/app/package.json'));
const build = dirname(from.resolve('expo-sqlite'));

function sources(folder: string): string[] {
  return readdirSync(folder).filter((f) => f !== 'node_modules' && f !== 'dist' && f !== 'android').flatMap((f) => {
    const path = join(folder, f);
    if (statSync(path).isDirectory()) return sources(path);
    return /\.tsx?$/.test(f) && !f.includes('.test.') ? [path] : [];
  });
}

describe('modules a release leaves out', () => {
  const config = from('./metro.config.js') as { resolver: { resolveRequest: (context: unknown, name: string, platform: string) => { type: string } } };
  const resolve = (dev: boolean, origin: string, name: string) =>
    config.resolver.resolveRequest({ dev, originModulePath: origin, resolveRequest: () => ({ type: 'sourceFile' }) }, name, 'android').type;

  it('R-1971: only expo-sqlite\'s front door loses its React provider, and only in a release', () => {
    expect(readFileSync(join(build, 'index.js'), 'utf8')).toContain("export * from './hooks';"); // still the way the library brings it along
    expect(resolve(false, join(build, 'index.js'), './hooks')).toBe('empty');
    expect(resolve(false, join(build, 'index.js'), './SQLiteDatabase')).not.toBe('empty');
    expect(resolve(false, join(root, 'node_modules/expo/build/index.js'), './hooks')).not.toBe('empty');
    expect(resolve(true, join(build, 'index.js'), './hooks')).not.toBe('empty');
  });

  it('R-1971: the app and its device test use nothing of the provider, and no other module of the library does', () => {
    const names = [...readFileSync(join(build, 'hooks.js'), 'utf8').matchAll(/export (?:const|(?:async )?function) (\w+)/g)].map((m) => m[1] as string);
    expect(names).toEqual(expect.arrayContaining(['SQLiteProvider', 'useSQLiteContext']));
    const used = new RegExp(`\\b(${names.join('|')})\\b`);
    const app = [...sources(join(root, 'apps/app')), ...sources(join(root, 'packages'))];
    expect(app.length).toBeGreaterThan(100);
    expect(app.filter((f) => used.test(readFileSync(f, 'utf8')))).toEqual([]);
    expect(readdirSync(build).filter((f) => f.endsWith('.js') && f !== 'index.js' && readFileSync(join(build, f), 'utf8').includes("'./hooks'"))).toEqual([]);
  });

  it('S1.81e, R-2261: React Native\'s front door loses the lists, touchables and the iOS push module, and only in a release; what Modal needs of the lists stays', () => {
    const door = join(root, 'node_modules/react-native/index.js');
    const { REACT_NATIVE } = from('./left-out.js') as { REACT_NATIVE: Record<string, string> };
    const text = readFileSync(door, 'utf8');
    for (const [name, module] of Object.entries(REACT_NATIVE)) {
      expect(text).toMatch(new RegExp(`(get ${name}\\(\\)|'${name}', \\{\\s*configurable: true,\\s*get\\(\\))[^}]*require\\('${module.replace(/[.]/g, '\\.')}'\\)`)); // still the way the library brings it along
      expect([name, resolve(false, door, module), resolve(true, door, module)]).toEqual([name, 'empty', 'sourceFile']);
    }
    for (const kept of ['./Libraries/Components/ScrollView/ScrollView', './Libraries/Modal/Modal', './Libraries/Components/Pressable/Pressable']) expect(resolve(false, door, kept)).toBe('sourceFile');
    const lists = join(root, 'node_modules/@react-native/virtualized-lists/index.js');
    expect([resolve(false, lists, './Lists/VirtualizedList'), resolve(false, lists, './Lists/VirtualizedListContext')]).toEqual(['empty', 'sourceFile']);
  });

  it('S1.81e, R-2261: neither the app nor a module that asks for react-native names one of them; the check of the finished bundle finds each way of asking', async () => {
    const { bundleProblems, leftOutProblems } = (await import(join(root, 'scripts/left-out-check.mjs'))) as { bundleProblems: (paths: string[], read?: (p: string) => string) => string[]; leftOutProblems: (path: string, text: string) => string[] };
    expect(bundleProblems([...sources(join(root, 'apps/app')), ...sources(join(root, 'packages'))])).toEqual([]);
    for (const bad of ["import { View, FlatList } from 'react-native';", "import { TouchableOpacity as T } from 'react-native';", "const L = require('react-native').SectionList;", "import * as RN from 'react-native';", "const { X } = require('react-native');",
      "import RN from 'react-native';", "import RN, { View } from 'react-native';", "const RN = await import('react-native');"]) {
      expect(leftOutProblems('x.js', bad)).toHaveLength(1);
    }
    for (const good of ["import type { FlatList } from 'react-native';", "import { View, type FlatListProps } from 'react-native';", "// import { FlatList } from 'react-native';", "import { ScrollView } from 'react-native';"]) expect(leftOutProblems('x.js', good)).toEqual([]);
    expect(bundleProblems(['/m/node_modules/react-native/Libraries/Lists/FlatList.js'], () => '')).toHaveLength(1);
  });
});
