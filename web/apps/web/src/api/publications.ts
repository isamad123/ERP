// Hand-written client of policy publications (slice S1.24c; FR-HRM-DOC-06). HR's list, drafts (a multipart form with the PDF), publishing, new versions, withdrawing and the report; the
// employee's own page and "I have read and accept". The PDF is the file attached to the publication under the owner type `hrm.policy_publications`, fetched through the signed-in client.
import { allNumbered } from './every-page';
import { problemOf, requestJson, send } from './client';

export const PUBLICATION_OWNER = 'hrm.policy_publications';

export type PublicationStatus = 'draft' | 'published' | 'withdrawn' | 'superseded';
export interface AudienceCondition { attribute: string; operator: string; values: unknown[]; field?: string; subUnits?: boolean }
export interface PublicationEntry {
  id: string; companyId: string; policyCode: string | null; version: number; title: Record<string, string>; status: PublicationStatus; requiresAck: boolean; audienceRule: { conditions: AudienceCondition[] };
  publishedAt: string | null; withdrawnAt: string | null; withdrawReason: string | null; supersedesId: string | null; fileId: string; audience: number; acknowledged: number; rowVersion: number;
}
export interface PublicationPage { items: PublicationEntry[]; total: number }
export interface MyPublication { id: string; policyCode: string | null; version: number; title: Record<string, string>; publishedAt: string | null; requiresAck: boolean; acknowledged: boolean; acknowledgedAt: string | null; fileId: string }
export interface PublicationPerson { employmentId: string; employeeNo: string; name: string | null; unitId: string | null; unit: Record<string, string>; acknowledgedAt: string | null }
export interface PublicationReport { publication: PublicationEntry; audience: number; acknowledged: number; pending: number; percent: number; notYet: PublicationPerson[]; done: PublicationPerson[] }
export interface PublicationForm {
  companyId?: string; policyCode?: string; titleEn: string; titleUr: string; audienceRule: { conditions: AudienceCondition[] }; requiresAck: boolean; file?: File | null; rowVersion?: number;
}

const formOf = (v: PublicationForm): FormData => {
  const form = new FormData();
  if (v.companyId) form.set('companyId', v.companyId);
  if (v.policyCode) form.set('policyCode', v.policyCode);
  form.set('titleEn', v.titleEn);
  form.set('titleUr', v.titleUr);
  form.set('audienceRule', JSON.stringify(v.audienceRule));
  form.set('requiresAck', v.requiresAck ? 'true' : 'false');
  if (v.rowVersion !== undefined) form.set('rowVersion', String(v.rowVersion));
  if (v.file) form.set('file', v.file, v.file.name);
  return form;
};

const sendForm = async <T>(method: 'POST' | 'PUT', url: string, form: FormData): Promise<T> => {
  const response = await send(method, url, { form });
  if (!response.ok) throw await problemOf(response);
  return (await response.json()) as T;
};

export const publicationsApi = {
  list: (status: string, signal?: AbortSignal) => allNumbered<PublicationEntry, PublicationPage>((ask) => requestJson('GET', `/api/hrm/policy-publications?page=${ask.page}&pageSize=${ask.pageSize}${status !== 'all' ? `&status=${encodeURIComponent(status)}` : ''}`, { signal })),
  mine: async (signal?: AbortSignal): Promise<MyPublication[]> => (await requestJson<{ items: MyPublication[] }>('GET', '/api/hrm/policy-publications/mine', { signal })).items,
  report: (id: string, signal?: AbortSignal) => requestJson<PublicationReport>('GET', `/api/hrm/policy-publications/${id}/report`, { signal }),
  create: (v: PublicationForm) => sendForm<PublicationEntry>('POST', '/api/hrm/policy-publications', formOf(v)),
  update: (id: string, v: PublicationForm) => sendForm<PublicationEntry>('PUT', `/api/hrm/policy-publications/${id}`, formOf(v)),
  newVersion: (id: string) => requestJson<PublicationEntry>('POST', `/api/hrm/policy-publications/${id}/new-version`, { body: {} }),
  publish: (id: string, rowVersion: number) => requestJson<PublicationEntry>('POST', `/api/hrm/policy-publications/${id}/publish`, { body: { rowVersion } }),
  withdraw: (id: string, body: { reason: string; rowVersion: number }) => requestJson<PublicationEntry>('POST', `/api/hrm/policy-publications/${id}/withdraw`, { body }),
  acknowledge: (id: string) => requestJson<MyPublication>('POST', `/api/hrm/policy-publications/${id}/acknowledge`, { body: {} }),
  /** The current PDF of a publication, through the signed-in client (no token in an address). */
  file: async (id: string): Promise<Blob> => {
    const files = await requestJson<{ id: string }[]>('GET', `/api/doc/attachments?ownerType=${PUBLICATION_OWNER}&ownerId=${encodeURIComponent(id)}`);
    const head = Array.isArray(files) ? files[0] : undefined;
    if (!head) throw new Error('no file');
    const response = await send('GET', `/api/doc/attachments/${head.id}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
};
