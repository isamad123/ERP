// Announcements, polls, surveys and policy publications (slice S1.71a Build item 2; FR-HRM-MOB-140, NTF-13, DOC-06, ERL-06, -07, OFF-01). No business rule: the server holds who an item is for,
// whether it needs acknowledgement and whether a vote or an answer is taken. Announcements are kept on the phone for reading without a connection, with a read mark that lives only on the
// phone. **A survey or poll answer is never kept on the phone**: it exists in the screen until it is sent, nothing of it is queued, drafted or logged (finding 2, R-1552).
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import { plainLines } from './jobs.ts';
import { list, obj, str, names, yes } from './read.ts';

const ENGAGEMENT = '/api/hrm/engagement/my';

export interface Announcement {
  id: string;
  title: string;
  /** The body as plain lines (the server's text is sanitised rich text; the phone draws text only). */
  lines: string[];
  critical: boolean;
  requiresAck: boolean;
  publishedAt: string;
  acknowledgedAt: string | null;
}

const announcementOf = (a: Record<string, unknown>): Announcement => ({
  id: str(a.id) ?? '', title: str(a.title) ?? '', lines: Array.isArray(a.lines) ? a.lines.filter((x): x is string => typeof x === 'string') : plainLines(str(a.body) ?? ''),
  critical: yes(a.critical), requiresAck: yes(a.requiresAck), publishedAt: str(a.publishedAt) ?? '', acknowledgedAt: str(a.acknowledgedAt),
});

export async function fetchAnnouncements(api: ApiClient): Promise<Announcement[]> {
  return list((await api.json('GET', `${ENGAGEMENT}/announcements`)).body).map(announcementOf);
}

export async function acknowledgeAnnouncement(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `${ENGAGEMENT}/announcements/${encodeURIComponent(id)}/acknowledge`, {});
}

export class AnnouncementCache {
  static readonly key = 'hrm.news';
  static readonly readKey = 'hrm.news.read';

  constructor(private readonly kv: KeyValueStore) {}

  async save(rows: Announcement[]): Promise<void> {
    await this.kv.set(AnnouncementCache.key, JSON.stringify(rows));
  }

  async load(): Promise<Announcement[] | null> {
    try {
      const raw = JSON.parse((await this.kv.get(AnnouncementCache.key)) ?? 'null') as unknown;
      return Array.isArray(raw) ? list(raw).map(announcementOf) : null;
    } catch {
      return null;
    }
  }

  async readIds(): Promise<Set<string>> {
    try {
      const raw = JSON.parse((await this.kv.get(AnnouncementCache.readKey)) ?? '[]') as unknown;
      return new Set(Array.isArray(raw) ? raw.filter((x): x is string => typeof x === 'string') : []);
    } catch {
      return new Set();
    }
  }

  async markRead(id: string): Promise<void> {
    const ids = await this.readIds();
    if (!ids.has(id)) await this.kv.set(AnnouncementCache.readKey, JSON.stringify([id, ...ids].slice(0, 500)));
  }
}

export interface Choice {
  code: string;
  text: string;
}

export interface Poll {
  id: string;
  question: string;
  multiple: boolean;
  anonymous: boolean;
  closesOn: string;
  options: Choice[];
  voted: boolean;
}

const choicesOf = (v: unknown): Choice[] => list(v).map((o) => ({ code: str(o.code) ?? '', text: str(o.text) ?? '' }));

export async function fetchMyPolls(api: ApiClient): Promise<Poll[]> {
  return list((await api.json('GET', `${ENGAGEMENT}/polls`)).body).map((r) => {
    const p = obj(r.poll);
    return { id: str(p.id) ?? '', question: str(p.question) ?? '', multiple: yes(p.multiple), anonymous: yes(p.anonymous), closesOn: str(p.closesOn) ?? '', options: choicesOf(p.options), voted: yes(r.voted) };
  });
}

export async function vote(api: ApiClient, id: string, choices: string[]): Promise<void> {
  await api.json('POST', `${ENGAGEMENT}/polls/${encodeURIComponent(id)}/vote`, { choices });
}

export interface Question {
  code: string;
  text: string;
  /** `rating` (1 to 5), `choice` or `text` (optional). */
  type: string;
  options: Choice[];
}

export interface Survey {
  id: string;
  title: string;
  closesOn: string;
  status: string;
  questions: Question[];
  completed: boolean;
}

export async function fetchMySurveys(api: ApiClient): Promise<Survey[]> {
  return list((await api.json('GET', `${ENGAGEMENT}/surveys`)).body).map((r) => {
    const s = obj(r.survey);
    return {
      id: str(s.id) ?? '', title: str(s.title) ?? '', closesOn: str(s.closesOn) ?? '', status: str(s.status) ?? '', completed: yes(r.completed),
      questions: list(s.questions).map((q) => ({ code: str(q.code) ?? '', text: str(q.text) ?? '', type: str(q.type) ?? '', options: choicesOf(q.options) })),
    };
  });
}

export async function respondSurvey(api: ApiClient, id: string, answers: Record<string, string | number>): Promise<void> {
  await api.json('POST', `${ENGAGEMENT}/surveys/${encodeURIComponent(id)}/respond`, { answers });
}

export interface Publication {
  id: string;
  title: Record<string, string>;
  version: number;
  requiresAck: boolean;
  acknowledged: boolean;
  fileId: string | null;
}

export async function fetchMyPublications(api: ApiClient): Promise<Publication[]> {
  const body = obj((await api.json('GET', '/api/hrm/policy-publications/mine')).body);
  return list(body.items).map((p) => ({
    id: str(p.id) ?? '', title: names(p.title), version: typeof p.version === 'number' ? p.version : 1, requiresAck: yes(p.requiresAck), acknowledged: yes(p.acknowledged), fileId: str(p.fileId),
  }));
}

export async function acknowledgePublication(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `/api/hrm/policy-publications/${encodeURIComponent(id)}/acknowledge`, {});
}
