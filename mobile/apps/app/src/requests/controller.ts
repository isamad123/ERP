// The requests controller of the app (slice S1.71a Build item 1; FR-HRM-MOB-100 to -102, OFF-01, OFF-03). It reads the person's HR requests and helpdesk tickets, keeps the names of request
// kinds and categories so a request can be written without a connection, and queues a new request or ticket in the outbox (made once on the server). It decides nothing the server decides.
import {
  OfflineError, RequestCatalogueCache, SERVICE_COMMAND, TICKET_COMMAND, cancelServiceRequest, fetchCategories, fetchMyTickets, fetchServiceKinds, fetchServiceRequests, fetchTicket, rateTicket,
  replyTicket, requestLetterKind, serviceCommand, ticketCommand,
} from '@erp/mobile-api-client';
import type { ApiClient, KeyValueStore, Outbox, OutboxItem, RequestCatalogue, ServiceRow, Ticket, TicketThread } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export interface RequestsDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  outbox(): Outbox | null;
  changed(): Promise<void>;
}

/** What happened to a new request: the server took it, it waits on the phone, or the server refused it. */
export type Sent = { kind: 'sent' } | { kind: 'waiting' } | { kind: 'refused'; code: string } | { kind: 'offline' } | { kind: 'busy' };

export class RequestsController extends Guarded {
  private sending = false;

  constructor(private readonly d: RequestsDeps) {
    super(d.api);
  }

  /** The kinds and categories, from the server and kept for offline use, else the kept copy. */
  async catalogue(withHelpdesk: boolean): Promise<Loaded<RequestCatalogue>> {
    const store = this.d.store();
    const cache = store ? new RequestCatalogueCache(store) : null;
    const loaded = await this.read(async (api) => ({ kinds: await fetchServiceKinds(api), categories: withHelpdesk ? await fetchCategories(api).catch(() => []) : [] }));
    if (loaded.kind === 'server') {
      await cache?.save(loaded.value);
      return loaded;
    }
    const kept = loaded.kind === 'offline' ? await cache?.read() : null;
    return kept ? { kind: 'server', value: kept } : loaded;
  }

  requests(): Promise<Loaded<ServiceRow[]>> {
    return this.read(fetchServiceRequests);
  }

  tickets(): Promise<Loaded<Ticket[]>> {
    return this.read(fetchMyTickets);
  }

  thread(id: string): Promise<Loaded<TicketThread>> {
    return this.read((api) => fetchTicket(api, id));
  }

  /** Requests and tickets written on this phone that the server has not answered yet, or refused. */
  async waiting(): Promise<OutboxItem[]> {
    return ((await this.d.outbox()?.list()) ?? []).filter((i) => (i.command === SERVICE_COMMAND || i.command === TICKET_COMMAND) && i.state !== 'accepted');
  }

  async discard(key: string): Promise<void> {
    await this.d.outbox()?.discard(key);
    await this.d.changed();
  }

  async sendRequest(kind: string, isLetter: boolean, note: string, language: string): Promise<Sent> {
    const text = note.trim() || null;
    if (!isLetter) return this.queue(serviceCommand(kind, text, language));
    const done = await this.act((api) => requestLetterKind(api, kind, text, language));
    return done.kind === 'done' ? { kind: 'sent' } : done;
  }

  sendTicket(categoryId: string, subject: string, text: string): Promise<Sent> {
    return this.queue(ticketCommand(categoryId, subject.trim(), text.trim()));
  }

  private async queue(request: Parameters<Outbox['enqueue']>[0]): Promise<Sent> {
    if (this.sending) return { kind: 'busy' };
    const outbox = this.d.outbox();
    if (!outbox) return { kind: 'offline' };
    this.sending = true;
    try {
      const item = await outbox.enqueue(request);
      try {
        await outbox.flush(true);
      } catch (error) {
        if (!(error instanceof OfflineError)) throw error;
      }
      await this.d.changed();
      const after = (await outbox.list()).find((i) => i.key === item.key);
      if (after?.state === 'rejected') {
        await outbox.discard(item.key); // shown to the person now; they correct the form and send again
        await this.d.changed();
        return { kind: 'refused', code: after.reason ?? 'errors.client.unknown' };
      }
      return after?.state === 'accepted' ? { kind: 'sent' } : { kind: 'waiting' };
    } finally {
      this.sending = false;
    }
  }

  cancel(id: string): Promise<Acted<void>> {
    return this.act((api) => cancelServiceRequest(api, id));
  }

  reply(id: string, text: string): Promise<Acted<void>> {
    return this.act((api) => replyTicket(api, id, text.trim()));
  }

  rate(id: string, score: number): Promise<Acted<void>> {
    return this.act((api) => rateTicket(api, id, score, null));
  }
}
