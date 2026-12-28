// Client of the company asset register (slice S1.89 part b; FR-HRM-AST-01, FR-HRM-AST-06; server S1.72d and S1.71c). The serial number and the recovery value are absent for a reader without the right to
// them, and every answer that holds them is written to the access log; the value travels as the digits typed, never through a floating-point number.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import { sendText } from './client';

const ROOT = '/api/hrm/assets';
const enc = encodeURIComponent;
const DECIMALS: ReadonlySet<string> = new Set(['recoveryValue']);

async function call<T>(method: string, path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
  const text = await sendText(method, ROOT + path, body === undefined ? undefined : toJson(body as FormValues, DECIMALS), signal);
  return (text ? fromJson<T>(text, DECIMALS) : undefined) as T;
}

export type Names = Record<string, string>;
export const CONDITIONS = ['new', 'good', 'fair', 'poor'] as const;
export const STATUSES = ['in_stock', 'issued', 'lost', 'retired'] as const;
export const WAITING = ['unconfirmed', 'return_asked', 'overdue'] as const;

export interface AssetType { id: string; companyId: string; code: string; name: Names; kind: string; requiresAck: boolean; status: string }
export interface AssetRow {
  id: string; companyId: string; assetTypeId: string; typeCode: string | null; tag: string; description: string | null; condition: string; status: string; acquiredOn: string | null;
  serial: string | null; recoveryValue: string | null;
}
export interface Holder { assetId: string; employmentId: string; employeeNo: string | null; issuedOn: string; expectedReturnOn: string | null; acknowledgedAt: string | null; returnRequestedAt: string | null }
/** What one kind of employee gets of an item that is used up, and how often; `retired` was taken back. */
export interface Entitlement { id: string; assetTypeId: string; employeeType: string; quantity: number; cycleMonths: number; status: 'active' | 'retired'; rowVersion: number }
/** An item an employee holds or gave back (S1.99); never a serial number or a value. */
export interface HeldAsset {
  id: string; assetId: string; tag: string | null; typeCode: string | null; typeName: Names | null; issuedOn: string; expectedReturnOn: string | null; returnedOn: string | null; status: string; acknowledgedAt: string | null;
  returnRequestedAt: string | null;
}
export interface AssetPage { total: number; assets: AssetRow[]; holders: Holder[] }
export interface IssueRow {
  id: string; employmentId: string; employeeNo: string | null; issuedOn: string; expectedReturnOn: string | null; conditionOut: string; acknowledgedAt: string | null; status: string;
  returnRequestedAt: string | null; returnRequestNote: string | null; returnedOn: string | null; conditionIn: string | null; returnNote: string | null;
}
export interface AssetDetail { asset: AssetRow; history: IssueRow[] }
export interface AssetBody { companyId?: string; assetTypeId?: string; tag?: string; description?: string; serial?: string; condition?: string; recoveryValue?: string; acquiredOn?: string }
export interface MyAsset {
  id: string; tag: string | null; typeCode: string | null; typeName: Names | null; issuedOn: string; expectedReturnOn: string | null; returnedOn: string | null; status: string; acknowledgedAt: string | null;
  returnRequestedAt: string | null;
}
export interface AssetQuery { companyId: string; status?: string; typeId?: string; search?: string; waiting?: string; limit: number; offset: number }

export const assetsApi = {
  list: (q: AssetQuery, signal?: AbortSignal) =>
    call<AssetPage>('GET', `?${Object.entries(q).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`).join('&')}`, undefined, signal),
  one: (id: string, signal?: AbortSignal) => call<AssetDetail>('GET', `/${enc(id)}`, undefined, signal),
  create: (body: AssetBody) => call<{ id: string }>('POST', '', body),
  update: (id: string, body: AssetBody) => call<unknown>('PUT', `/${enc(id)}`, body),
  retire: (id: string) => call<unknown>('POST', `/${enc(id)}/retire`, {}),
  issue: (id: string, body: { employmentId: string; expectedReturnOn?: string; condition: string }) => call<{ needsAck: boolean }>('POST', `/${enc(id)}/issue`, body),
  takeBack: (issueId: string, body: { condition: string; note?: string }) => call<unknown>('POST', `/issues/${enc(issueId)}/return`, body),
  lost: (issueId: string) => call<unknown>('POST', `/issues/${enc(issueId)}/lost`, {}),
  types: (companyId: string, signal?: AbortSignal) => call<AssetType[]>('GET', `/types?companyId=${enc(companyId)}`, undefined, signal),
  createType: (body: { companyId: string; code: string; name: Names; kind: 'asset' | 'consumable'; requiresAck: boolean }) => call<unknown>('POST', '/types', body),
  retireType: (id: string) => call<unknown>('POST', `/types/${enc(id)}/retire`, {}),
  entitlements: (companyId: string, signal?: AbortSignal) => call<Entitlement[]>('GET', `/entitlements?companyId=${enc(companyId)}`, undefined, signal),
  setEntitlement: (body: { companyId: string; assetTypeId: string; employeeType: string; quantity: number; cycleMonths: number; ended?: boolean; rowVersion: number }) => call<unknown>('PUT', '/entitlements', body),
  heldBy: (employmentId: string, signal?: AbortSignal) => call<HeldAsset[]>('GET', `/employments/${enc(employmentId)}`, undefined, signal),
  mine: (signal?: AbortSignal) => call<MyAsset[]>('GET', '/my', undefined, signal),
  confirm: (issueId: string) => call<unknown>('POST', `/my/${enc(issueId)}/acknowledge`, {}),
  askReturn: (issueId: string, note: string) => call<unknown>('POST', `/my/${enc(issueId)}/return-request`, note ? { note } : {}),
};
