// Hand-written client of the payroll journal export (slice S1.45; FR-XM-27, D-43): accounting events waiting to be exported, the preview of the journal lines they make, the export (a file the
// customer's accounting package reads), the export history, and the journal of one finalized pay run. Every amount is the server's number, shown through the money formatter and never
// worked out here. The mapping of a payroll item to accounts is the generated table `itg.account_mappings` (its screen uses the list and form engine).
import { problemOf, requestJson, send } from './client';

const enc = encodeURIComponent;
const base = '/api/hrm/journals';

export interface JournalEvent {
  id: string; companyId: string; sourceType: string; sourceId: string; reference: string; version: number; date: string; currency: string; total: number | null;
  factCount: number; supersedesId: string | null; superseded: boolean; exportId: string | null; createdAt: string;
}
export interface WaitingAnswer { events: JournalEvent[]; formats: string[] }
export interface JournalLine {
  lineNo: number; reference: string; date: string; account: string; debit: number | null; credit: number | null; currency: string;
  allocation: string | null; project: string | null; memo: string | null; reverses: string | null;
}
export interface Unmapped { kind: string; key: string; allocation: string | null }
export interface JournalPreview {
  lines: JournalLine[]; unmapped: Unmapped[]; totalDebit: number; totalCredit: number; balanced: boolean; complete: boolean; exportable: boolean;
}
export interface JournalExport {
  id: string; companyId: string; format: string; periodFrom: string; periodTo: string; eventCount: number; lineCount: number; totalDebit: number; currency: string;
  checksum: string; status: string; createdBy: string; createdAt: string; reused: boolean;
}
export interface RunJournalAnswer { runId: string; status: string; events: JournalEvent[]; preview: JournalPreview | null; formats: string[] }
export interface RunExportAnswer { export: JournalExport; runStatus: string; posted: boolean }

/** The source types of an accounting event the product knows; any other code is shown as it is. */
export const SOURCE_TYPES = ['hrm.pay_run', 'hrm.loan.disbursed', 'hrm.loan.receipt', 'hrm.expense_claim.approved', 'hrm.benefit_claim.approved'] as const;

/** The extension of a downloaded file follows the format code (a code that names JSON is JSON, the rest are delimited text). */
export const fileExtension = (format: string) => (format.toLowerCase().includes('json') ? 'json' : 'csv');

async function saveAs(path: string, fallbackName: string): Promise<void> {
  const response = await send('GET', path);
  if (!response.ok) throw await problemOf(response);
  const disposition = response.headers.get('Content-Disposition') ?? '';
  const named = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition)?.[1];
  const url = URL.createObjectURL(await response.blob());
  const link = document.createElement('a');
  link.href = url;
  link.download = named ? decodeURIComponent(named) : fallbackName;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
}

export const journalApi = {
  waiting: (companyId: string, signal?: AbortSignal) => requestJson<WaitingAnswer>('GET', `${base}/waiting?companyId=${enc(companyId)}`, signal ? { signal } : {}),
  preview: (companyId: string, eventIds: string[], signal?: AbortSignal) => requestJson<JournalPreview>('POST', `${base}/preview`, { body: { companyId, eventIds }, ...(signal ? { signal } : {}) }),
  export: (companyId: string, eventIds: string[], format: string) => requestJson<JournalExport>('POST', `${base}/exports`, { body: { companyId, eventIds, format } }),
  exports: (companyId: string, limit: number, signal?: AbortSignal) => requestJson<{ items: JournalExport[] }>('GET', `${base}/exports?companyId=${enc(companyId)}&limit=${limit}`, signal ? { signal } : {}),
  /** Saves the file the browser keeps, sent with the signed-in session (never a link with a token). */
  download: (item: JournalExport) => saveAs(`${base}/exports/${enc(item.id)}/file?companyId=${enc(item.companyId)}`, `journal-${item.checksum.slice(0, 8)}.${fileExtension(item.format)}`),
  run: (runId: string, signal?: AbortSignal) => requestJson<RunJournalAnswer>('GET', `/api/hrm/pay-runs/${enc(runId)}/journal`, signal ? { signal } : {}),
  exportRun: (runId: string, format: string) => requestJson<RunExportAnswer>('POST', `/api/hrm/pay-runs/${enc(runId)}/journal/export`, { body: { format } }),
};
