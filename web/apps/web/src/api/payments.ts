// Hand-written client of payment batches, bank files, the bank's reply and failed payments (slice S1.40a; FR-HRM-PAY-23 to PAY-25, GHR-06). Every decision is the server's.
// Amounts arrive as JSON numbers of at most four decimals and are shown through the money formatter; a salary-class amount the person may not read is absent from the answer.
// A bank file is fetched as bytes and saved by the browser; nothing about it (nor a full account number) is kept in browser storage.
import { problemOf, requestJson, send } from './client';

const enc = encodeURIComponent;
const qs = (params: Record<string, string | number | null | undefined>) => {
  const parts = Object.entries(params).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length > 0 ? `?${parts.join('&')}` : '';
};

export type PaymentMode = 'bank_transfer' | 'cheque' | 'cash' | 'mobile_wallet' | string;
export interface BatchSummary {
  id: string; batchNo: string; payRunId: string; companyId: string; mode: PaymentMode; kind: 'regular' | 'repayment' | string;
  status: 'generated' | 'validated' | 'downloaded' | 'partially_paid' | 'paid' | 'cancelled' | string;
  lineCount: number; currencyCode: string; valueDate: string | null; companyBankAccountId: string | null; templateId: string | null;
  validatedAt: string | null; downloadedAt: string | null; downloadedByName?: string | null; fileId: string | null; fileChecksum: string | null;
  cancelledAt: string | null; cancelReason: string | null; rowVersion: number; totalAmount?: number | null;
}
export interface Coverage {
  runId: string; status: string; net?: number | null; active?: number | null; covered: boolean; lines: Record<string, number>; paid?: number | null; failed: number;
  /** The company's own accounts and the bank file layouts by name, for whoever may make the batches (gap part G2). */
  companyAccounts?: CompanyAccountChoice[]; bankTemplates?: { id: string; code: string; language: string }[];
}
export interface CompanyAccountChoice { id: string; bankCode: string; bankName: Record<string, string> | null; accountTitle: string; currencyCode: string }
export interface ValidationItem { code: string; lineNo: number | null; blocking: boolean }
export interface ValidationResult { at?: string | null; batchId?: string; passed?: boolean; blocking: number; warnings: number; items: ValidationItem[] }
export interface PaymentLine {
  id: string; lineNo: number; reference: string; employmentId: string; employeeNo: string | null; status: 'pending' | 'issued' | 'paid' | 'failed' | 'reissued' | string; mode: PaymentMode;
  accountTitle: string | null; bankId: string | null; accountNumber: string | null; iban: string | null; bankReference: string | null; failureReason: string | null;
  reissuedInReference: string | null; valueDate: string | null; statusAt: string | null; splitNote: string | null; amount?: number | null;
}
/** Payments said to be made without a file of the bank (G23): who said it, when, and what they know it from. One with the source `reply` is a file of the bank loaded by the person who made the batch. */
export type Confirmation = { at: string; by: string; byName: string | null; lines: number; alone: boolean } & ({ source?: undefined; valueDate: string; reference: string; reason: string } | { source: 'reply'; checksum: string });
export interface BatchDetail {
  batch: BatchSummary; validation: ValidationResult | null; lines: PaymentLine[]; total: number;
  /** Payments of this batch that wait to be paid again. */
  payAgain: number;
  /** Whether the person may say, with or without a file of the bank, that it made the waiting payments; null when there is nothing to say or no right to. */
  confirm: { answer: 'yes' | 'alone' | 'somebody_else'; waiting: number } | null;
  confirmations: Confirmation[];
}
/** What the server says when a refused payment would go to the account the bank refused, or to none: the people, and how many others can be paid now. */
export interface SameAccount { count: number; others: number; lines: { lineNo: number; employeeNo: string | null }[] }
export interface DownloadAnswer { batchId: string; fileId: string; checksum: string; downloadedAt: string; downloadedBy: string; first: boolean }
export interface ReplyMapping {
  delimiter: string; hasHeader: boolean; referenceColumn: string; statusColumn: string; paidValues: string[]; failedValues: string[];
  bankReferenceColumn?: string; reasonColumn?: string; dateColumn?: string; dateFormat?: string;
}
export interface ReplyResult {
  batchId: string; rows: number; paid: number; failed: number; unchanged: number; unknown: { rowNo: number; reference: string; otherBatch: boolean }[];
  rejected: { rowNo: number; problem: string }[]; batchStatus: string; runPaid: boolean;
}
export interface MakeBody { companyBankAccountId?: string; walletBankAccountId?: string; templateId?: string; walletTemplateId?: string; valueDate?: string }
export interface InstructionProblem { employmentId: string; employeeNo: string | null; code: string }
export interface FailedItem {
  lineId: string; batchId: string; batchNo: string; reference: string; payRunId: string; employmentId: string; employeeNo: string | null; reason: string | null;
  bankReference: string | null; failedAt: string | null; mode: PaymentMode; account: 'corrected' | 'same' | 'none'; amount?: number | null;
}
export interface Page<T> { total: number; items: T[] }

