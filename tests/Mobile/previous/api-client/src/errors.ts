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
