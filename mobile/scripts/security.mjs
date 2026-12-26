// The mobile security gate (slice S1.76b, finding 5; FR-HRM-MSEC-01, -02, -03, -17, -18; docs/security/release-1.1-mobile-review.md). Used by scripts/gates.mjs on every
// change of the app's files; `node scripts/gates.mjs --self-test` plants a problem of each kind first. It reads sources, so it proves what the code asks for, not what a phone
// does: the merged manifest of the release package is checked after the build (permissions.mjs), the files on a phone in the manual device workflow (device-spike.sh).

/** The only files that may touch a native part that stores, sends or decrypts: a new home is a security decision (add it here with its reason in the review). */
export const HOMES = {
  'expo-secure-store': ['auth/platform.ts', 'SpikeScreen.tsx'],
  'expo-sqlite': ['App.tsx', 'auth/platform.ts', 'offline/sqlite.ts', 'SpikeScreen.tsx'],
  'expo-file-system': ['auth/platform.ts', 'files/camera.tsx', 'files/phone.ts', 'texts-phone.ts'],
  'expo-sharing': ['files/phone.ts'],
  'expo-document-picker': ['files/phone.ts'],
  'expo-notifications': ['App.tsx', 'push/platform.ts', 'push/task.ts'],
  '@noble/ciphers': ['auth/crypto.ts'],
};

