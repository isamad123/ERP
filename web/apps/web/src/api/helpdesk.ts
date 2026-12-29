// Hand-written client of the HR helpdesk and its knowledge base (slice S1.72c; contract "HR helpdesk and knowledge base API" in docs/registers/contracts.md).
// The server decides who sees a ticket (the requester, the agents of its queue, helpdesk managers); an unreadable one answers 404. Nothing is kept in browser storage.
import { requestJson } from './client';

const BASE = '/api/hrm/helpdesk';
const query = (values: Record<string, string | number | undefined | null>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const TICKET_STATUSES = ['open', 'pending_requester', 'resolved', 'closed', 'merged'] as const;
export const PRIORITIES = ['low', 'normal', 'high', 'urgent'] as const;

export interface TicketRow {
  id: string; ticketNo: string; status: string; priority: string; subject: string; categoryId: string; channel: string; openedAt: string; responseDueAt: string; resolutionDueAt: string;
  firstResponseAt: string | null; resolvedAt: string | null; closedAt: string | null; mergedIntoId: string | null; rowVersion: number; queueId: string | null; assigneeUserId: string | null;
  responseMissed: boolean; resolutionMissed: boolean;
}
export interface TicketMessage { id: string; kind: string; authorUserId: string | null; capturedAt: string; body: string; cannedCode: string | null }
export interface TicketDetail { ticket: TicketRow; messages: TicketMessage[]; rating: { score: number; ratedAt: string } | null; links: string[]; kb: Array<{ code: string; title: string }>; internalNotes?: boolean }
export interface QueueRow { id: string; companyId: string; code: string; name: Record<string, string>; status: string; rowVersion: number; members: string[] }
export type CategoryChange = { name: Record<string, string>; queueId: string; responseHours: number; resolutionHours: number; hoursBasis: string };
export type ArticleIn = { companyId?: string; code?: string; language: string; title: string; body: string; keywords?: string };
export interface CategoryRow { id: string; companyId: string; code: string; name: Record<string, string>; queueId: string; responseHours: number; resolutionHours: number; hoursBasis: string; status: string; rowVersion: number }
export interface CannedRow { id: string; code: string; title: Record<string, string>; body: Record<string, string>; categoryId: string | null; status: string }
export interface ArticleRow { id: string; code: string; status: string; versionNo: number; titles: Record<string, string>; helpfulYes: number; helpfulNo: number }
export interface Article { id: string; code: string; status: string; versionNo: number; language: string; title: string; body: string; languages: string[]; helpfulYes: number; helpfulNo: number }
export interface Report {
  total: number; byStatus: Record<string, number>; byCategory: Record<string, number>; ageing: Record<string, number>;
  responseHitRate: string | null; resolutionHitRate: string | null; satisfaction: { count: number; average: string | null };
}

export const helpdeskApi = {
  categories: (companyId: string | undefined, signal?: AbortSignal) => requestJson<CategoryRow[]>('GET', `${BASE}/categories${query({ companyId })}`, { signal }),
  suggestions: (subject: string, signal?: AbortSignal) => requestJson<Array<{ code: string; title: string }>>('GET', `${BASE}/suggestions${query({ subject })}`, { signal }),
  create: (body: { categoryId: string; subject: string; body: string; priority?: string }) => requestJson<{ id: string; status: string }>('POST', `${BASE}/tickets`, { body }),
  mine: (signal?: AbortSignal) => requestJson<TicketRow[]>('GET', `${BASE}/my-tickets`, { signal }),
  ticket: (id: string, signal?: AbortSignal) => requestJson<TicketDetail>('GET', `${BASE}/tickets/${encodeURIComponent(id)}`, { signal }),
  reply: (id: string, body: { body: string; internal?: boolean; cannedCode?: string }) => requestJson<{ id: string }>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/messages`, { body }),
  rate: (id: string, body: { score: number; comment?: string }) => requestJson<unknown>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/rating`, { body }),
  queue: (status: string | undefined, signal?: AbortSignal) => requestJson<{ total: number; items: TicketRow[] }>('GET', `${BASE}/queue-tickets${query({ status })}`, { signal }),
  assign: (id: string) => requestJson<unknown>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/assign`, { body: {} }),
  setStatus: (id: string, status: string) => requestJson<unknown>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/status`, { body: { status } }),
  canned: (categoryId: string | undefined, signal?: AbortSignal) => requestJson<CannedRow[]>('GET', `${BASE}/canned${query({ categoryId })}`, { signal }),
  queues: (companyId: string | undefined, signal?: AbortSignal) => requestJson<QueueRow[]>('GET', `${BASE}/queues${query({ companyId })}`, { signal }),
  createQueue: (body: { companyId: string; code: string; name: Record<string, string> }) => requestJson<{ id: string }>('POST', `${BASE}/queues`, { body }),
  createCategory: (body: { companyId: string; code: string; name: Record<string, string>; queueId: string; responseHours: number; resolutionHours: number; hoursBasis: string }) =>
    requestJson<{ id: string }>('POST', `${BASE}/categories`, { body: { ...body, routing: [] } }),
  retireCategory: (id: string) => requestJson<unknown>('POST', `${BASE}/categories/${encodeURIComponent(id)}/retire`, { body: {} }),
  addMember: (queueId: string, userId: string) => requestJson<unknown>('POST', `${BASE}/queues/${encodeURIComponent(queueId)}/members/${encodeURIComponent(userId)}`, { body: {} }),
  removeMember: (queueId: string, userId: string) => requestJson<unknown>('DELETE', `${BASE}/queues/${encodeURIComponent(queueId)}/members/${encodeURIComponent(userId)}`),
  updateCategory: (id: string, body: CategoryChange) => requestJson<unknown>('PUT', `${BASE}/categories/${encodeURIComponent(id)}`, { body }),
  createCanned: (body: { companyId: string; code: string; title: Record<string, string>; body: Record<string, string>; categoryId: string | null }) => requestJson<unknown>('POST', `${BASE}/canned`, { body }),
  retireCanned: (id: string) => requestJson<unknown>('POST', `${BASE}/canned/${encodeURIComponent(id)}/retire`, { body: {} }),
  managedArticles: (companyId: string | undefined, signal?: AbortSignal) => requestJson<ArticleRow[]>('GET', `${BASE}/kb${query({ companyId, manage: 'true' })}`, { signal }),
  createArticle: (body: ArticleIn) => requestJson<unknown>('POST', `${BASE}/kb`, { body }),
  newVersion: (id: string, body: ArticleIn) => requestJson<unknown>('POST', `${BASE}/kb/${encodeURIComponent(id)}/versions`, { body }),
  publishArticle: (id: string) => requestJson<unknown>('POST', `${BASE}/kb/${encodeURIComponent(id)}/publish`, { body: {} }),
  retireArticle: (id: string) => requestJson<unknown>('POST', `${BASE}/kb/${encodeURIComponent(id)}/retire`, { body: {} }),
  merge: (id: string, intoId: string) => requestJson<unknown>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/merge`, { body: { intoId } }),
  link: (id: string, linkedId: string) => requestJson<unknown>('POST', `${BASE}/tickets/${encodeURIComponent(id)}/links`, { body: { linkedId } }),
  report: (companyId: string | undefined, signal?: AbortSignal) => requestJson<Report>('GET', `${BASE}/report${query({ companyId })}`, { signal }),
  articles: (companyId: string | undefined, search: string | undefined, signal?: AbortSignal) => requestJson<ArticleRow[]>('GET', `${BASE}/kb${query({ companyId, search })}`, { signal }),
  article: (code: string, language: string | undefined, signal?: AbortSignal, companyId?: string) => requestJson<Article>('GET', `${BASE}/kb/by-code/${encodeURIComponent(code)}${query({ language, companyId })}`, { signal }),
  vote: (code: string, helpful: boolean) => requestJson<unknown>('POST', `${BASE}/kb/by-code/${encodeURIComponent(code)}/vote`, { body: { helpful } }),
};
