// The location permission rule of the app (slice S1.68a item 6, FR-HRM-MOB-44, R-1015): a position is taken only in the foreground, at a punch. The app never declares
// ACCESS_BACKGROUND_LOCATION: app.json blocks it (so no library can bring it in), no source manifest asks for it, and the release package's merged manifest is checked after the
// build (scripts/build-android.mjs), and so are its backup and transfer rules (R-1803). Used by scripts/gates.mjs (sources) and the build (merged manifest); `--self-test` of gates.mjs plants a problem of each kind.
export const BACKGROUND = 'android.permission.ACCESS_BACKGROUND_LOCATION';

/** A manifest without its XML comments: a library's commented-out line (the badge library has four) asks for nothing, and one must never count as a permission that is there. */
const live = (text) => text.replace(/<!--[\s\S]*?-->/g, '');

/** Problems of the app configuration (app.json's `expo`) and the source manifests (their text). */
export function permissionSourceProblems(expo, manifests) {
  const problems = [];
  const android = expo?.android ?? {};
  if (!(android.blockedPermissions ?? []).includes(BACKGROUND)) problems.push(`app.json must block ${BACKGROUND}`);
  if ((android.permissions ?? []).some((p) => p.endsWith('ACCESS_BACKGROUND_LOCATION'))) problems.push('app.json asks for background location');
  for (const [name, text] of Object.entries(manifests)) {
    if (/<uses-permission[^>]*ACCESS_BACKGROUND_LOCATION/.test(text)) problems.push(`${name} declares background location`);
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
  'android.permission.RECEIVE_BOOT_COMPLETED', 'android.permission.WAKE_LOCK', 'android.permission.FOREGROUND_SERVICE', // WorkManager's own; no foreground service type is declared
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
 * permission must be there (the attendance punch needs it).
 */
export function mergedManifestProblems(manifest) {
  const text = live(manifest);
  const problems = [];
  const uses = [...text.matchAll(/<uses-permission\b[^>]*>/g)].map((m) => m[0]);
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
  const live = (text) => text.replace(/<!--[\s\S]*?-->/g, '');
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