/** Names that may stand in one file only: the keys of the session and of the database (nobody else reads or writes them), and the call that opens a database. */
export const SINGLE_HOME = [
  [/['"`]erp\.session\./, ['auth/vault.ts'], 'a session key of the secure store'],
  [/['"`]erp\.db\.key/, ['offline/keeper.ts'], 'the database key'],
  [/\bopenDatabase(Async|Sync)\b/, ['offline/sqlite.ts', 'SpikeScreen.tsx'], 'the call that opens a database (only the encrypted store opens one)'],
];

/** Never in the app's own code. */
const FORBIDDEN_TS = [
  [/\bconsole\s*\.\s*\w+/, 'console output'],
  [/eslint-disable[^\n]*no-restricted-imports/, 'the plain-storage lint rule is switched off'],
  [/\bgetExpoPushTokenAsync\b|\bsetAutoServerRegistrationEnabledAsync\b/, "the push address would go to the framework's own servers"],
  [/\beval\s*\(|\bnew\s+Function\s*\(/, 'code made from text'],
];
const FORBIDDEN_NATIVE = [
  [/\bandroid\.util\.Log\b|\bLog\.(v|d|i|w|e|wtf)\s*\(|\bprintln\s*\(|\.printStackTrace\s*\(|\bSystem\.(out|err)\b|\bTimber\b/, 'log output'],
  [/TrustManager|HostnameVerifier|checkServerTrusted|sslSocketFactory|setSslSocketFactory|SSLContext|onReceivedSslError/, 'its own certificate or host name check (the platform checks them)'],
  [/followRedirects\s*\(\s*true|followSslRedirects\s*\(\s*true/, 'redirects are followed'],
  [/getSharedPreferences|PreferenceManager|openFileOutput|getExternalFilesDir|externalCacheDir|MODE_WORLD/, 'plain or shared storage'],
  [/Settings\.Secure\.ANDROID_ID|getDeviceId|getImei|getSerial\b|Build\.SERIAL/, 'a hardware identifier'],
  [/addJavascriptInterface|WebView/, 'a web view'],
];

/** Packages that must not be in the app's lockfile at all: plain storage, code from the network, crash reporting and analytics, web views, background or fused location. */
export const DENIED_PACKAGES = /^(@react-native-async-storage\/|react-native-mmkv|expo-updates$|react-native-code-push|@sentry\/|sentry-expo|@bugsnag\/|@datadog\/|@segment\/|@amplitude\/|mixpanel|posthog|expo-firebase-|expo-insights$|@react-native-firebase\/|react-native-webview$|expo-location$|react-native-geolocation|react-native-background-geolocation|@react-native-community\/geolocation|react-native-ssl-pinning|react-native-fs$)/;

const stripComments = (text) => text.replace(/\/\*[\s\S]*?\*\//g, (m) => m.replace(/[^\n]/g, ' ')).replace(/(^|[^:'"`])\/\/[^\n]*/g, '$1');

/** `files`: path from the repository root → text. */
export function sourceProblems(files) {
  const problems = [];
  for (const [path, text] of Object.entries(files)) {
    if (/\.(ts|tsx)$/.test(path) && /^mobile\/(apps|packages)\/[^]*\/src\//.test(path) && !/\.test\.tsx?$/.test(path) && !/\/generated\//.test(path)) {
      const app = /^mobile\/apps\/app\/src\/(.*)$/.exec(path)?.[1] ?? path;
      const code = stripComments(text);
      for (const m of code.matchAll(/(?:from\s*|import\s*\(?\s*|require\s*\(\s*)['"]([^'"]+)['"]/g)) {
        const home = Object.entries(HOMES).find(([name]) => m[1] === name || m[1].startsWith(`${name}/`));
        if (home && !home[1].includes(app)) problems.push(`${path}: uses ${home[0]}, which only ${home[1].join(', ')} may`);
      }
      for (const [pattern, homes, what] of SINGLE_HOME) if (pattern.test(code) && !homes.includes(app)) problems.push(`${path}: names ${what}, which only ${homes.join(', ')} may`);
      for (const [pattern, what] of FORBIDDEN_TS) if (pattern.test(what.startsWith('the plain') ? text : code)) problems.push(`${path}: ${what}`);
    }
    // `checks/` of a module is a program of its own for the build machine (S1.81e: the trail recorder's rules on the JVM); nothing of it is in the app.
    if (/\.(kt|java)$/.test(path) && path.startsWith('mobile/apps/') && !/^mobile\/apps\/app\/modules\/[^/]+\/checks\//.test(path)) {
      const code = stripComments(text);
      for (const [pattern, what] of FORBIDDEN_NATIVE) if (pattern.test(code)) problems.push(`${path}: ${what}`);
    }
  }
  return problems;
}

/** The build's own promises: encrypted database, no backup, and the network rules the config plugin writes into the package. */
export function configProblems(expo, plugin, httpClient) {
  const problems = [];
  if (expo?.android?.allowBackup !== false) problems.push('app.json must switch Android backup off (allowBackup false)');
  if (!(expo?.plugins ?? []).some((p) => Array.isArray(p) && p[0] === 'expo-sqlite' && p[1]?.useSQLCipher === true)) problems.push('app.json must build SQLite with SQLCipher (useSQLCipher true)');
  if (!(expo?.plugins ?? []).includes('./plugins/erp-security.js')) problems.push('app.json must apply plugins/erp-security.js');
  const net = /<network-security-config>[\s\S]*<\/network-security-config>/.exec(plugin)?.[0] ?? '';
  if (!/<base-config cleartextTrafficPermitted="false">/.test(net) || /cleartextTrafficPermitted="true"/.test(net)) problems.push('the network rules must refuse plain text for every host');
  if (!/<certificates src="system"\s*\/>/.test(net) || /src="(user|@raw)/.test(net) || /debug-overrides|overridePins/.test(net)) problems.push('the network rules must trust the system authorities only');
  if (/<domain-config/.test(net)) problems.push('the network rules must have no exception for a host');
  if (!/\.followRedirects\(false\)\.followSslRedirects\(false\)/.test(httpClient)) problems.push('the HTTP client must follow no redirect');
  return problems;
}

/** The lockfile's packages (`name@version:` keys of pnpm-lock.yaml). */
export function packageProblems(lock) {
  const names = new Set([...lock.matchAll(/^ {2}'?((?:@[^/@\s']+\/)?[^@\s'/]+)@[^:\s]+'?:/gm)].map((m) => m[1]));
  if (names.size < 50) return ['the lockfile could not be read (fewer than 50 packages found)'];
  return [...names].filter((n) => DENIED_PACKAGES.test(n)).map((n) => `${n} is in the app's lockfile (plain storage, remote code, tracking or location library)`);
}
