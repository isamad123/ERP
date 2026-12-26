// Erasing the company's data from the phone (slice S1.65b Build item 10; MOB-28, OFF-12, MSEC-04). Two causes: the server ordered it (the phone was revoked:
// 401 `errors.iam.device.wipe_required`), or the person moves the phone to another company's host (a host change always wipes first). The order matters:
// the refresh token that proves the wipe to the server is read first, then the database, files and keys go, then the server is told. If the network fails
// at that last step, only that one token is kept, under its own key, and sent again at the next start. Nothing else of the company stays
// but one thing (S1.81e, R-2276): that a person took back their agreement to be recorded at work and the company has not heard it yet (the person's id, the company's and the notice's number).

export type WipeCause = 'revoked' | 'host_change';

export interface WipePorts {
  /** Actions captured on this phone and not yet accepted by the server (OFF-12): they are lost with the wipe, and the person is told how many. */
  unsynced?(): Promise<number>;
  /** The refresh token of the ended session (from the secure store), read before anything is erased. */
  refreshToken(): Promise<string | null>;
  /** The encrypted database file (its key goes with `eraseKeys`). */
  eraseDatabase(): Promise<void>;
  /** Downloaded and captured files of the app's private folder. */
  eraseFiles(): Promise<void>;
  /** Every secure-store entry of the company: tokens, the database key, the installation identifier, the fixed host, preferences. */
  eraseKeys(): Promise<void>;
  /** Tells the server the phone erased its data (`POST /api/iam/auth/device-wipe`); `offline` when the network did not answer. */
  confirm(refreshToken: string): Promise<'confirmed' | 'offline' | 'refused'>;
  /** Keeps (or with null, forgets) the one token needed to confirm later. */
  keepPendingConfirmation(refreshToken: string | null): Promise<void>;
}

export interface WipeOutcome {
  cause: WipeCause;
  /** Unsynchronized actions that were deleted (shown to the person, OFF-12). */
  discardedUnsynced: number;
  /** The server knows (revoked only; a host change has nothing to confirm). */
  confirmed: boolean;
  /** Something could not be erased: the app shows the failure and refuses to run until a retry succeeds. */
  failed: string[];
}

/**
 * Erases everything, each step even when an earlier one failed (a failure is reported, never a reason to keep the rest). A revoked phone then confirms with
 * the token read at the start; a host change confirms nothing.
 */
export async function wipeDevice(cause: WipeCause, ports: WipePorts): Promise<WipeOutcome> {
  let discarded = 0;
  try {
    discarded = (await ports.unsynced?.()) ?? 0;
  } catch {
    discarded = 0;
  }
  let token: string | null = null;
  try {
    token = cause === 'revoked' ? await ports.refreshToken() : null;
  } catch {
    token = null;
  }
  const failed: string[] = [];
  for (const [name, step] of [['database', ports.eraseDatabase], ['files', ports.eraseFiles], ['keys', ports.eraseKeys]] as const) {
    try {
      await step.call(ports);
    } catch {
      failed.push(name);
    }
  }
  let confirmed = false;
  if (token !== null) {
    const answer = await ports.confirm(token).catch(() => 'offline' as const);
    confirmed = answer === 'confirmed';
    // Offline: keep only this token to confirm at the next start. Refused (already confirmed, or the server no longer knows it): nothing to keep.
    await ports.keepPendingConfirmation(answer === 'offline' ? token : null);
  }
  return { cause, discardedUnsynced: discarded, confirmed, failed };
}

/** At start: a confirmation that could not be sent earlier is sent now; the token is forgotten once the server answered either way. */
export async function confirmPendingWipe(pending: string | null, ports: Pick<WipePorts, 'confirm' | 'keepPendingConfirmation'>): Promise<boolean> {
  if (pending === null) {
    return false;
  }
  const answer = await ports.confirm(pending).catch(() => 'offline' as const);
  if (answer !== 'offline') {
    await ports.keepPendingConfirmation(null);
  }
  return answer === 'confirmed';
}
