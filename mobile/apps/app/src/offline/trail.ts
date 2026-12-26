// The erase of what the trail service holds (slice S1.81e, R-2269), beside the erase of the encrypted database and in every build: a package without the function may follow one that had it.
import { trailNative } from '../../modules/erp-trail/src';

/** Stops the service and removes its key and files. Rejects when something is still there, so the erase step is run again. */
export const eraseTrail = async (): Promise<void> => trailNative?.erase();

/**
 * Whether the session's state ends a trail (R-2264, R-2276): nobody is signed in, or a screen stands before the app that offers no check-out, pause or sign-out. A locked app is still a session,
 * and so is one that asks for a second factor.
 */
export const endsTrail = (screen: string): boolean => ['setup', 'sign_in', 'signed_out', 'wiped', 'update', 'approval'].includes(screen);

/** 1 when the service still holds something the server has not had: counted with the queue before anybody erases it (FR-HRM-OFF-12, R-1980). */
export const trailWaits = (): number => (trailNative?.status().held ? 1 : 0);
