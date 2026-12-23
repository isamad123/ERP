// The announcements controller of the app (slice S1.71a Build item 2; FR-HRM-MOB-140, NTF-13, DOC-06, OFF-01). Announcements are kept for reading without a connection, with a read mark on
// the phone only. A vote or a survey answer goes to the server once and nothing of it is kept, queued or logged on the phone (finding 2, R-1552).
import {
  AnnouncementCache, acknowledgeAnnouncement, acknowledgePublication, downloadFile, fetchAnnouncements, fetchMyPolls, fetchMyPublications, fetchMySurveys, fileKind, respondSurvey, vote,
} from '@erp/mobile-api-client';
import type { Announcement, ApiClient, FileKind, KeyValueStore, Poll, Publication, Survey } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export type Feed = { rows: Announcement[]; read: Set<string>; kept: boolean };

export class NewsController extends Guarded {
  constructor(private readonly d: { api(): ApiClient | null; store(): KeyValueStore | null }) {
    super(d.api);
  }

  private cache(): AnnouncementCache | null {
    const store = this.d.store();
    return store ? new AnnouncementCache(store) : null;
  }

  async announcements(): Promise<Loaded<Feed>> {
    const cache = this.cache();
    const loaded = await this.read(fetchAnnouncements);
    const read = (await cache?.readIds()) ?? new Set<string>();
    if (loaded.kind === 'server') {
      await cache?.save(loaded.value);
      return { kind: 'server', value: { rows: loaded.value, read, kept: false } };
    }
    const kept = loaded.kind === 'offline' ? await cache?.load() : null;
    return kept ? { kind: 'server', value: { rows: kept, read, kept: true } } : loaded;
  }

  async markRead(id: string): Promise<void> {
    await this.cache()?.markRead(id);
  }

  acknowledge(id: string): Promise<Acted<void>> {
    return this.act((api) => acknowledgeAnnouncement(api, id));
  }

  polls(): Promise<Loaded<Poll[]>> {
    return this.read(fetchMyPolls);
  }

  vote(id: string, choices: string[]): Promise<Acted<void>> {
    return this.act((api) => vote(api, id, choices));
  }

  surveys(): Promise<Loaded<Survey[]>> {
    return this.read(fetchMySurveys);
  }

  respond(id: string, answers: Record<string, string | number>): Promise<Acted<void>> {
    return this.act((api) => respondSurvey(api, id, answers));
  }

  publications(): Promise<Loaded<Publication[]>> {
    return this.read(fetchMyPublications);
  }

  accept(id: string): Promise<Acted<void>> {
    return this.act((api) => acknowledgePublication(api, id));
  }

  /** The policy's file, in memory only, for the in-app viewer. */
  open(fileId: string): Promise<Acted<{ bytes: Uint8Array; kind: FileKind }>> {
    return this.act(async (api) => {
      const file = await downloadFile(api, fileId);
      return { bytes: file.bytes, kind: fileKind(file.contentType, '') };
    });
  }
}
