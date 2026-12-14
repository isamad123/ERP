import { requestToken, titleOf, linkOfResponse } from './platform';

const mockNotifications = {
  getPermissionsAsync: jest.fn(),
  requestPermissionsAsync: jest.fn(),
  getDevicePushTokenAsync: jest.fn(),
};
jest.mock('expo-notifications', () => ({
  getPermissionsAsync: (...a: unknown[]) => mockNotifications.getPermissionsAsync(...a),
  requestPermissionsAsync: (...a: unknown[]) => mockNotifications.requestPermissionsAsync(...a),
  getDevicePushTokenAsync: (...a: unknown[]) => mockNotifications.getDevicePushTokenAsync(...a),
  setNotificationChannelAsync: jest.fn(),
  setNotificationHandler: jest.fn(),
  scheduleNotificationAsync: jest.fn(),
  unregisterForNotificationsAsync: jest.fn(),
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
});
