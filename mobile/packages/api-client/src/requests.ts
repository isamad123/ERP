// The requests functions of the app's client layer (slice S1.71a Build item 1; FR-HRM-MOB-100 to -102, SSP-12, ERL-05, -08, OFF-01, OFF-03). It holds NO business rule (MOB-02): it reads the
// person's own HR requests (S1.26a) and helpdesk tickets (S1.72c) and builds the requests the server takes. A new request or ticket is a mobile command (`hrm.service.request`,
// `hrm.helpdesk.ticket`), so it may be queued without a connection and is made once; everything else (a message on a ticket, cancelling, rating) needs the server. A letter request
// is never queued (R-1661). Ticket messages are never kept on the phone.
import type { ApiClient } from './client.ts';
import type { EnqueueRequest } from './outbox.ts';
import type { KeyValueStore } from './types.ts';
import { list, num, obj, str, names, yes } from './read.ts';

export const SERVICE_COMMAND = 'hrm.service.request';
export const TICKET_COMMAND = 'hrm.helpdesk.ticket';
/** Text the server keeps (the server answers with its own refusal past it; the screen counts it). */
export const REQUEST_NOTE_MAX = 1000;
export const TICKET_SUBJECT_MAX = 200;
export const TICKET_TEXT_MAX = 4000;

export interface ServiceKind {
  code: string;
  label: Record<string, string>;
  /** A letter request is made at once by the server and needs a connection. */
  isLetter: boolean;
}

export interface ServiceRow {
  id: string;
  requestNo: string;
  kind: string;
  status: string;
  note: string | null;
  reason: string | null;
  createdAt: string;
  canCancel: boolean;
}

export interface Category {
  id: string;
  name: Record<string, string>;
}

export interface Ticket {
  id: string;
  ticketNo: string;
  subject: string;
  status: string;
  openedAt: string;
}

export interface TicketThread {
  ticket: Ticket;
  messages: { id: string; kind: string; body: string; at: string }[];
  rated: number | null;
}

export async function fetchServiceKinds(api: ApiClient): Promise<ServiceKind[]> {
  const body = obj((await api.json('GET', '/api/hrm/me/service-kinds')).body);
  return list(body.items).map((k) => ({ code: str(k.code) ?? '', label: names(k.label), isLetter: yes(k.isLetter) }));
}

export async function fetchServiceRequests(api: ApiClient): Promise<ServiceRow[]> {
  const body = obj((await api.json('GET', '/api/hrm/me/service-requests')).body);
  return list(body.items).map((r) => ({
    id: str(r.id) ?? '', requestNo: str(r.requestNo) ?? '', kind: str(r.kind) ?? '', status: str(r.status) ?? '', note: str(r.note), reason: str(r.reason), createdAt: str(r.createdAt) ?? '', canCancel: yes(r.canCancel),
  }));
}

export async function cancelServiceRequest(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `/api/hrm/me/service-requests/${encodeURIComponent(id)}/cancel`, {});
}

/** A letter request is sent at once (the server makes the letter); any other kind goes through the outbox. */
export async function requestLetterKind(api: ApiClient, kind: string, note: string | null, language: string): Promise<void> {
  await api.json('POST', '/api/hrm/me/service-requests', { kind, note, language });
}

export function serviceCommand(kind: string, note: string | null, language: string): EnqueueRequest {
  return { command: SERVICE_COMMAND, path: '/api/hrm/me/service-requests', body: { kind, note, language }, redactOnSettle: ['note'] };
}

export async function fetchCategories(api: ApiClient): Promise<Category[]> {
  return list((await api.json('GET', '/api/hrm/helpdesk/categories')).body).map((c) => ({ id: str(c.id) ?? '', name: names(c.name) }));
}

const ticketOf = (t: Record<string, unknown>): Ticket => ({ id: str(t.id) ?? '', ticketNo: str(t.ticketNo) ?? '', subject: str(t.subject) ?? '', status: str(t.status) ?? '', openedAt: str(t.openedAt) ?? '' });

export async function fetchMyTickets(api: ApiClient): Promise<Ticket[]> {
  return list((await api.json('GET', '/api/hrm/helpdesk/my-tickets')).body).map(ticketOf);
}

export async function fetchTicket(api: ApiClient, id: string): Promise<TicketThread> {
  const body = obj((await api.json('GET', `/api/hrm/helpdesk/tickets/${encodeURIComponent(id)}`)).body);
  return {
    ticket: ticketOf(obj(body.ticket)),
    messages: list(body.messages).map((m) => ({ id: str(m.id) ?? '', kind: str(m.kind) ?? '', body: str(m.body) ?? '', at: str(m.capturedAt) ?? '' })),
    rated: num(obj(body.rating).score),
  };
}

export async function replyTicket(api: ApiClient, id: string, text: string): Promise<void> {
  await api.json('POST', `/api/hrm/helpdesk/tickets/${encodeURIComponent(id)}/messages`, { body: text });
}

export async function rateTicket(api: ApiClient, id: string, score: number, comment: string | null): Promise<void> {
  await api.json('POST', `/api/hrm/helpdesk/tickets/${encodeURIComponent(id)}/rating`, { score, comment });
}

export function ticketCommand(categoryId: string, subject: string, text: string): EnqueueRequest {
  return { command: TICKET_COMMAND, path: '/api/hrm/helpdesk/tickets', body: { categoryId, subject, body: text, channel: 'mobile' }, redactOnSettle: ['subject', 'body'] };
}

/** The request kinds and helpdesk categories kept on the phone so a request can be written without a connection (names of kinds and categories only). */
export interface RequestCatalogue {
  kinds: ServiceKind[];
  categories: Category[];
}

export class RequestCatalogueCache {
  static readonly key = 'hrm.requests.catalogue';

  constructor(private readonly kv: KeyValueStore) {}

  async save(value: RequestCatalogue): Promise<void> {
    await this.kv.set(RequestCatalogueCache.key, JSON.stringify(value));
  }

  async read(): Promise<RequestCatalogue | null> {
    try {
      const p = obj(JSON.parse((await this.kv.get(RequestCatalogueCache.key)) ?? 'null'));
      if (!Array.isArray(p.kinds)) return null;
      return {
        kinds: list(p.kinds).map((k) => ({ code: str(k.code) ?? '', label: names(k.label), isLetter: yes(k.isLetter) })),
        categories: list(p.categories).map((c) => ({ id: str(c.id) ?? '', name: names(c.name) })),
      };
    } catch {
      return null;
    }
  }
}
