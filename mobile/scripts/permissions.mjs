// The location permission rule of the app (slice S1.68a item 6, FR-HRM-MOB-44, R-1015): a position is taken only in the foreground, at a punch. The app never declares
// ACCESS_BACKGROUND_LOCATION: app.json blocks it (so no library can bring it in), no source manifest asks for it, and the release package's merged manifest is checked after the
// build (scripts/build-android.mjs). The one exception to "only at a punch" is the work-time trail (S1.81e, R-2260): a visible foreground service of type `location`, the app's own, reachable by
// nobody else; no other library or manifest may bring one. So are its backup and transfer rules (R-1803). Used by scripts/gates.mjs (sources) and the build (merged manifest); `--self-test` of gates.mjs plants a problem of each kind.
export const BACKGROUND = 'android.permission.ACCESS_BACKGROUND_LOCATION';
export const TRAIL_SERVICE = 'expo.modules.erptrail.TrailService';
const TRAIL_PERMISSION = 'android.permission.FOREGROUND_SERVICE_LOCATION';
/** What a manifest really says: without comments (the badge library has four commented-out permissions) and without the lines a merge takes away. */
const live = (text) => text.replace(/<!--[\s\S]*?-->/g, '').replace(/<[^>]*tools:node="remove"[^>]*>/g, '');

/** Every service that may listen for positions in the foreground must be the trail's own, of that one type and closed to other apps. */
function serviceProblems(name, text) {
  return [...live(text).matchAll(/<service\b[^>]*>/g)].map((m) => m[0]).filter((s) => /foregroundServiceType="[^"]*location/.test(s)).flatMap((s) => {
    if (!s.includes(`android:name="${TRAIL_SERVICE}"`)) return [`${name} has another service that takes positions: ${s}`];
    return s.includes('android:foregroundServiceType="location"') && s.includes('android:exported="false"') ? [] : [`${name}: the trail service must be of type "location" only and not exported`];
  });
}

/** Problems of the app configuration (app.json's `expo`) and the source manifests (their text). */
export function permissionSourceProblems(expo, manifests) {
  const problems = [];
  const android = expo?.android ?? {};
  if (!(android.blockedPermissions ?? []).includes(BACKGROUND)) problems.push(`app.json must block ${BACKGROUND}`);
  if ((android.permissions ?? []).some((p) => p.endsWith('ACCESS_BACKGROUND_LOCATION'))) problems.push('app.json asks for background location');
  for (const [name, text] of Object.entries(manifests)) {
    if (/<uses-permission[^>]*ACCESS_BACKGROUND_LOCATION/.test(text)) problems.push(`${name} declares background location`);
    if (live(text).includes(TRAIL_PERMISSION) && !name.includes('modules/erp-trail/')) problems.push(`${name} asks for a foreground location service (only the trail module may)`);
    problems.push(...serviceProblems(name, text));
  }
  return problems;
}

/** Every permission the release package may ask for (S1.76b, MSEC-18). A library that brings another one fails the build until somebody decides. */
export const ALLOWED_PERMISSIONS = new Set([
  'android.permission.INTERNET', 'android.permission.ACCESS_NETWORK_STATE',
  'android.permission.CAMERA', // photographs the person takes, and the setup code
  'android.permission.ACCESS_FINE_LOCATION', 'android.permission.ACCESS_COARSE_LOCATION', // one foreground fix at a punch or a task event
  'android.permission.USE_BIOMETRIC', 'android.permission.USE_FINGERPRINT', // the unlock prompt
  'android.permission.POST_NOTIFICATIONS', 'com.google.android.c2dm.permission.RECEIVE', 'android.permission.VIBRATE', // push (R-772)
  'android.permission.RECEIVE_BOOT_COMPLETED', 'android.permission.WAKE_LOCK', 'android.permission.FOREGROUND_SERVICE', // WorkManager's own, and the trail's
  TRAIL_PERMISSION, // the work-time trail (S1.81e, R-2260): there exactly when its service is, see mergedManifestProblems
]);
/** The unread count on the launcher's icon of several phone makers (expo-notifications); they open nothing of the person's. */
const BADGE = /^(com\.(sec\.android\.provider\.badge|htc\.launcher|sonyericsson\.home|sonymobile\.home|anddoes\.launcher|majeur\.launcher|huawei\.android\.launcher|oppo\.launcher)\.permission\.[A-Z_]+|android\.permission\.READ_APP_BADGE|me\.everything\.badger\.permission\.BADGE_COUNT_(READ|WRITE))$/;
/** Exported components other than the app's own first screen: each is guarded by a permission only the system or an adb shell holds. */
export const GUARDED_EXPORTS = {
  'androidx.work.impl.background.systemjob.SystemJobService': 'android.permission.BIND_JOB_SERVICE',
  'androidx.work.impl.diagnostics.DiagnosticsReceiver': 'android.permission.DUMP',
  'androidx.profileinstaller.ProfileInstallReceiver': 'android.permission.DUMP',
  'com.google.firebase.iid.FirebaseInstanceIdReceiver': 'com.google.android.c2dm.permission.SEND',
};

