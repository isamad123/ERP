// Push on the phone (S1.65c item 9 of the findings; FR-HRM-NTF-01, NTF-06, NTF-15; R-716, R-772). Firebase Cloud Messaging is the delivery channel under the company's
// own Firebase project (a named exception to D-09, push messaging only: no analytics, no crash reporting). The build works without the project file: then no token can be
// had and the app says "notifications are not enabled" (the file is supplied at build time by the product owner, never kept in the repository).
// The phone shows only what a push carries (a title key, a link, a language): no text, amount or personal value travels in a push (NTF-06).
import * as Notifications from 'expo-notifications';
import { readPush } from '@erp/mobile-api-client';
import type { PushPayload } from '@erp/mobile-api-client';
import { hasMessage, translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';

export const PUSH_TASK = 'erp-push-received';
export const CHANNEL = 'default';

export type TokenResult = { kind: 'token'; token: string } | { kind: 'denied' } | { kind: 'unavailable' };

/** Makes the channel (Android 8+ needs one) and shows alerts that arrive while the app is open. */
export async function preparePush(language: Language): Promise<void> {
  await Notifications.setNotificationChannelAsync(CHANNEL, { name: translate(language, 'push.channel'), importance: Notifications.AndroidImportance.DEFAULT }).catch(() => undefined);
  Notifications.setNotificationHandler({ handleNotification: async () => ({ shouldShowBanner: true, shouldShowList: true, shouldPlaySound: false, shouldSetBadge: false }) });
}

/** Asks the person's permission (Android 13+) and the platform for this phone's push address. A build without a Firebase project, or a refusal, is not an error. */
export async function requestToken(askPermission: boolean): Promise<TokenResult> {
  try {
    await ending;
    let status = (await Notifications.getPermissionsAsync()).status;
    if (status !== 'granted' && askPermission) status = (await Notifications.requestPermissionsAsync()).status;
    if (status !== 'granted') return { kind: 'denied' };
    const token = await Notifications.getDevicePushTokenAsync();
    return typeof token.data === 'string' && token.data.length > 0 ? { kind: 'token', token: token.data } : { kind: 'unavailable' };
  } catch {
    return { kind: 'unavailable' }; // no Firebase project in this build, or the platform has no push service
  }
}

/** The text shown for a push: the catalogue's text for the title key when the app has one, otherwise the general "new notification". Never anything else the push carried. */
export function titleOf(push: PushPayload, fallback: Language): string {
  const language: Language = push.language === 'ur' || push.language === 'en' ? push.language : fallback;
  return translate(language, push.titleKey !== null && hasMessage(push.titleKey) ? push.titleKey : 'push.default_title');
}

/** Shows a data-only push as a local alert carrying just the link (the tap opens it after the sign-in and permission checks, MUX-10). */
export async function showPush(data: unknown, fallback: Language): Promise<void> {
  const push = readPush(data);
  await Notifications.scheduleNotificationAsync({ content: { title: titleOf(push, fallback), data: { link: push.link } }, trigger: null });
}

/** The link of a tapped alert. */
export function linkOfResponse(response: Notifications.NotificationResponse | null): string | null {
  const link = (response?.notification.request.content.data as { link?: unknown } | undefined)?.link;
  return typeof link === 'string' ? link : null;
}

let ending: Promise<unknown> = Promise.resolve();

/** The person leaves the phone: their alerts go from the screen and this phone's push address ends. The next address is asked for only after that (`requestToken`). */
export function endPushToken(): void {
  ending = Promise.allSettled([Notifications.dismissAllNotificationsAsync(), Notifications.unregisterForNotificationsAsync()]);
}
