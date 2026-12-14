// The app's own native module (slice S1.65b): managed configuration, the secure-window flag and risk signals. When the native part is absent (unit tests,
// a build without it) every call answers the safe value: no configuration, no flag change reported, no signals.
import { requireOptionalNativeModule } from 'expo';

interface ErpSecurityNative {
  managedConfig(): Record<string, string>;
  setSecureWindow(enabled: boolean): Promise<boolean>;
  riskSignals(): { rooted: boolean; emulator: boolean };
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
