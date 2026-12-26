// What the trail's native part may and may not do, read from its sources (slice S1.81e; CR-199 section 2, R-2260, R-2262, R-2263; FR-HRM-MOB-44, FR-HRM-PRV-02). The built package is checked by
// scripts/build-android.mjs, the recorder's rules on the JVM by modules/erp-trail/checks.
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { endsTrail } from '../offline/trail';

const module = join(__dirname, '..', '..', 'modules', 'erp-trail');
const kotlin = join(module, 'android', 'src', 'main', 'java', 'expo', 'modules', 'erptrail');
const sources = Object.fromEntries(readdirSync(kotlin).map((f) => [f, readFileSync(join(kotlin, f), 'utf8').replace(/\/\*[\s\S]*?\*\/|\/\/.*$/gm, '')]));
const all = Object.values(sources).join('\n');
const manifest = readFileSync(join(module, 'android', 'src', 'main', 'AndroidManifest.xml'), 'utf8').replace(/<!--[\s\S]*?-->/g, '');

describe('the trail service', () => {
  it('R-2260: asks for the two foreground-service permissions and nothing else; one service, of type location, closed to other apps; nothing starts at boot', () => {
    expect([...manifest.matchAll(/<uses-permission android:name="([^"]+)"/g)].map((m) => m[1])).toEqual(['android.permission.FOREGROUND_SERVICE', 'android.permission.FOREGROUND_SERVICE_LOCATION']);
    expect(manifest.match(/<service\b[^>]*>/g)).toEqual(['<service android:name="expo.modules.erptrail.TrailService" android:exported="false" android:foregroundServiceType="location" />']);
    expect(manifest).not.toMatch(/<(receiver|provider|activity)\b/);
    expect(all).not.toMatch(/BOOT_COMPLETED|WorkManager|JobScheduler|START_STICKY|START_REDELIVER/);
    expect(sources['TrailService.kt']).toContain('return START_NOT_STICKY');
  });

  it('R-2262, FR-HRM-PRV-02: writes nothing to a log, sends nothing anywhere, tells the app only that something changed, and keeps its files out of backups', () => {
    expect(all).not.toMatch(/\bLog\.|println|printStackTrace|Timber|okhttp|HttpURL|Socket\(|sendBroadcast|SharedPreferences/);
    expect(all.match(/sendEvent\([^)]*\)/g)).toEqual(['sendEvent("onTrail", emptyMap<String, Any>()']);
    expect(all).toContain('noBackupFilesDir');
    expect(all).toContain('"AndroidKeyStore"');
  });

  it('R-2260: no Google location library, and no other library at all', () => {
    expect(all).not.toMatch(/com\.google|gms\./);
    expect(readFileSync(join(module, 'android', 'build.gradle'), 'utf8')).not.toMatch(/implementation|api\s+['"]/);
  });

  it('R-2263: a swiped notification comes back, and a hidden one stops the listening', () => {
    expect(sources['TrailService.kt']).toContain('setDeleteIntent(');
    expect(sources['TrailService.kt']).toContain('!Trail.visible(this) -> TrailRecorder.STOPPED');
  });

  it('only the trail function and the erase step speak to the service', () => {
    const src = join(__dirname, '..');
    const files = (readdirSync(src, { recursive: true }) as string[]).filter((f) => /\.tsx?$/.test(f) && !f.includes('.test.') && readFileSync(join(src, f), 'utf8').includes('erp-trail/src'));
    expect(files.map((f) => f.replace(/\\/g, '/')).sort()).toEqual(['offline/trail.ts', 'trails/controller.ts', 'trails/register.ts']);
  });

  it('R-2276: ends where nobody is signed in and behind a screen that offers no check-out, pause or sign-out; a locked app and a second factor are still a session', () => {
    expect(['setup', 'sign_in', 'signed_out', 'wiped', 'update', 'approval'].filter((s) => !endsTrail(s))).toEqual([]);
    expect(['starting', 'mfa', 'biometric', 'locked', 'offline_locked', 'ready'].filter(endsTrail)).toEqual([]);
    expect(readFileSync(join(__dirname, '..', 'App.tsx'), 'utf8')).toMatch(/const over = endsTrail\(screen\.name\);/);
  });
});
