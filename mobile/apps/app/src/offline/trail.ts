// The erase of what the trail service holds (slice S1.81e, R-2269), beside the erase of the encrypted database and in every build: a package without the function may follow one that had it.
import { trailNative } from '../../modules/erp-trail/src';
import type { SecureKeyStore } from '../auth/ports';

/** What must outlive a sign-out and somebody else's sign-in, in the phone's secure store by person (R-2275, R-2276). No name, position, place or time is in it. */
export const NOTES = 'erp.trail.notes';

export interface TrailNote {
  /** They took their yes back and the server has not heard it. */
  withdrawn?: { companyId: string; versionNo: number };
  /** The check-out they made on this phone, as long as the server may still hold the session open. */
  out?: string;
}

/** A wipe keeps nothing of the company but a withdrawal it has not heard (review L8): without it somebody who took their yes back would be recorded again. */
export async function wipeNotes(store: SecureKeyStore): Promise<void> {
  const all = await store.get(NOTES).then((raw) => JSON.parse(raw ?? '{}') as Record<string, TrailNote>).catch(() => ({}));
  const owed = Object.entries(all).flatMap(([person, { withdrawn }]) => (withdrawn ? [[person, { withdrawn }]] : []));
  await (owed.length > 0 ? store.set(NOTES, JSON.stringify(Object.fromEntries(owed))) : store.remove(NOTES));
}

/** Stops the service and removes its key and files. Rejects when something is still there, so the erase step is run again. */
export const eraseTrail = async (): Promise<void> => trailNative?.erase();

/**
 * Whether the session's state ends a trail (R-2264, R-2276): nobody is signed in, or a screen stands before the app that offers no check-out, pause or sign-out. A locked app is still a session,
 * and so is one that asks for a second factor.
 */
export const endsTrail = (screen: string): boolean => ['setup', 'sign_in', 'signed_out', 'wiped', 'update', 'approval'].includes(screen);

/** 1 when the service still holds something the server has not had: counted with the queue before anybody erases it (FR-HRM-OFF-12, R-1980). */
export const trailWaits = (): number => (trailNative?.status().held ? 1 : 0);
