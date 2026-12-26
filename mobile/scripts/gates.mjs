#!/usr/bin/env node
// Repository gates of the mobile workspace (S1.65a items 3 and 5; slice rule "no signing key is ever in the repository"):
//  1. no signing material (keystores, key files, store passwords) under mobile/ or tests/Mobile, tracked or not ignored;
//  2. the native dependency list names every library with a permissive licence (D-09);
//  3. no hard-coded host of a customer or the vendor in app source (the host is set at setup, R-622);
//  4. no build output (a `build/` or `.gradle/` folder) in the repository (S1.65b review M4);
//  5. background location is never asked for, and only the trail's own service takes positions in the foreground (S1.68a, R-1015; S1.81e, R-2260; scripts/permissions.mjs).
// `--self-test` proves each gate fails on a planted problem. The secret scan itself is gitleaks (CI).
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDownloadFailure } from './downloads.mjs';
import { BACKGROUND, TRAIL_SERVICE, mergedManifestProblems, permissionSourceProblems, transferProblems } from './permissions.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const repo = join(root, '..');
const PERMISSIVE = new Set(['MIT', 'Apache-2.0', 'BSD-2-Clause', 'BSD-3-Clause', 'ISC', 'Zlib', 'PostgreSQL', 'Public-Domain']);
// R-772 (product owner, 2026-12-14): a NAMED exception to D-09 for Firebase Cloud Messaging and the Google Play services it needs, for push messaging only.
// The exception is these groups and nothing else: no Analytics, Crashlytics, ML Kit or any other Google service (scripts/native-check.mjs also refuses those artefacts).
export const PUSH_EXCEPTION = 'Named-exception-R-772';
export const PUSH_GROUPS = new Set(['com.google.firebase', 'com.google.android.gms', 'com.google.android.datatransport']);

