import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';

// Slice S1.68a item 6 (FR-HRM-MOB-44, R-1015): the app never asks for background location. app.json blocks the permission (so no library can bring it in), the app's own
// manifests declare foreground location only, and no source asks for it at run time. The release package's merged manifest is checked after the build
// (scripts/permissions.mjs from scripts/build-android.mjs), which needs the Android SDK; this is the same rule on the sources, in every test run.
const app = join(__dirname, '..', '..');
const BACKGROUND = 'android.permission.ACCESS_BACKGROUND_LOCATION';

function files(dir: string, out: string[] = []): string[] {
  for (const name of readdirSync(dir)) {
    if (name === 'node_modules' || name === 'android' && dir === app || name.startsWith('.')) continue;
    const path = join(dir, name);
    if (statSync(path).isDirectory()) files(path, out);
    else out.push(path);
  }
  return out;
}

describe('location permission (S1.68a; FR-HRM-MOB-44)', () => {
  it('MOB-44: background location is blocked in app.json, and foreground location is not', () => {
    const expo = JSON.parse(readFileSync(join(app, 'app.json'), 'utf8')).expo;
    expect(expo.android.blockedPermissions).toContain(BACKGROUND);
    expect(expo.android.blockedPermissions).not.toContain('android.permission.ACCESS_FINE_LOCATION');
    expect(expo.android.permissions ?? []).not.toContain(BACKGROUND);
  });

  it('MOB-44: the native module declares foreground location only, and nothing in the app asks for background location', () => {
    const manifest = readFileSync(join(app, 'modules', 'erp-security', 'android', 'src', 'main', 'AndroidManifest.xml'), 'utf8');
    expect(manifest).toContain('android.permission.ACCESS_FINE_LOCATION');
    expect(manifest).not.toMatch(/<uses-permission[^>]*ACCESS_BACKGROUND_LOCATION/);
    const sources = files(app).filter((f) => /\.(ts|tsx|js|kt|xml)$/.test(f) && !f.endsWith('.test.ts') && !f.endsWith('.test.tsx'));
    const asking = sources.filter((f) => /ACCESS_BACKGROUND_LOCATION|requestBackgroundPermissions|startLocationUpdatesAsync/.test(readFileSync(f, 'utf8')));
    expect(asking).toEqual([]);
  });
});