export const paymentsApi = {
  make: (runId: string, body: MakeBody) => requestJson<{ items: BatchSummary[]; nothingToPay?: boolean }>('POST', `/api/hrm/pay-runs/${enc(runId)}/payment-batches`, { body }),
  coverage: (runId: string, signal?: AbortSignal) => requestJson<Coverage>('GET', `/api/hrm/pay-runs/${enc(runId)}/payment-coverage`, { signal }),
  batches: (runId: string, signal?: AbortSignal) => requestJson<Page<BatchSummary>>('GET', `/api/hrm/payment-batch-views${qs({ runId, limit: 200, offset: 0 })}`, { signal }),
  detail: (id: string, limit: number, offset: number, signal?: AbortSignal) => requestJson<BatchDetail>('GET', `/api/hrm/payment-batches/${enc(id)}/detail${qs({ limit, offset })}`, { signal }),
  validate: (id: string) => requestJson<ValidationResult>('POST', `/api/hrm/payment-batches/${enc(id)}/validate`),
  download: (id: string) => requestJson<DownloadAnswer>('POST', `/api/hrm/payment-batches/${enc(id)}/download`),
  cancel: (id: string, reason: string) => requestJson<{ cancelled: BatchSummary[] }>('POST', `/api/hrm/payment-batches/${enc(id)}/cancel`, { body: { reason } }),
  statusImport: (id: string, content: string, mapping: ReplyMapping | null, fileName: string | null) =>
    requestJson<ReplyResult>('POST', `/api/hrm/payment-batches/${enc(id)}/status-import`, { body: { content, mapping, ...(fileName ? { fileName } : {}) } }),
  reissue: (id: string, body: { lineIds?: string[]; templateId?: string; companyBankAccountId?: string; valueDate?: string; sameAccountReason?: string; onlyCorrected?: boolean } = {}) =>
    requestJson<{ items: BatchSummary[]; reissued: { oldLineId: string; newLineId: string }[] }>('POST', `/api/hrm/payment-batches/${enc(id)}/reissue`, { body }),
  confirm: (id: string, body: { valueDate: string; reference: string; reason: string; exceptLineNos: number[] }) =>
    requestJson<{ batchId: string; paid: number; waiting: number; alone: boolean; batchStatus: string; runPaid: boolean }>('POST', `/api/hrm/payment-batches/${enc(id)}/confirm`, { body }),
  mark: (lineId: string, body: { status: 'issued' | 'paid'; reference?: string; valueDate?: string }) =>
    requestJson<{ lineId: string; status: string; batchStatus: string; runPaid: boolean }>('POST', `/api/hrm/payment-lines/${enc(lineId)}/mark`, { body }),
  reveal: (lineId: string) => requestJson<{ id: string; accountNumber: string | null; iban: string | null }>('GET', `/api/hrm/payment-lines/${enc(lineId)}/reveal`),
  failed: (runId: string | null, limit: number, offset: number, signal?: AbortSignal) =>
    requestJson<Page<FailedItem>>('GET', `/api/hrm/payment-failed-queue${qs({ runId, limit, offset })}`, { signal }),
  /** The bytes of a stored file (the bank file), for the browser to save. */
  fileBytes: async (fileId: string): Promise<Blob> => {
    const response = await send('GET', `/api/doc/attachments/${enc(fileId)}/content`);
    if (!response.ok) throw await problemOf(response);
    return response.blob();
  },
};
