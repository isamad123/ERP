// Hand-written client of the final settlement (slice S1.43; FR-HRM-PAY-26, -27, FR-XM-29, FR-HRM-ONB-17): the settlement list and page, opening from an accepted separation,
// calculation, HR's lines and unreturned assets, the resolution of each open item, sending for approval, cancelling, the statement and letter, and the employee's own settlement with
// its acknowledgement. Amounts are salary-class and absent from an answer the person may not read (GHR-06); amounts sent are exact decimal strings.
import { allNumbered } from './every-page';
import { problemOf, requestJson, send } from './client';

const enc = encodeURIComponent;

export interface SettlementRow {
  id: string; companyId: string; employmentId: string; employeeNo: string; employeeName: string; status: string; clearanceStatus: string; lastWorkingDay: string | null;
  separationKind: string | null; payRunId: string | null; currencyCode: string; netAmount: number | null; amountsShown: boolean; rowVersion: number;
}

export interface SettlementLine {
  id: string; kind: string; source: string | null; status: string | null; reasonKey: string | null; componentId: string | null; componentCode: string | null; amount: number | null;
  note: string | null; itemId: string | null; steps: string[] | null; inRun: boolean;
}

export interface SettlementItem {
  id: string; source: string; key: string; titleKey: string | null; title: Record<string, string> | null; detail: string | null; manual: boolean; amount: number | null;
  resolution: string | null; reason: string | null; reassignedTo: string | null; status: string; lineId: string | null; workflowInstanceId: string | null; resolvedAt: string | null;
}

export interface SettlementResultLine { componentId: string; code: string | null; name: Record<string, string> | null; kind: string | null; amount: number; periodStart: string | null; settlementLineId: string | null }

export interface SettlementDetail {
  id: string; companyId: string; employmentId: string; employeeNo: string; employeeName: string; separationId: string; separationKind: string | null; lastWorkingDay: string | null;
  status: string; clearanceStatus: string; currencyCode: string; amountsShown: boolean; netAmount: number | null; mine: boolean;
  payRun: { id: string; runNo: string; status: string; periodStart: string | null; periodEnd: string | null } | null;
  result: { id: string; gross: number; deductions: number; net: number; lines: SettlementResultLine[] } | null;
  lines: SettlementLine[]; items: SettlementItem[]; problems: string[]; /** Provident fund schemes that still hold money of the leaver (G6). */ fundsNotPaidOut?: string[];
  documents: { statementLetterId: string | null; finalLetterId: string | null; statementDocumentId: string | null; acknowledgedAt: string | null };
  workflowInstanceId: string | null; calculatedAt: string | null; submittedAt: string | null; approvedAt: string | null; paidAt: string | null; cancelledAt: string | null;
  cancelReason: string | null; rowVersion: number;
  /** G24: up to this day the attendance and leave of this person are closed for the settlement's run; the reader may cancel both together. */
  attendanceClosedThrough?: string | null; canOpenAttendance?: boolean;
}

export interface MySettlement {
  id: string; employmentId: string; employeeNo: string; status: string; lastWorkingDay: string | null; currencyCode: string; netAmount: number | null; approvedAt: string | null;
  paidAt: string | null; acknowledgedAt: string | null; canAcknowledge: boolean; rowVersion: number;
  documents: { letterId: string; letterNo: string; letterType: string; status: string; acknowledgedAt: string | null }[];
}

export interface AcceptedSeparation { id: string; employeeNo: string; employeeName: string | null; kind: string; status: string; lastWorkingDay: string | null }

export const settlementApi = {
  list: (query: { status?: string; search?: string; page?: number }, signal?: AbortSignal) =>
    requestJson<{ total: number; items: SettlementRow[] }>('GET', `/api/hrm/settlements?${new URLSearchParams({
      ...(query.status ? { status: query.status } : {}), ...(query.search ? { search: query.search } : {}), page: String(query.page ?? 1), pageSize: '50',
    }).toString()}`, { signal }),
  get: (id: string, signal?: AbortSignal) => requestJson<SettlementDetail>('GET', `/api/hrm/settlements/${enc(id)}`, { signal }),
  open: (separationId: string) => requestJson<{ id: string; status: string; payRunId: string }>('POST', '/api/hrm/settlements', { body: { separationId } }),
  calculate: (id: string, rowVersion: number) => requestJson<SettlementDetail>('POST', `/api/hrm/settlements/${enc(id)}/calculate`, { body: { rowVersion } }),
  addLine: (id: string, body: { kind: string; componentId?: string | null; amount: string; note: string }) =>
    requestJson<SettlementDetail>('POST', `/api/hrm/settlements/${enc(id)}/lines`, { body }),
  removeLine: (id: string, lineId: string) => requestJson<{ status: string }>('POST', `/api/hrm/settlements/${enc(id)}/lines/${enc(lineId)}/remove`, { body: {} }),
  addAsset: (id: string, title: string, amount: string | null) => requestJson<{ id: string }>('POST', `/api/hrm/settlements/${enc(id)}/assets`, { body: { title, amount } }),
  resolve: (id: string, itemId: string, body: { resolution: string; reason?: string; toUserId?: string | null }) =>
    requestJson<{ status: string; resolution: string; instanceId: string | null }>('POST', `/api/hrm/settlements/${enc(id)}/items/${enc(itemId)}/resolve`, { body }),
  submit: (id: string, rowVersion: number) => requestJson<{ status: string; instanceId: string }>('POST', `/api/hrm/settlements/${enc(id)}/submit`, { body: { rowVersion } }),
  /** `openAttendance`: the run is cancelled with it and the closed days open again; a checker's step (R-3860). */
  cancel: (id: string, reason: string, openAttendance = false) => requestJson<{ status: string }>('POST', `/api/hrm/settlements/${enc(id)}/cancel`, { body: openAttendance ? { reason, openAttendance } : { reason } }),
  documents: (id: string) => requestJson<{ statementLetterId: string; finalLetterId: string }>('POST', `/api/hrm/settlements/${enc(id)}/documents`, { body: {} }),
  mine: (signal?: AbortSignal) => requestJson<{ items: MySettlement[] }>('GET', '/api/hrm/me/settlement', { signal }),
  acknowledge: (id: string, rowVersion: number) => requestJson<{ acknowledgedAt: string }>('POST', `/api/hrm/me/settlement/${enc(id)}/acknowledge`, { body: { rowVersion } }),
  /** The statement or the letter of one's own settlement as it was issued. */
  ownDocument: async (id: string, letterId: string): Promise<Blob> => {
    const response = await send('GET', `/api/hrm/me/settlement/${enc(id)}/documents/${enc(letterId)}`);
    if (!response.ok) throw await problemOf(response);
    return response.blob();
  },
  separations: (signal?: AbortSignal) =>
    allNumbered<AcceptedSeparation, { total: number; items: AcceptedSeparation[] }>((ask) => requestJson('GET', `/api/hrm/separations?status=accepted&page=${ask.page}&pageSize=${ask.pageSize}`, { signal })),
};
