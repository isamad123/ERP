// Binds the ports of sign-in and the session to the phone (slice S1.65b): Expo's secure store (Android Keystore), local authentication, crypto, files and
// SQLite, and the app's own native module. The only file of the sign-in code that touches a native API.
import { Linking, Platform } from 'react-native';
import * as Crypto from 'expo-crypto';
import { Paths } from 'expo-file-system';
import * as LocalAuthentication from 'expo-local-authentication';
import * as SecureStore from 'expo-secure-store';
import * as SQLite from 'expo-sqlite';
import { fetchTransport } from '@erp/mobile-api-client';
import { managedConfig, riskSignals, setSecureWindow } from '../../modules/erp-security/src';
import type { NetworkPorts, PhonePlatform, SecureKeyStore } from './ports';

/** The encrypted local database of the app (S1.65c: tables made from the sync manifest, the outbox and the key-value store); erased by a wipe and at sign-out. */
export const DATABASE_NAME = 'erp.db';

export const secureKeyStore: SecureKeyStore = {
  get: (key, o) => SecureStore.getItemAsync(key, o?.auth ? { requireAuthentication: true, authenticationPrompt: o.prompt } : {}),
  set: (key, value, o) => SecureStore.setItemAsync(key, value, o?.auth ? { requireAuthentication: true, authenticationPrompt: o.prompt } : {}),
  remove: (key, o) => SecureStore.deleteItemAsync(key, o?.auth ? { requireAuthentication: true } : {}),
};

const constants = Platform.constants as unknown as { Release?: string; Model?: string };

async function emptyDirectory(dir: { list(): unknown[] }): Promise<void> {
  for (const entry of dir.list()) {
    (entry as { delete(): void }).delete();
  }
}

/** What part c's offline store gives the phone: the count of unsent actions (OFF-12) and the erase of its database and key. */
export interface OfflineHooks {
  unsynced(): Promise<number>;
  erase(): Promise<void>;
}

export function phonePlatform(appVersion: string, offline: OfflineHooks): PhonePlatform {
  return {
    appVersion,
    osVersion: String(constants.Release ?? Platform.Version),
    model: String(constants.Model ?? 'android').slice(0, 100),
    randomBytes: (count) => Crypto.getRandomBytes(count),
    biometricAvailable: async () => (await LocalAuthentication.hasHardwareAsync()) && (await LocalAuthentication.isEnrolledAsync()) && SecureStore.canUseBiometricAuthentication(),
    managedConfig,
    riskSignals,
    setSecureWindow,
    openUrl: async (url) => {
      await Linking.openURL(url);
    },
    eraseDatabase: async () => {
      let failure: unknown = null;
      await offline.erase().catch((e: unknown) => {
        failure = e;
      });
      for (const name of [DATABASE_NAME, 'spike.db']) {
        await SQLite.deleteDatabaseAsync(name).catch(() => undefined); // absent is fine
      }
      if (failure) throw failure;
    },
    eraseFiles: async () => {
      await emptyDirectory(Paths.document);
      await emptyDirectory(Paths.cache);
    },
    unsynced: () => offline.unsynced(),
  };
}

/** The lookup host of this build (`expo.extra.endpointLookupHost` in app.json; empty in a private build that is always set up by QR or configuration). */
export function networkPorts(lookupHost: string | null): NetworkPorts {
  return {
    transportFor: (host) => fetchTransport(host),
    lookup: lookupHost ? fetchTransport(lookupHost) : null,
  };
}
