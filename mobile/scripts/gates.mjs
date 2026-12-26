#!/usr/bin/env node
// Repository gates of the mobile workspace (S1.65a items 3 and 5; slice rule "no signing key is ever in the repository"):
//  1. no signing material (keystores, key files, store passwords) under mobile/ or tests/Mobile, tracked or not ignored;
//  2. the native dependency list names every library with a permissive licence (D-09);
//  3. no hard-coded host of a customer or the vendor in app source (the host is set at setup, R-622);
//  4. no build output (a `build/` or `.gradle/` folder) in the repository (S1.65b review M4);
//  5. background location is never asked for, and only the trail's own service takes positions in the foreground (S1.68a, R-1015; S1.81e, R-2260; scripts/permissions.mjs);
//  6. the security rules of the app's own code, configuration and lockfile (S1.76b, R-2310; scripts/security.mjs).
// `--self-test` proves each gate fails on a planted problem. The secret scan itself is gitleaks (CI).
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { isDownloadFailure } from './downloads.mjs';
import { BACKGROUND, TRAIL_SERVICE, mergedManifestProblems, mergedSecurityProblems, permissionSourceProblems, transferProblems } from './permissions.mjs';
import { configProblems, packageProblems, sourceProblems } from './security.mjs';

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
  // S1.76b: each security rule on a planted problem, and a clean example of each kind that must pass
  const src = 'mobile/apps/app/src/leave/x.ts';
  const planted = {
    'a token in plain storage': { [src]: "import * as FS from 'expo-file-system';" },
    'the secure store used elsewhere': { [src]: "const s = require('expo-secure-store');" },
    'a session key read elsewhere': { [src]: "keys.get('erp.session.refresh')" },
    'the database key read elsewhere': { [src]: "keys.get('erp.db.key')" },
    'a second database': { [src]: "db.openDatabaseAsync('x.db')" },
    'console output': { [src]: 'console.log(session)' },
    'the storage rule switched off': { [src]: '// eslint-disable-next-line no-restricted-imports' },
    "the framework's push service": { [src]: 'Notifications.getExpoPushTokenAsync()' },
    'code from text': { [src]: 'new Function(answer)' },
    'a native log line': { 'mobile/apps/app/modules/m/X.kt': 'Log.d("erp", token)' },
    'a trust manager': { 'mobile/apps/app/modules/m/X.kt': 'object : X509TrustManager {' },
    'plain native storage': { 'mobile/apps/app/modules/m/X.kt': 'context.getSharedPreferences("a", 0)' },
    'a hardware identifier': { 'mobile/apps/app/modules/m/X.kt': 'Settings.Secure.ANDROID_ID' },
  };
  for (const [what, files] of Object.entries(planted)) if (sourceProblems(files).length !== 1) failures.push(`${what} was not caught`);
  if (sourceProblems({ [src]: "// console.log is not used, see 'erp.session.x'\nconst url = 'https://x';", 'mobile/apps/app/src/leave/x.test.ts': 'console.log(1)' }).length !== 0) failures.push('a comment or a test was refused');
  // A module's `checks/` program runs on the build machine only (S1.81e); the same line in the module itself is caught.
  for (const [folder, n] of [['checks/src', 0], ['android/src/main/java', 1]]) if (sourceProblems({ [`mobile/apps/app/modules/erp-trail/${folder}/A.kt`]: 'println("x")' }).length !== n) failures.push(`log output in ${folder} was judged wrongly`);
  const goodExpo = { android: { allowBackup: false }, plugins: [['expo-sqlite', { useSQLCipher: true }], './plugins/erp-security.js'] };
  const goodNet = '<network-security-config><base-config cleartextTrafficPermitted="false"><trust-anchors><certificates src="system" /></trust-anchors></base-config></network-security-config>';
  const goodHttp = '.followRedirects(false).followSslRedirects(false)';
  if (configProblems(goodExpo, goodNet, goodHttp).length !== 0) failures.push('the good configuration was refused');
  if (configProblems({}, '', '').length !== 6) failures.push('an empty configuration was not caught in each rule');
  for (const bad of [goodNet.replace('system', 'user'), goodNet.replace('"false"', '"true"'), goodNet.replace('</base-config>', '</base-config><domain-config cleartextTrafficPermitted="false"/>'), goodNet.replace('</network', '<debug-overrides/></network')]) {
    if (configProblems(goodExpo, bad, goodHttp).length === 0) failures.push(`a weaker network rule was not caught: ${bad.slice(0, 90)}`);
  }
  const lock = Array.from({ length: 60 }, (_, i) => `  pkg${i}@1.0.0:`).join('\n');
  if (packageProblems(lock).length !== 0) failures.push('a clean lockfile was refused');
  if (packageProblems(`${lock}\n  '@react-native-async-storage/async-storage@2.0.0':\n  '@sentry/react-native@6.0.0(react@19)':\n  expo-updates@1.0.0(expo@58):`).length !== 3) failures.push('a denied package was not caught');
  if (packageProblems('').length !== 1) failures.push('an unreadable lockfile passed');
  const goodManifest = '<uses-permission android:name="android.permission.CAMERA" /><application android:allowBackup="false" android:usesCleartextTraffic="false" android:networkSecurityConfig="@xml/network_security_config" android:dataExtractionRules="@xml/erp_no_transfer"><activity android:name="com.miworx.erpplatform.mobile.MainActivity" android:exported="true" android:taskAffinity="">';
  if (mergedSecurityProblems(goodManifest).length !== 0) failures.push(`a good merged manifest was refused: ${mergedSecurityProblems(goodManifest).join('; ')}`);
  for (const bad of [goodManifest.replace('CAMERA', 'READ_CONTACTS'), goodManifest.replace('allowBackup="false"', 'allowBackup="true"'), goodManifest.replace('usesCleartextTraffic="false"', ''), goodManifest.replace('erp_no_transfer', 'secure_store_data_extraction_rules'),
    goodManifest.replace('<application', '<application android:debuggable="true"'), goodManifest.replace(' android:taskAffinity=""', ''), `${goodManifest}<service android:name="x.Y" android:exported="true">`,
    `${goodManifest}<receiver android:name="androidx.profileinstaller.ProfileInstallReceiver" android:exported="true">`]) {
    if (mergedSecurityProblems(bad).length !== 1) failures.push(`a weaker merged manifest was not caught once: ${mergedSecurityProblems(bad).join('; ') || bad}`);
  }
  // a line inside an XML comment is not there: it is neither refused nor taken for the permission it names
  if (mergedSecurityProblems(`${goodManifest}<!-- <uses-permission android:name="android.permission.READ_CONTACTS" />\n<service android:name="x.Y" android:exported="true"> -->`).length !== 0) failures.push('a commented-out line of a merged manifest was refused');
  if (mergedSecurityProblems(`<!-- a --><uses-permission android:name="android.permission.READ_CONTACTS" /><!-- b -->${goodManifest}`).length !== 1) failures.push('a permission between two comments was not caught');
  if (mergedManifestProblems('<!-- <uses-permission android:name="android.permission.ACCESS_FINE_LOCATION" /> -->', false).length !== 1) failures.push('a commented-out location permission was taken for a real one');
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
    ...permissionSourceProblems(expo, manifests),
    ...sourceProblems(Object.fromEntries(files.filter((f) => /\.(ts|tsx|kt|java)$/.test(f) && !f.startsWith('mobile/apps/app/android/')).map((f) => [f, readFileSync(join(repo, f), 'utf8')]))),
    ...configProblems(expo, readFileSync(join(root, 'apps', 'app', 'plugins', 'erp-security.js'), 'utf8'),
      readFileSync(join(root, 'apps/app/modules/erp-security/android/src/main/java/expo/modules/erpsecurity/ErpSecurityPackage.kt'), 'utf8')),
    ...packageProblems(readFileSync(join(root, 'pnpm-lock.yaml'), 'utf8'))];
  if (problems.length) { console.error('mobile gates FAILED:\n  ' + problems.join('\n  ')); process.exit(1); }
  console.log(`mobile gates passed (${files.length} files, ${list.dependencies.length + list.gradleGroups.length} native dependencies, ${relative(repo, root)})`);
}
