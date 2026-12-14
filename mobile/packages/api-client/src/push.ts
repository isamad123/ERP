import { ApiError, OfflineError } from './errors.ts';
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
