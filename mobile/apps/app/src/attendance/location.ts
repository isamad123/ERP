// The phone's location for an attendance punch (slice S1.68a Build items 1, 5 and 6; FR-HRM-MOB-44, ATT-43, ATT-46; R-1015). Foreground only: the permission asked is the
// precise or approximate location "while using the app", never background location (blocked in app.json and checked by scripts/permissions.mjs). A position is asked for
// only at the moment the person taps a punch button, and goes only into that punch; it is never logged or kept elsewhere on the phone.
import { Linking, PermissionsAndroid } from 'react-native';
import { currentPosition, locationServicesEnabled } from '../../modules/erp-security/src';
import type { Fix } from '@erp/mobile-api-client';

export type PermissionState = 'granted' | 'denied' | 'undetermined';

/** What the attendance controller needs of the phone; the tests give a fake. */
export interface LocationPort {
  permission(): Promise<PermissionState>;
  /** Shows the system prompt (foreground location). `blocked`: the person chose "don't ask again"; only the settings page can change it. */
  request(): Promise<'granted' | 'denied' | 'blocked'>;
  servicesEnabled(): Promise<boolean>;
  /** One fix: listens until the accuracy is good enough or the time is up. Null when there is none. */
  fix(timeoutMs: number, goodEnoughM: number): Promise<Fix | null>;
  openSettings(): void;
}

const FINE = PermissionsAndroid.PERMISSIONS.ACCESS_FINE_LOCATION;
const COARSE = PermissionsAndroid.PERMISSIONS.ACCESS_COARSE_LOCATION;

export const phoneLocation: LocationPort = {
  async permission() {
    if ((await PermissionsAndroid.check(FINE)) || (await PermissionsAndroid.check(COARSE))) return 'granted';
    return 'undetermined'; // Android does not tell "denied" from "not asked yet" without asking; the request answers it
  },
  async request() {
    const answers = await PermissionsAndroid.requestMultiple([FINE, COARSE]);
    if (answers[FINE] === PermissionsAndroid.RESULTS.GRANTED || answers[COARSE] === PermissionsAndroid.RESULTS.GRANTED) return 'granted';
    return answers[FINE] === PermissionsAndroid.RESULTS.NEVER_ASK_AGAIN ? 'blocked' : 'denied';
  },
  async servicesEnabled() {
    return locationServicesEnabled();
  },
  async fix(timeoutMs, goodEnoughM) {
    const fix = await currentPosition(timeoutMs, goodEnoughM);
    return fix ? { latitude: fix.latitude, longitude: fix.longitude, accuracyM: fix.accuracyM < 0 ? 100_000 : fix.accuracyM, mock: fix.mock === true } : null;
  },
  openSettings() {
    void Linking.openSettings();
  },
};
