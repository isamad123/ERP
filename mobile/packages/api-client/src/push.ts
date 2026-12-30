import { ApiError, OfflineError } from './errors.ts';
import { list, names, num, obj, str, yes } from './read.ts';
import type { ApiClient } from './client.ts';

/** What registering the phone's push token came to (FR-HRM-NTF-01, NTF-15; docs/runbooks/mobile-api.md section 7). */
export type PushRegistration =
  | 'registered'
  /** The company has no push provider set up: the app says "notifications not enabled by your company" and works without push (S1.65 finding 9). */
  | 'not_enabled'
  /** The build has no push configuration (no Firebase project file at build time), or the phone refused: also "not enabled", never an error screen. */
  | 'unavailable'
  | 'offline'
  | 'invalid';

export const PUSH_PROVIDER = 'fcm';

/** Registers the token the platform gave. Never logs or keeps the token anywhere but the server. */
export async function registerPush(api: ApiClient, token: string | null): Promise<PushRegistration> {
  if (token === null || token.length === 0) return 'unavailable';
  try {
    await api.registerPushToken(PUSH_PROVIDER, token);
    return 'registered';
  } catch (error) {
    if (error instanceof OfflineError) return 'offline';
    if (error instanceof ApiError) {
      if (error.code === 'errors.ntf.push.provider_unknown') return 'not_enabled';
      if (error.code === 'errors.ntf.push.token_invalid') return 'invalid';
    }
    throw error;
  }
}

/** Ends this phone's token on the server (signing out, or the person turning push off here). A phone that is offline is cleaned by the server when it revokes the session. */
export async function unregisterPush(api: ApiClient): Promise<void> {
  try {
    await api.json('DELETE', `/api/ntf/push-tokens/${PUSH_PROVIDER}`);
  } catch (error) {
    if (!(error instanceof OfflineError) && !(error instanceof ApiError && (error.status === 404 || error.status === 400))) throw error;
  }
}

/** A push carries only `titleKey`, `link` and `language` (NTF-06): the client shows nothing else. */
export interface PushPayload {
  titleKey: string | null;
  link: string | null;
  language: string | null;
}

export function readPush(data: unknown): PushPayload {
  const d = (typeof data === 'object' && data !== null ? data : {}) as Record<string, unknown>;
  const text = (v: unknown, max: number) => (typeof v === 'string' && v.length > 0 && v.length <= max ? v : null);
  return { titleKey: text(d.titleKey, 120), link: text(d.link, 300), language: text(d.language, 8) };
}

// ------------------------------------------------------------------ the notices and the choice of alerts (part G12; FR-HRM-NTF-09, FR-HRM-NTF-04). Online only: nothing is kept on the phone.
export interface Notice {
  id: string;
  title: string;
  body: string;
  link: string | null;
  createdAt: string;
  read: boolean;
}

export async function fetchNotices(api: ApiClient, offset: number): Promise<{ items: Notice[]; total: number; unread: number }> {
  const b = obj((await api.json<unknown>('GET', `/api/ntf/centre/items?limit=20&offset=${offset}`)).body);
  const items = list(b.items).flatMap((i) => (str(i.id) ? [{ id: i.id as string, title: str(i.title) ?? '', body: str(i.body) ?? '', link: str(i.link), createdAt: str(i.createdAt) ?? '', read: str(i.readAt) !== null }] : []));
  return { items, total: num(b.total) ?? items.length, unread: num(b.unread) ?? 0 };
}

export const markNoticeRead = (api: ApiClient, id: string) => api.json('POST', `/api/ntf/centre/items/${id}/read`);
export const markAllNoticesRead = (api: ApiClient) => api.json('POST', '/api/ntf/centre/items/read-all');

export interface PushChoice {
  group: string;
  /** The server's names of the group, by language. */
  names: Record<string, string>;
  enabled: boolean;
  mandatory: boolean;
}

/** The person's phone-alert choices, one per group of the company's notices. */
export async function fetchPushChoices(api: ApiClient): Promise<PushChoice[]> {
  const b = obj((await api.json<unknown>('GET', '/api/ntf/centre/preferences')).body);
  const groups = obj(b.groupNames);
  return list(b.preferences).flatMap((p) => (p.channel === 'push' && str(p.eventGroup) ? [{ group: p.eventGroup as string, names: names(groups[p.eventGroup as string]), enabled: yes(p.enabled), mandatory: yes(p.mandatory) }] : []));
}
