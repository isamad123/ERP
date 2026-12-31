// Scheduled file exchanges (S1.74d1; FR-KRN-INT-06, screen FR-ADM-INT-05, R-2202): files that come in from a folder or an SFTP server, and exports that go out. Whoever saves an exchange owns it: its
// runs act with that person's rights.
import { requestJson } from './client';
import { saveFile } from './exports';
import type { Names } from './workflow';

export type ExchangeContent = 'import' | 'exchange_rates' | 'export';
export type Frequency = 'hourly' | 'daily' | 'weekly' | 'monthly';
export interface Timing { frequency: Frequency; runTime: string; timeZone: string; weekday: number | null; monthDay: number | null }
export interface OutgoingList { query?: unknown; search?: string | null; sort?: string | null; language?: string | null; columns?: string[] }
export interface FileExchange extends Timing {
  id: string; name: string; companyId: string; direction: 'inbound' | 'outbound'; transport: 'folder' | 'sftp'; connectorId: string | null; folder: string; ownerName: string | null; ownerId: string;
  filePattern: string | null; templateId: string | null; autoCommit: boolean; fileName: string | null; source: string | null; format: 'csv' | 'xlsx' | null; definition: OutgoingList | null;
  status: 'active' | 'paused'; pausedReason: string | null; consecutiveFailures: number; nextRunAt: string; lastRunAt: string | null; rowVersion: number; content: ExchangeContent;
  /** The file holds the rows of every company the owner may see, whatever company the exchange is filed under. */
  allCompanies: boolean; templateName: Names | null;
  /** Why the last run failed, while the exchange keeps failing. */
  lastErrorKey: string | null;
}
export interface ExchangeWrite extends Timing {
  name: string; companyId: string; direction: 'inbound' | 'outbound'; transport: 'folder' | 'sftp'; connectorId: string | null; folder: string; content: ExchangeContent; rowVersion: number | null;
  filePattern?: string; templateId?: string | null; autoCommit?: boolean; fileName?: string; source?: string | null; format?: string | null; query?: unknown; search?: string | null; sort?: string | null; language?: string | null; columns?: string[];
}
export interface ExchangeRun {
  id: string; dueAt: string; status: 'checking' | 'committing' | 'attention' | 'exporting' | 'done' | 'duplicate' | 'failed'; fileName: string | null; sizeBytes: number | null; archived: boolean; importBatchId: string | null;
  errorKey: string | null; finishedAt: string | null;
}

/** What a new outgoing exchange can be made of (R-2208): the lists this person may export, whether each can be limited to one company, and the columns they may see. A custom field brings its names; the others are labels. */
export interface ExportSource { code: string; alwaysHeld: boolean; limitedToCompany: boolean; area: string }
export interface ExportSourceColumn { field: string; key: string; fieldClass: string | null; access: 'visible' | 'masked'; names: Names | null; /** Names the person of a row: a file that is made by itself leaves it out (R-3902). */ personName?: boolean }

const base = '/api/itg/file-exchanges';
const at = (id: string) => `${base}/${encodeURIComponent(id)}`;

export const fileExchangesApi = {
  list: () => requestJson<FileExchange[]>('GET', base),
  save: (id: string | null, body: ExchangeWrite) => requestJson<FileExchange>(id ? 'PUT' : 'POST', id ? at(id) : base, { body }),
  act: (id: string, action: 'pause' | 'resume' | 'run') => requestJson<FileExchange>('POST', `${at(id)}/${action}`),
  sources: () => requestJson<ExportSource[]>('GET', '/api/itg/exports/sources'),
  columns: (code: string, companyId: string) => requestJson<ExportSourceColumn[]>('GET', `/api/itg/exports/sources/${encodeURIComponent(code)}/columns?companyId=${encodeURIComponent(companyId)}`),
  runs: (id: string) => requestJson<ExchangeRun[]>('GET', `${at(id)}/runs`),
  copy: (id: string, run: ExchangeRun) => saveFile(`${at(id)}/runs/${encodeURIComponent(run.id)}/file`, run.fileName ?? 'file'),
};
