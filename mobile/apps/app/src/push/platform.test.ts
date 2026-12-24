import * as TaskManager from 'expo-task-manager';
import { StoreKeys } from '../auth/controller';
import { endPushToken, requestToken, titleOf, linkOfResponse } from './platform';
import { definePushTask } from './task';

const mockNotifications = {
  getPermissionsAsync: jest.fn(),
  requestPermissionsAsync: jest.fn(),
  getDevicePushTokenAsync: jest.fn(),
  scheduleNotificationAsync: jest.fn(),
  dismissAllNotificationsAsync: jest.fn(),
  unregisterForNotificationsAsync: jest.fn(),
};
const mockSecrets = new Map<string, string>();
jest.mock('../auth/platform', () => ({ secureKeyStore: { get: async (k: string) => mockSecrets.get(k) ?? null } }));
jest.mock('../texts-phone', () => ({ phoneCatalogues: {} }));
jest.mock('../texts', () => ({ loadTexts: async () => undefined }));
jest.mock('expo-task-manager', () => ({ isTaskDefined: () => false, defineTask: jest.fn() }));
jest.mock('expo-notifications', () => ({
  getPermissionsAsync: (...a: unknown[]) => mockNotifications.getPermissionsAsync(...a),
  requestPermissionsAsync: (...a: unknown[]) => mockNotifications.requestPermissionsAsync(...a),
  getDevicePushTokenAsync: (...a: unknown[]) => mockNotifications.getDevicePushTokenAsync(...a),
  setNotificationChannelAsync: jest.fn(),
  setNotificationHandler: jest.fn(),
  scheduleNotificationAsync: (...a: unknown[]) => mockNotifications.scheduleNotificationAsync(...a),
  dismissAllNotificationsAsync: (...a: unknown[]) => mockNotifications.dismissAllNotificationsAsync(...a),
  unregisterForNotificationsAsync: (...a: unknown[]) => mockNotifications.unregisterForNotificationsAsync(...a),
  registerTaskAsync: async () => undefined,
  AndroidImportance: { DEFAULT: 3 },
}));

describe('push on the phone (FR-HRM-NTF-01, NTF-06, NTF-15)', () => {
  beforeEach(() => jest.clearAllMocks());

  it('a granted permission gives the token; a refused one is "denied" and is not asked again unless the person turned push on', async () => {
    mockNotifications.getPermissionsAsync.mockResolvedValue({ status: 'denied' });
    expect(await requestToken(false)).toEqual({ kind: 'denied' });
    expect(mockNotifications.requestPermissionsAsync).not.toHaveBeenCalled();
    mockNotifications.requestPermissionsAsync.mockResolvedValue({ status: 'granted' });
    mockNotifications.getDevicePushTokenAsync.mockResolvedValue({ type: 'android', data: 'fcm-token-1' });
    expect(await requestToken(true)).toEqual({ kind: 'token', token: 'fcm-token-1' });
  });

  it('a build without a Firebase project (the platform cannot make a token) is "unavailable", never an error', async () => {
    mockNotifications.getPermissionsAsync.mockResolvedValue({ status: 'granted' });
    mockNotifications.getDevicePushTokenAsync.mockRejectedValue(new Error('Default FirebaseApp is not initialized'));
    expect(await requestToken(false)).toEqual({ kind: 'unavailable' });
  });

  it('NTF-06: the alert title is the catalogue text of the title key when the app has one, else the general text; nothing else of a push is shown', () => {
    expect(titleOf({ titleKey: 'nav.leave', link: null, language: 'ur' }, 'en')).toBe('چھٹی');
    expect(titleOf({ titleKey: 'notifications.push.unknown_event', link: '/x', language: 'en' }, 'ur')).toBe('You have a new notification');
    expect(titleOf({ titleKey: null, link: null, language: null }, 'ur')).toBe('آپ کی نئی اطلاع ہے');
  });

  it('a tapped alert yields only its link', () => {
    expect(linkOfResponse({ notification: { request: { content: { data: { link: '/me/payslips', body: 'x' } } } } } as never)).toBe('/me/payslips');
    expect(linkOfResponse(null)).toBeNull();
  });

  it('FR-HRM-NTF-06, FR-HRM-MSEC-12 (R-1802, review M2, L4): a person who leaves takes their alerts along, and the next push address is asked for only when the old one has ended', async () => {
    let ended = (): void => undefined;
    mockNotifications.dismissAllNotificationsAsync.mockRejectedValue(new Error('none shown'));
    mockNotifications.unregisterForNotificationsAsync.mockReturnValue(new Promise<void>((done) => { ended = done; }));
    mockNotifications.getPermissionsAsync.mockResolvedValue({ status: 'granted' });
    mockNotifications.getDevicePushTokenAsync.mockResolvedValue({ type: 'android', data: 'fcm-token-2' });
    endPushToken();
    expect(mockNotifications.dismissAllNotificationsAsync).toHaveBeenCalledTimes(1);
    const next = requestToken(false);
    await new Promise((done) => setImmediate(done));
    expect(mockNotifications.getDevicePushTokenAsync).not.toHaveBeenCalled();
    ended();
    expect(await next).toEqual({ kind: 'token', token: 'fcm-token-2' });
  });

  it('FR-HRM-NTF-06, FR-HRM-MSEC-12 (R-1802, review M2): a push that still comes after a sign-out the server did not hear of shows nothing on the phone', async () => {
    definePushTask();
    const run = (TaskManager.defineTask as jest.Mock).mock.calls[0][1] as (event: { data: unknown }) => Promise<void>;
    const push = { data: { data: { titleKey: 'nav.leave', link: '/time/leave', language: 'en' } } };
    for (const owner of [null, '-']) {
      if (owner) mockSecrets.set(StoreKeys.owner, owner);
      await run(push);
      expect(mockNotifications.scheduleNotificationAsync).not.toHaveBeenCalled();
    }
    mockSecrets.set(StoreKeys.owner, 'user-1');
    await run(push);
    expect(mockNotifications.scheduleNotificationAsync).toHaveBeenCalledTimes(1);
  });
});
