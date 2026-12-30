// Hand-written client of letters (slice S1.24b; FR-HRM-DOC-04, -05, -07, -08). The list, the actions and the types go through these endpoints, which check access again (data scope, the
// salary rule, the employee's own letters). The PDF of an issued letter is the file attached to the letter under the owner type `hrm.employee_letters`, fetched through the signed-in client
// (no token in an address). Texts in answers are server keys, shown through `useText().server(key)`.
import { problemOf, requestJson, send } from './client';

export const LETTER_OWNER = 'hrm.employee_letters';

export type LetterStatus = 'draft' | 'pending_approval' | 'approved' | 'issued' | 'acknowledged' | 'cancelled';
export interface LetterEntry {
  id: string; employmentId: string; employeeNo: string | null; employeeName: string | null; letterType: string; typeLabel: Record<string, string>; letterNo: string | null; status: LetterStatus;
  language: string | null; containsSalary: boolean; needsApproval: boolean; issuedAt: string | null; emailedAt: string | null; acknowledgedAt: string | null; cancelledAt: string | null; cancelReason: string | null;
  replacesLetterId: string | null; workflowInstanceId: string | null; sourceType: string | null; sourceId?: string | null; createdAt: string; rowVersion: number;
  /** A draft that states a salary the reader may not see: it does not open, only cancelling is possible (R-3521). */
  cancelOnly?: boolean;
}
export interface LetterPage { items: LetterEntry[]; total: number }
export interface LetterFilter { employmentId?: string; status?: string; letterType?: string; mine?: boolean; toAcknowledge?: boolean; pageSize?: number }
/** How a letter type states the salary (R-3301): never; when the maker may see it for this person; always. */
export type LetterSalary = 'none' | 'optional' | 'required';
/** Who handles a type (R-3353): HR alone, or HR and, where it states a salary, payroll. */
export type LetterHandler = 'hr' | 'hr_and_payroll';
/** One letter with the values it was made with; a salary among them is exact text and is not read by any page. */
export interface LetterDetail { letter: LetterEntry; data: { letter?: { text?: string | null } } }
export interface LetterTypeRow {
  code: string; label: Record<string, string>; needsApproval: boolean; selfService: boolean; fields: string[]; eventKinds: string[]; containsSalary: boolean; isActive: boolean; isSystem: boolean; itemId: string; rowVersion: number;
  salary: LetterSalary; needsText: boolean; handledBy: LetterHandler;
  /** The type states amounts by fields of its own (the final settlement): there is nothing to choose. */
  ownSalaryFields: boolean;
}
export interface LetterTypeWrite { code?: string; label?: Record<string, string>; needsApproval?: boolean; selfService?: boolean; fields?: string[]; eventKinds?: string[]; isActive?: boolean; rowVersion?: number; salary?: LetterSalary; needsText?: boolean; handledBy?: LetterHandler }

const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const lettersApi = {
  list: (filter: LetterFilter, signal?: AbortSignal) => requestJson<LetterPage>('GET', '/api/hrm/letters' + query({ ...filter, pageSize: filter.pageSize ?? 200 }), { signal }),
  draft: (body: { employmentId: string; letterType: string; language?: string; text?: string }) => requestJson<LetterEntry>('POST', '/api/hrm/letters', { body }),
  /** One letter with its values; the server logs the look at one that states a salary. */
  get: (id: string, signal?: AbortSignal) => requestJson<LetterDetail>('GET', `/api/hrm/letters/${id}`, { signal }),
  /** The maker's own words of a draft; empty takes them away. */
  changeText: (id: string, text: string, rowVersion: number) => requestJson<LetterEntry>('PUT', `/api/hrm/letters/${id}/text`, { body: { text, rowVersion } }),
  /** The letter the event proposes (the first active type that names the event's kind). */
  fromEvent: (eventId: string, language: string) => requestJson<LetterEntry>('POST', `/api/hrm/letters/from-event/${encodeURIComponent(eventId)}`, { body: { language } }),
  submit: (id: string, rowVersion: number) => requestJson<LetterEntry>('POST', `/api/hrm/letters/${id}/submit`, { body: { rowVersion } }),
  issue: (id: string, rowVersion: number) => requestJson<LetterEntry>('POST', `/api/hrm/letters/${id}/issue`, { body: { rowVersion } }),
  cancel: (id: string, body: { reason: string; reissue: boolean; rowVersion: number }) => requestJson<unknown>('POST', `/api/hrm/letters/${id}/cancel`, { body }),
  acknowledge: (id: string, rowVersion: number) => requestJson<LetterEntry>('POST', `/api/hrm/letters/${id}/acknowledge`, { body: { rowVersion } }),
  request: (body: { letterType: string; language?: string }) => requestJson<LetterEntry>('POST', '/api/hrm/letters/requests', { body }),
  types: async (signal?: AbortSignal): Promise<LetterTypeRow[]> => (await requestJson<{ items: LetterTypeRow[] }>('GET', '/api/hrm/letter-types', { signal })).items,
  addType: (body: LetterTypeWrite) => requestJson<{ items: LetterTypeRow[] }>('POST', '/api/hrm/letter-types', { body }),
  changeType: (code: string, body: LetterTypeWrite) => requestJson<{ items: LetterTypeRow[] }>('PUT', `/api/hrm/letter-types/${encodeURIComponent(code)}`, { body }),
  /** The PDF preview of a draft, or the letter as it stands. */
  preview: async (id: string): Promise<Blob> => {
    const response = await send('GET', `/api/hrm/letters/${id}/preview`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
  /** The stored PDF of an issued letter: the current file attached to the letter. */
  file: async (id: string): Promise<Blob> => {
    const files = await requestJson<{ id: string }[]>('GET', `/api/doc/attachments?ownerType=${LETTER_OWNER}&ownerId=${encodeURIComponent(id)}`);
    const head = Array.isArray(files) ? files[0] : undefined;
    if (!head) return lettersApi.preview(id);
    const response = await send('GET', `/api/doc/attachments/${head.id}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
};
