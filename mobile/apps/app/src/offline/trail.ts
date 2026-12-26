// The erase of what the trail service holds (slice S1.81e, R-2269), beside the erase of the encrypted database and in every build: a package without the function may follow one that had it.
import { trailNative } from '../../modules/erp-trail/src';

/** Stops the service and removes its key and files. Rejects when something is still there, so the erase step is run again. */
export const eraseTrail = async (): Promise<void> => trailNative?.erase();