export function signingProblems(files) {
  return files.filter((f) => /\.(jks|keystore|p12|pfx|pem|key)$/i.test(f) || /(^|\/)(keystore|signing)\.properties$/i.test(f)).map((f) => `signing material in the repository: ${f}`)
    .concat(files.filter((f) => /\.(gradle|properties)$/.test(f)).flatMap((f) => {
      const text = readFileSync(join(repo, f), 'utf8');
      return /(storePassword|keyPassword)\s*[=:]\s*['"]?[^\s'"$]/.test(text) ? [`a store or key password is written in ${f}`] : [];
    }));
}

export function nativeProblems(list) {
  const problems = [];
  for (const d of [...list.dependencies, ...(list.gradleGroups ?? []).map((g) => ({ name: g.group, licence: g.licence, evidence: g.evidence, group: g.group, exception: g.exception }))]) {
    if (!d.name || !d.licence || !d.evidence) problems.push(`native dependency needs name, licence and evidence: ${JSON.stringify(d)}`);
    else if (d.licence === PUSH_EXCEPTION) {
      if (d.exception !== 'R-772' || !PUSH_GROUPS.has(d.group)) problems.push(`${d.name}: the R-772 exception covers only ${[...PUSH_GROUPS].join(', ')}`);
    } else if (!PERMISSIVE.has(d.licence)) problems.push(`${d.name}: licence ${d.licence} is not on the D-09 list`);
  }
  return problems;
}

export function hostProblems(files) {
  return files.filter((f) => /^mobile\/(apps|packages)\/[^]*\/src\/[^]*\.(ts|tsx)$/.test(f) && !/\.test\.tsx?$/.test(f)).flatMap((f) => {
    const text = readFileSync(join(repo, f), 'utf8');
    return /https?:\/\/(?!localhost|127\.0\.0\.1|www\.w3\.org|schemas\.)[a-z0-9.-]+\.[a-z]{2,}/i.test(text) ? [`a host name is written in ${f}`] : [];
  });
}

export function buildOutputProblems(files) {
  return files.filter((f) => /(^|\/)(build|\.gradle)\//.test(f)).map((f) => `build output in the repository: ${f}`);
}

function tracked() {
  const out = execFileSync('git', ['ls-files', '--cached', '--others', '--exclude-standard', 'mobile', 'tests/Mobile'], { cwd: repo, encoding: 'utf8' });
  return out.split('\n').filter(Boolean);
}

if (process.argv[2] === '--self-test') {
  const failures = [];
  if (signingProblems(['mobile/apps/app/release.jks']).length !== 1) failures.push('a keystore file was not caught');
  if (nativeProblems({ dependencies: [{ name: 'x', licence: 'GPL-3.0-only', evidence: 'e' }] }).length !== 1) failures.push('a GPL library was not caught');
  if (nativeProblems({ dependencies: [{ name: 'x', licence: 'MIT' }] }).length !== 1) failures.push('a library without evidence was not caught');
  if (nativeProblems({ dependencies: [], gradleGroups: [{ group: 'com.google.mlkit', licence: PUSH_EXCEPTION, exception: 'R-772', evidence: 'e' }] }).length !== 1) failures.push('the push exception covered ML Kit');
  if (nativeProblems({ dependencies: [], gradleGroups: [{ group: 'com.google.firebase', licence: PUSH_EXCEPTION, evidence: 'e' }] }).length !== 1) failures.push('the push exception was accepted without its ruling');
  if (nativeProblems({ dependencies: [], gradleGroups: [{ group: 'com.google.firebase', licence: PUSH_EXCEPTION, exception: 'R-772', evidence: 'e' }] }).length !== 0) failures.push('the push exception was refused for Firebase');
  if (buildOutputProblems(['mobile/apps/app/modules/erp-security/android/build/outputs/aar/x.aar', 'mobile/scripts/build-android.mjs']).length !== 1) failures.push('a build output folder was not caught');
  if (permissionSourceProblems({ android: { blockedPermissions: [] } }, {}).length !== 1) failures.push('an app.json that does not block background location was not caught');
  if (permissionSourceProblems({ android: { blockedPermissions: [BACKGROUND] } }, { 'x/AndroidManifest.xml': `<uses-permission android:name="${BACKGROUND}" />` }).length !== 1) failures.push('a manifest asking for background location was not caught');
  const fine = '<uses-permission android:name="android.permission.ACCESS_FINE_LOCATION" />';
  const trail = `<uses-permission android:name="android.permission.FOREGROUND_SERVICE_LOCATION" /><service android:name="${TRAIL_SERVICE}" android:exported="false" android:foregroundServiceType="location" />`;
  if (mergedManifestProblems(`${fine}${trail}<uses-permission android:name="${BACKGROUND}" />`).length !== 1) failures.push('a merged manifest with background location was not caught');
  if (mergedManifestProblems(`${fine}${trail}<uses-permission android:name="${BACKGROUND}" tools:node="remove" />`).length !== 0) failures.push('a removed background permission was refused');
  // S1.81e, R-2260 and R-2272: the trail's service, and nobody else's
  for (const [text, trails, what] of [
    [`${fine}${trail.replace('"false"', '"true"')}`, true, 'a trail service other apps can start'],
    [`${fine}${trail.replace('Type="location"', 'Type="location|camera"')}`, true, 'a trail service of another type too'],
    [`${fine}${trail}<service android:name="some.library.Tracker" android:foregroundServiceType="location" />`, true, 'a library that takes positions'],
    [fine, true, 'a package that lost the trail service'], [`${fine}${trail}`, false, 'a trail service in a package without trails'],
  ]) if (mergedManifestProblems(text, trails).length !== 1) failures.push(`${what} was not caught`);
  if (mergedManifestProblems(fine, false).length !== 0) failures.push('a package without trails was refused');
  const own = { android: { blockedPermissions: [BACKGROUND] } };
  if (permissionSourceProblems(own, { 'apps/app/modules/erp-trail/AndroidManifest.xml': trail }).length !== 0) failures.push('the trail module was refused');
  if (permissionSourceProblems(own, { 'apps/app/modules/other/AndroidManifest.xml': trail }).length !== 1) failures.push('another module with a foreground location service was not caught');
  // R-1803: the backup and transfer rules of the release package (checked after the build by scripts/build-android.mjs)
  const places = ['root', 'file', 'database', 'sharedpref', 'external', 'device_root', 'device_file', 'device_database', 'device_sharedpref'].map((d) => `<exclude domain="${d}" path="." />`).join('');
  const rules = `<data-extraction-rules><cloud-backup>${places}</cloud-backup><device-transfer>${places}</device-transfer></data-extraction-rules>`;
  const closed = '<application android:allowBackup="false" android:dataExtractionRules="@xml/erp_no_transfer">';
  if (transferProblems(closed, rules).length !== 0) failures.push('good backup rules were refused');
  for (const [m, r] of [[closed.replace('"false"', '"true"'), rules], [closed.replace('erp_no_transfer', 'secure_store_data_extraction_rules'), rules], [`<!-- ${closed} --><application android:allowBackup="false">`, rules],
    [closed, rules.replace(/<device-transfer>.*<\/device-transfer>/, '')], [closed, rules.replace('<exclude domain="database" path="." />', '')], [closed, rules.replace('</device-transfer>', '<include domain="file" path="." /></device-transfer>')]]) {
    if (transferProblems(m, r).length !== 1) failures.push(`weaker backup rules were not caught once: ${m} ${r}`);
  }
  // R-2204: the phone build is tried again after a failed download only
  for (const text of ["Plugin [id: 'x', version: '1.0.0'] was not found in any of the following sources:", "Could not GET 'https://repo.example/x.pom'. Received status code 503 from server", 'Could not resolve com.example:x:1.0'])
    if (!isDownloadFailure(text)) failures.push(`a failed download was not recognised: ${text}`);
  for (const text of ["Execution failed for task ':app:compileReleaseKotlin'. Compilation error. See log for more details", ''])
    if (isDownloadFailure(text)) failures.push(`a build error was taken for a failed download: ${text}`);
  if (failures.length) { console.error('gates self-test FAILED:\n  ' + failures.join('\n  ')); process.exit(1); }
  console.log('gates self-test passed');
} else {
  const files = tracked();
  const list = JSON.parse(readFileSync(join(root, 'native-dependencies.json'), 'utf8'));
  const manifests = Object.fromEntries(files.filter((f) => f.endsWith('AndroidManifest.xml') && !f.startsWith('mobile/apps/app/android/')).map((f) => [f, readFileSync(join(repo, f), 'utf8')]));
  const expo = JSON.parse(readFileSync(join(root, 'apps', 'app', 'app.json'), 'utf8')).expo;
  const problems = [...signingProblems(files.filter((f) => !f.startsWith('mobile/apps/app/android/'))), ...nativeProblems(list), ...hostProblems(files), ...buildOutputProblems(files),
    ...permissionSourceProblems(expo, manifests)];
  if (problems.length) { console.error('mobile gates FAILED:\n  ' + problems.join('\n  ')); process.exit(1); }
  console.log(`mobile gates passed (${files.length} files, ${list.dependencies.length + list.gradleGroups.length} native dependencies, ${relative(repo, root)})`);
}
