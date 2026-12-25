import { reasonCode } from './attendance.ts';
import { textKeyOf } from './errors.ts';
import type { OutboxItem, OutboxOptions } from './outbox.ts';
import { defaultOutboxOptions } from './outbox.ts';
import { taskReasonCode } from './tasks.ts';

/** The reasons a sync may not be moving, in plain-language keys the screens map to text (FR-HRM-OFF-10). */
export type SyncReason = 'offline' | 'session' | 'shut' | 'locked' | 'update_required' | 'failing' | 'clock' | 'conflicts' | 'in_review' | 'idle';

export interface SyncStatus {
  /** Captured on this phone or being sent. */
  waiting: number;
  uploading: number;
  accepted: number;
  rejected: number;
  inReview: number;
  /** Items whose sending keeps failing, past the configured number (OFF-09). */
  failing: number;
  conflicts: number;
  lastSyncedAt: string | null;
  /** Largest absolute clock difference seen on a recent action, in seconds; flagged when the server said so (OFF-14). */
  clockSkewSeconds: number | null;
  clockFlagged: boolean;
  reasons: SyncReason[];
  /** Nothing to do and nothing wrong: shown as "everything is up to date". */
  upToDate: boolean;
}

export interface SyncFacts {
  items: readonly OutboxItem[];
  lastSyncedAt: Date | null;
  online: boolean;
  /** Stored data locked by the policy's offline limit (OFF-11). */
  locked: boolean;
  sessionEnded: boolean;
  /** The whole customer is suspended or its licence locked: nothing the person can do, least of all sign out, which would erase what waits (S1.76a, R-1973). */
  shut?: boolean;
  updateRequired: boolean;
}

/**
 * What the Sync status screen and the status bar show, worked out from the outbox and the phone's state (pure; S1.65c item 17; OFF-10, OFF-14). An item is "waiting" while it is
 * captured or uploading; "accepted" only after the server's receipt.
 */
export function describeSync(facts: SyncFacts, options: Pick<OutboxOptions, 'failureNoticeAfter'> = defaultOutboxOptions): SyncStatus {
  const count = (state: OutboxItem['state']) => facts.items.filter((i) => i.state === state).length;
  const uploading = count('uploading');
  const waiting = count('captured') + uploading;
  const rejected = count('rejected');
  const conflicts = facts.items.filter((i) => i.state === 'rejected' && i.conflict !== null).length;
  const failing = facts.items.filter((i) => i.state === 'captured' && i.failures >= options.failureNoticeAfter).length;
  const skews = facts.items.map((i) => i.skewSeconds).filter((s): s is number => s !== null).map(Math.abs);
  const clockFlagged = facts.items.some((i) => i.clockFlagged);
  const reasons: SyncReason[] = [];
  if (facts.updateRequired) reasons.push('update_required');
  if (facts.shut) reasons.push('shut');
  else if (facts.sessionEnded) reasons.push('session');
  if (facts.locked) reasons.push('locked');
  if (!facts.online) reasons.push('offline');
  if (failing > 0) reasons.push('failing');
  if (clockFlagged) reasons.push('clock');
  if (conflicts > 0) reasons.push('conflicts');
  if (count('in_review') > 0) reasons.push('in_review');
  const blocking = reasons.some((r) => r !== 'in_review');
  return {
    waiting,
    uploading,
    accepted: count('accepted'),
    rejected,
    inReview: count('in_review'),
    failing,
    conflicts,
    lastSyncedAt: facts.lastSyncedAt ? facts.lastSyncedAt.toISOString() : null,
    clockSkewSeconds: skews.length ? Math.max(...skews) : null,
    clockFlagged,
    reasons: reasons.length ? reasons : ['idle'],
    upToDate: waiting === 0 && rejected === 0 && !blocking,
  };
}

/**
 * The text key of a refused, conflicting or failing item's reason (OFF-09): the function's own words for it (the same its screen shows), else the server's code when the app has a text for
 * it, else a general sentence, never a raw code. S1.76a, R-1795: the Sync status screen knew only its own few codes and said "Something went wrong. Try again." to a refusal. The refusals
 * every action can get (too old, the clock, not employed that day, not allowed) use the words the attendance and task functions already have, so the catalogue holds each sentence once.
 */
export function plainReason(item: Pick<OutboxItem, 'command' | 'reason' | 'state'>, known: (key: string) => boolean): string {
  const { reason, command } = item;
  if (reason) {
    const task = `tf.reason.${taskReasonCode(reason === 'errors.access.forbidden' ? 'errors.http.403' : reason)}`;
    const time = `att.reason.${reasonCode(reason)}`;
    const shared = reason === 'errors.access.forbidden' ? task : reason.startsWith('errors.sync.') ? time : textKeyOf(reason);
    for (const key of [command.startsWith('hrm.task.') ? task : command.startsWith('hrm.attendance.') ? time : shared, shared]) {
      if (!key.endsWith('.generic') && known(key)) return key;
    }
  }
  return item.state === 'rejected' ? 'sync.item.refused' : 'errors.client.unexpected';
}

/** The words the person typed into a refused action that no other screen holds any more, so they can use them again (S1.76a, R-1793). */
export function refusedWords(item: Pick<OutboxItem, 'state' | 'body' | 'redactAccepted'>): string[] {
  if (item.state !== 'rejected' || !item.redactAccepted || typeof item.body !== 'object' || item.body === null) return [];
  const body = item.body as Record<string, unknown>;
  return item.redactAccepted.map((field) => body[field]).filter((v): v is string => typeof v === 'string' && v.length > 0);
}

/** How long ago, in whole minutes, with the injected time (a negative gap, a phone clock behind the last sync, shows as 0). */
export function minutesSince(at: string | null, now: Date): number | null {
  if (!at) return null;
  return Math.max(0, Math.floor((now.getTime() - Date.parse(at)) / 60_000));
}
