// The app's own native module (slice S1.65b): managed configuration, the secure-window flag and risk signals; since S1.68a one foreground position fix for a punch. When the native part is absent (unit tests,
// a build without it) every call answers the safe value: no configuration, no flag change reported, no signals.
import { requireOptionalNativeModule } from 'expo';

interface ErpSecurityNative {
  managedConfig(): Record<string, string>;
  setSecureWindow(enabled: boolean): Promise<boolean>;
  riskSignals(): { rooted: boolean; emulator: boolean };
  locationServicesEnabled(): boolean;
  currentPosition(timeoutMs: number, goodEnoughM: number): Promise<{ latitude: number; longitude: number; accuracyM: number; mock: boolean } | null>;
}

const native = requireOptionalNativeModule<ErpSecurityNative>('ErpSecurity');

/** The company's managed configuration (MSEC-15): `tenant_host` and `tenant_code` when set. */
export function managedConfig(): Record<string, string> {
  try {
    return native?.managedConfig() ?? {};
  } catch {
    return {};
  }
}

/** Hides the app from screenshots, screen recording and the task switcher picture (MSEC-10). */
export async function setSecureWindow(enabled: boolean): Promise<boolean> {
  try {
    return (await native?.setSecureWindow(enabled)) ?? false;
  } catch {
    return false;
  }
}

/** The platform checks as booleans for the server (MSEC-05). Mock location is reported by the location features (S1.64), not here. */
export function riskSignals(): Record<string, boolean> {
  try {
    const s = native?.riskSignals();
    return s ? { rooted: s.rooted === true, emulator: s.emulator === true } : {};
  } catch {
    return {};
  }
}

/** Whether the phone's location services (GPS or network) are on. False when the native part is absent. */
export function locationServicesEnabled(): boolean {
  try {
    return native?.locationServicesEnabled() === true;
  } catch {
    return false;
  }
}

/**
 * One position fix in the foreground (slice S1.68a, R-1015): listens until the accuracy is at most `goodEnoughM` metres or `timeoutMs` passed, then stops. Null when there is
 * no permission, no provider or no fix in time. The position is handed to the caller only (never logged, never kept by the module).
 */
export async function currentPosition(timeoutMs: number, goodEnoughM: number): Promise<{ latitude: number; longitude: number; accuracyM: number; mock: boolean } | null> {
  try {
    const fix = await native?.currentPosition(timeoutMs, goodEnoughM);
    return fix && Number.isFinite(fix.latitude) && Number.isFinite(fix.longitude) ? fix : null;
  } catch {
    return null;
  }
}