/**
 * What the release package lets other apps, a computer or a network do (S1.76b; MSEC-01, -03, -18): only the listed permissions; nothing exported but the first screen and the
 * guarded components above; that screen cannot be joined by another app's task; no debugging, no plain-text traffic, no backup and no transfer to a new phone.
 */
export function mergedSecurityProblems(manifest, applicationId = 'com.miworx.erpplatform.mobile') {
  const text = live(manifest);
  const problems = [];
  const removed = (tag) => /tools:node="remove"/.test(tag);
  const attribute = (tag, name) => new RegExp(`android:${name}="([^"]*)"`).exec(tag)?.[1];
  for (const [tag] of text.matchAll(/<uses-permission\b[^>]*>/g)) {
    const name = attribute(tag, 'name') ?? '';
    if (!removed(tag) && !ALLOWED_PERMISSIONS.has(name) && !BADGE.test(name) && name !== `${applicationId}.DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION`) problems.push(`the release package asks for ${name}, which nobody has reviewed`);
  }
  const application = /<application\b[^>]*>/.exec(text)?.[0] ?? '';
  for (const [name, expected] of [['allowBackup', 'false'], ['usesCleartextTraffic', 'false'], ['networkSecurityConfig', '@xml/network_security_config'], ['dataExtractionRules', '@xml/erp_no_transfer']]) {
    if (attribute(application, name) !== expected) problems.push(`the release package must say android:${name}="${expected}" (it says ${attribute(application, name) ?? 'nothing'})`);
  }
  if (attribute(application, 'debuggable') === 'true') problems.push('the release package can be debugged');
  for (const [tag, kind] of text.matchAll(/<(activity-alias|activity|service|receiver|provider)\b[^>]*>/g)) {
    const name = attribute(tag, 'name') ?? '';
    if (removed(tag) || attribute(tag, 'exported') !== 'true') continue;
    if (kind === 'activity' && (name === `${applicationId}.MainActivity` || name === '.MainActivity')) {
      if (attribute(tag, 'taskAffinity') !== '') problems.push('the first screen must have an empty taskAffinity (another app could put its own screen into this app)');
    } else if (!GUARDED_EXPORTS[name] || attribute(tag, 'permission') !== GUARDED_EXPORTS[name]) problems.push(`the release package opens ${kind} ${name} to other apps`);
  }
  return problems;
}

/**
 * Problems of the merged manifest of the release package: background location must be absent or marked removed (`tools:node="remove"`), and a foreground location
 * permission must be there (the attendance punch needs it). `trails`: whether this package carries the work-time trail; its service and permission are there exactly then.
 */
export function mergedManifestProblems(text, trails = true) {
  const problems = serviceProblems('the release package', text);
  const [service, permission] = [live(text).includes(`"${TRAIL_SERVICE}"`), live(text).includes(TRAIL_PERMISSION)];
  if (service !== trails || permission !== trails) problems.push(trails ? 'the release package lacks the trail service or its permission' : 'a package without trails still has the trail service or its permission');
  const uses = [...live(text).matchAll(/<uses-permission\b[^>]*>/g)].map((m) => m[0]);
  if (uses.some((u) => u.includes('ACCESS_BACKGROUND_LOCATION') && !/tools:node="remove"/.test(u))) problems.push('the release package declares background location');
  if (!uses.some((u) => u.includes('android.permission.ACCESS_FINE_LOCATION') && !/tools:node="remove"/.test(u))) problems.push('the release package lacks the foreground location permission of the attendance punch');
  return problems;
}

/** Where Android keeps an app's files (developer.android.com, Auto Backup): each must be left out of the cloud backup and of the copy to a new phone. */
const DOMAINS = ['root', 'file', 'database', 'sharedpref', 'external', 'device_root', 'device_file', 'device_database', 'device_sharedpref'];

/**
 * Problems of the release package's backup rules (R-1803, MSEC-03): the merged manifest must refuse the backup and name the app's own rules (a library, expo-secure-store among them,
 * may bring others), and those rules must leave out every place in both sections. A missing section means that everything is copied.
 */
export function transferProblems(manifest, rules) {
  const problems = [];
  const application = /<application\b[^>]*>/.exec(live(manifest))?.[0] ?? '';
  for (const [name, expected] of [['allowBackup', 'false'], ['dataExtractionRules', '@xml/erp_no_transfer']]) {
    const value = new RegExp(`android:${name}="([^"]*)"`).exec(application)?.[1];
    if (value !== expected) problems.push(`the release package must say android:${name}="${expected}" (it says ${value ?? 'nothing'})`);
  }
  for (const section of ['cloud-backup', 'device-transfer']) {
    const body = new RegExp(`<${section}\\b[^>]*>([\\s\\S]*?)</${section}>`).exec(live(rules))?.[1] ?? '';
    const missing = DOMAINS.filter((d) => !new RegExp(`<exclude\\s+domain="${d}"\\s+path="\\."\\s*/>`).test(body));
    if (missing.length || /<include\b/.test(body)) problems.push(`the ${section} rules must leave out everything (${missing.length ? `missing: ${missing.join(', ')}` : 'they include something'})`);
  }
  return problems;
}
