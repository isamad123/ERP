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
