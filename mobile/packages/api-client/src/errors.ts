/** A problem-details answer (`application/problem+json`). `title` is a stable localization key (docs/runbooks/mobile-api.md section 7). */
export class ApiError extends Error {
  constructor(
    readonly status: number,
    /** The localization key, for example `errors.sync.conflict`. */
    readonly code: string,
    readonly extensions: Record<string, unknown> = {},
  ) {
    super(code);
    this.name = 'ApiError';
  }

  get receipt(): Receipt | undefined {
    return this.extensions.receipt as Receipt | undefined;
  }

  get retryAfterSeconds(): number | undefined {
    const value = this.extensions.retryAfterSeconds ?? this.extensions.retryAfter;
    return typeof value === 'number' ? value : undefined;
  }
}

/**
 * The whole customer is shut (suspended, its licence locked, only read-only, not found): the server turned the request away before it looked at it, so the answer says nothing about the action or
 * the file, which waits for the customer to open again (S1.76a, R-1970).
 */
export const customerShut = (error: unknown): boolean => error instanceof ApiError && /^errors\.(tenant|licence)\./.test(error.code);

/**
 * The server turned the request away before it looked at it: the customer is shut, the app is too old (426), the phone is blocked, or the company has no licence for the app. Without a receipt that is
 * no answer to the action or the file, which waits (S1.76a, R-1970, R-1977).
 */
export const notJudged = (error: unknown): boolean =>
  customerShut(error) || (error instanceof ApiError && (error.status === 426 || error.code === 'errors.iam.device.blocked' || error.code === 'errors.iam.device.not_licensed'));

/** Nothing can be asked of the server now: no connection, or the customer is shut. The session is not over; the app goes on as it does offline, within the offline limit (S1.76a, R-1976). */
export const unreachable = (error: unknown): boolean => error instanceof OfflineError || customerShut(error);

/** The text key of a code that shares its words with another one, so the catalogue holds each sentence once (S1.76a, R-1978). */
export const textKeyOf = (code: string): string => {
  if (code === 'errors.licence.locked') return 'errors.tenant.locked';
  if (code === 'errors.iam.device.update_required') return 'sync.reason.update_required';
  return /^errors\.tenant\.(maintenance|not_found)$/.test(code) ? 'errors.tenant.unavailable' : code;
};

/** The network did not answer: offline, reset, timed out. Never a server decision; the action stays queued. */
export class OfflineError extends Error {
  constructor(override readonly cause: unknown) {
    super('offline');
    this.name = 'OfflineError';
  }
}

export type ReceiptOutcome = 'accepted' | 'rejected' | 'in_review' | 'duplicate' | 'conflict';

export interface Receipt {
  key: string;
  command: string;
  outcome: ReceiptOutcome;
  resultRef?: string | null;
  errorCode?: string | null;
  receivedAt: string;
  capturedAt?: string | null;
  deviceTime?: string | null;
  clockFlagged?: boolean;
  conflictRule?: string | null;
  choices?: string[] | null;
  replayed?: boolean;
}
