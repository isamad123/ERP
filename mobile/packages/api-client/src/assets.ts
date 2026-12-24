// The person's own assets on the phone (slice S1.71c, finding 9; FR-HRM-AST-06; server S1.72d): what the company gave them, confirming receipt and asking to give an asset back. HR takes the
// asset back; the phone only says that the person wishes it. The serial number and the value are never in the answer.
import type { ApiClient } from './client.ts';
import { list, names, str } from './read.ts';

const ROOT = '/api/hrm/assets/my';
export const RETURN_NOTE_MAX = 500;

export interface MyAsset {
  id: string;
  tag: string;
  type: Record<string, string>;
  issuedOn: string | null;
  expectedReturnOn: string | null;
  returnedOn: string | null;
  /** `issued`, `returned` or `lost`. */
  status: string;
  acknowledgedAt: string | null;
  returnRequestedAt: string | null;
}

export async function fetchMyAssets(api: ApiClient): Promise<MyAsset[]> {
  return list((await api.json('GET', ROOT)).body).map((a) => ({
    id: str(a.id) ?? '', tag: str(a.tag) ?? '', type: Object.keys(names(a.typeName)).length > 0 ? names(a.typeName) : { en: str(a.typeCode) ?? '' }, issuedOn: str(a.issuedOn),
    expectedReturnOn: str(a.expectedReturnOn), returnedOn: str(a.returnedOn), status: str(a.status) ?? '', acknowledgedAt: str(a.acknowledgedAt), returnRequestedAt: str(a.returnRequestedAt),
  }));
}

export async function acknowledgeAsset(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `${ROOT}/${encodeURIComponent(id)}/acknowledge`, {});
}

export async function requestAssetReturn(api: ApiClient, id: string, note: string): Promise<void> {
  await api.json('POST', `${ROOT}/${encodeURIComponent(id)}/return-request`, { note: note.trim() || null });
}
