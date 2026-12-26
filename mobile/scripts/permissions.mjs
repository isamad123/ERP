// The location permission rule of the app (slice S1.68a item 6, FR-HRM-MOB-44, R-1015): a position is taken only in the foreground, at a punch. The app never declares
// ACCESS_BACKGROUND_LOCATION: app.json blocks it (so no library can bring it in), no source manifest asks for it, and the release package's merged manifest is checked after the
// build (scripts/build-android.mjs). The one exception to "only at a punch" is the work-time trail (S1.81e, R-2260): a visible foreground service of type `location`, the app's own, reachable by
// nobody else; no other library or manifest may bring one. So are its backup and transfer rules (R-1803). Used by scripts/gates.mjs (sources) and the build (merged manifest); `--self-test` of gates.mjs plants a problem of each kind.
export const BACKGROUND = 'android.permission.ACCESS_BACKGROUND_LOCATION';
export const TRAIL_SERVICE = 'expo.modules.erptrail.TrailService';
const TRAIL_PERMISSION = 'android.permission.FOREGROUND_SERVICE_LOCATION';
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

/**
 * Problems of the merged manifest of the release package: background location must be absent or marked removed (`tools:node="remove"`), and a foreground location
 * permission must be there (the attendance punch needs it). `trails`: whether this package carries the work-time trail; its service and permission are there exactly then.
 */
export function mergedManifestProblems(text, trails = true) {
  const problems = serviceProblems('the release package', text);
  const [service, permission] = [live(text).includes(`"${TRAIL_SERVICE}"`), live(text).includes(TRAIL_PERMISSION)];
  if (service !== trails || permission !== trails) problems.push(trails ? 'the release package lacks the trail service or its permission' : 'a package without trails still has the trail service or its permission');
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
