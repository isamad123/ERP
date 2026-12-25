// What the app's root itself binds (slice S1.76a, review RL2): the question before a colleague's sign-in erases unsent work (R-1980). The rules are tested where they live (controller, keeper, askErase);
// here the real root is built and asked, so a root that answers "yes" by itself fails.
import { Alert } from 'react-native';
import { render, waitFor } from '@testing-library/react-native';
import { OfflineStore, outboxStoreOf } from '@erp/mobile-api-client';
import { DATABASE_KEY } from './offline/keeper';
import type * as SqlPort from '../../../tests/support/sqlPort';
import type { OfflineHooks } from './auth/platform';
import { App } from './App';

type SqlPortOf = ReturnType<typeof SqlPort.sqlitePort>;

const mockSecrets = new Map<string, string>();
const mockHooks: OfflineHooks[] = [];
let mockFile: SqlPortOf | null = null;

jest.mock('./auth/platform', () => ({
  DATABASE_NAME: 'erp.db',
  secureKeyStore: { get: async (k: string) => mockSecrets.get(k) ?? null, set: async (k: string, v: string) => { mockSecrets.set(k, v); }, remove: async (k: string) => { mockSecrets.delete(k); } },
  networkPorts: () => ({ transportFor: () => async () => { throw new Error('offline'); }, lookup: null }),
  phonePlatform: (appVersion: string, hooks: OfflineHooks) => {
    mockHooks.push(hooks);
    return { ...hooks, appVersion, osVersion: '14', model: 'Test', managedConfig: () => ({}), riskSignals: () => ({}), biometricAvailable: async () => false, setSecureWindow: async () => true, endAlerts: () => undefined };
  },
}));
jest.mock('./offline/sqlite', () => ({
  openEncrypted: async () => ({ ...(mockFile ??= jest.requireActual<typeof SqlPort>('../../../tests/support/sqlPort').sqlitePort()), close: async () => undefined }),
  dropDatabase: async () => { mockFile = null; },
}));
jest.mock('expo-notifications', () => ({ getLastNotificationResponseAsync: async () => null, addNotificationResponseReceivedListener: () => ({ remove: () => undefined }) }));
jest.mock('./texts-phone', () => ({ phoneCatalogues: async () => '{}' }));
jest.mock('./texts', () => ({ loadTexts: async () => undefined }));
jest.mock('./push/platform', () => ({ linkOfResponse: () => null, preparePush: async () => undefined, requestToken: async () => ({ kind: 'unavailable' }) }));
jest.mock('./features/chosen.g', () => ({ FEATURES: [], OFFLINE: {} }));

const waiting = { key: 'k1', command: 'c', method: 'POST' as const, path: '/p', body: {}, capturedAt: '2026-12-14T08:00:00Z', evidence: [], state: 'captured' as const, attempts: 0, failures: 0, nextAttemptAt: null, reason: null, conflict: null, receivedAt: null, clockFlagged: false, skewSeconds: null, resultRef: null, replacesKey: null };

describe('the root of the app', () => {
  it('FR-HRM-OFF-12 (S1.76a R-1980): asks before another person\'s sign-in erases what waits in the file, and takes the answer; asks nobody when nothing waits', async () => {
    const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
    await render(<App />);
    await waitFor(() => expect(mockHooks.length).toBeGreaterThan(0));
    const { mayErase } = mockHooks.at(-1) as OfflineHooks;
    expect(await mayErase()).toBe(true);
    expect(alert).not.toHaveBeenCalled();
    // an action the person before left in the file of this phone; the app has not opened it since its start
    mockSecrets.set(DATABASE_KEY, 'a'.repeat(64));
    const { sqlitePort } = jest.requireActual<typeof SqlPort>('../../../tests/support/sqlPort');
    const store = new OfflineStore(mockFile = sqlitePort());
    await store.open();
    await outboxStoreOf(store).put(waiting);
    for (const [button, answer] of [['cancel', false], ['destructive', true]] as const) {
      const asked = mayErase();
      await waitFor(() => expect(alert).toHaveBeenCalledTimes(1));
      const buttons = alert.mock.calls[0]?.[2] ?? [];
      buttons.find((b) => b.style === button)?.onPress?.();
      expect(await asked).toBe(answer);
      alert.mockClear();
    }
  });
});
