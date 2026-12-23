#!/usr/bin/env node
// Release package of the Android app (S1.65a item 2 and 3): generates the Android project with `expo prebuild` (the folder is not in git), builds
// the release APK for one ABI with the DEBUG signing key of the template (never a store key: no signing material is ever in the repository),
// and lists the resolved native libraries for scripts/native-check.mjs. Needs the Android SDK (ANDROID_HOME) and a JDK 17 or 21.
import { spawnSync } from 'node:child_process';
import { readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { mergedManifestProblems, mergedSecurityProblems } from './permissions.mjs';

const app = join(dirname(fileURLToPath(import.meta.url)), '..', 'apps', 'app');
const sdk = process.env.ANDROID_HOME ?? process.env.ANDROID_SDK_ROOT;
if (!sdk) { console.error('ANDROID_HOME is not set'); process.exit(2); }
const run = (command, args, cwd, capture = false) => {
  const r = spawnSync(command, args, { cwd, stdio: capture ? ['ignore', 'pipe', 'inherit'] : 'inherit', env: { ...process.env, ANDROID_HOME: sdk, ANDROID_SDK_ROOT: sdk }, encoding: 'utf8' });
  if (r.status !== 0) process.exit(r.status ?? 1);
  return r.stdout;
};

// The theme and catalogues are generated from committed sources and are not in git.
run('pnpm', ['run', 'prepare-sources'], join(app, '..', '..'));
run('pnpm', ['exec', 'expo', 'prebuild', '--platform', 'android', '--no-install', '--clean'], app);
const android = join(app, 'android');
writeFileSync(join(android, 'local.properties'), `sdk.dir=${sdk}\n`);
run('./gradlew', ['assembleRelease', '--no-daemon', '--console=plain', '-PreactNativeArchitectures=arm64-v8a'], android);
// S1.68a (R-1015): the merged manifest of the release package never declares background location.
const merged = (function find(dir) {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) { const hit = find(path); if (hit) return hit; }
    else if (name === 'AndroidManifest.xml' && /merged_manifests?[/\\]release/.test(path)) return path;
  }
  return null;
})(join(android, 'app', 'build', 'intermediates'));
if (!merged) { console.error('the merged release manifest was not found'); process.exit(1); }
const manifest = readFileSync(merged, 'utf8');
const permissionProblems = mergedManifestProblems(manifest);
if (permissionProblems.length) { console.error('location permissions FAILED:\n  ' + permissionProblems.join('\n  ')); process.exit(1); }
// S1.76b (MSEC-01, -03, -18): only reviewed permissions and exported parts, no backup, transfer, debugging or plain text in the package itself.
const securityProblems = mergedSecurityProblems(manifest);
if (securityProblems.length) { console.error('release package security FAILED:\n  ' + securityProblems.join('\n  ')); process.exit(1); }
const list = run('./gradlew', [':app:dependencies', '--configuration', 'releaseRuntimeClasspath', '--no-daemon', '--console=plain', '-q'], android, true);
writeFileSync(join(android, 'native-dependencies.txt'), list);
console.log('release package built: android/app/build/outputs/apk/release/app-release.apk');
