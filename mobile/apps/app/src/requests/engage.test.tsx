// Controller and screen tests of slice S1.71a (requests, announcements, polls, surveys, policies, directory and search; FR-HRM-MOB-100, -101, -140, -141, NTF-13, MUX-05, -08, -11, OFF-01,
// OFF-03, MSEC-10). The server is a fake transport; the real server is exercised by the contract tests.
import { fireEvent, render, screen } from '@testing-library/react-native';
import { ApiClient, DirectoryCache, Outbox } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse, KeyValueStore, OutboxItem, OutboxStore } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { DirectoryController } from '../directory/controller';
import { DirectoryScreen } from '../directory/screens';
import { NewsController } from '../news/controller';
import { NewsScreen } from '../news/screens';
import { LookProvider } from '../shell/ui';
import { parseDeepLink } from '../shell/navigation';
import { SearchController, linkOf } from '../search/controller';
import { SearchScreen } from '../search/screens';
import { RequestsController } from './controller';
import { RequestsScreen } from './screens';

jest.mock('../files/secure', () => ({ holdSecureWindow: jest.fn(() => jest.fn()) }));

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });

function memory(): KeyValueStore & { data: Map<string, string> } {
  const data = new Map<string, string>();
  return { data, get: async (k: string) => data.get(k) ?? null, set: async (k: string, v: string) => { data.set(k, v); }, remove: async (k: string) => { data.delete(k); } };
}

function rig(answers: Record<string, (body: unknown, request: HttpRequest) => HttpResponse> = {}) {
  const sent: HttpRequest[] = [];
  const state = { offline: false };
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const body = request.body ? JSON.parse(typeof request.body === 'string' ? request.body : new TextDecoder().decode(request.body)) : null;
      const answer = answers[`${request.method} ${request.path.split('?')[0]}`];
      return answer ? answer(body, request) : json(404, { title: 'errors.http.404' });
    },
    clock: { now: () => new Date('2026-12-22T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const kv = memory();
  const items = new Map<string, OutboxItem>();
  const outboxStore: OutboxStore = { all: async () => [...items.values()], put: async (i) => { items.set(i.key, i); }, remove: async (k) => { items.delete(k); } };
  let n = 0;
  const api = new ApiClient(env);
  const outbox = new Outbox(api, outboxStore, env.clock, () => `key-000${++n}`);
  return { api, sent, state, store: kv, outbox, items };
}

const wrap = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const rendered = () => JSON.stringify(screen.toJSON());

const announcement = { id: 'a1', title: 'Office closed', body: '<p>Closed on Friday</p>', critical: true, requiresAck: true, publishedAt: '2026-12-20T08:00:00Z', acknowledgedAt: null };
const reads = {
  'GET /api/hrm/engagement/my/announcements': () => json(200, [announcement]),
  'GET /api/hrm/engagement/my/surveys': () => json(200, [{ survey: { id: 'v1', title: 'Pulse', status: 'open', closesOn: '2026-12-31', questions: [{ code: 'q1', text: 'How is work?', type: 'rating' }, { code: 'q2', text: 'Say more', type: 'text' }] }, completed: false }]),
  'GET /api/hrm/directory': () => json(200, { enabled: true, more: false, people: [{ employmentId: 'p1', name: 'Ayesha Khan', title: 'Analyst', unit: { name: 'Finance' }, workPhone: '+92 42 111', workEmail: 'a@example.test' }] }),
};

describe('requests (S1.71a item 1; FR-HRM-MOB-100, -101, OFF-03)', () => {
  const answers = {
    'GET /api/hrm/me/service-kinds': () => json(200, { items: [{ code: 'general', label: { en: 'General query', ur: 'عام سوال' }, isLetter: false }] }),
    'GET /api/hrm/me/service-requests': () => json(200, { items: [{ id: 'r1', requestNo: 'SR-1', kind: 'general', status: 'submitted', createdAt: '2026-12-20T08:00:00Z', canCancel: true }] }),
    'POST /api/hrm/me/service-requests': () => json(201, { key: 'key-0001', command: 'hrm.service.request', outcome: 'accepted', receivedAt: '2026-12-22T04:00:00Z' }),
  };
  const controller = (r: ReturnType<typeof rig>) => new RequestsController({ api: () => r.api, store: () => r.store, outbox: () => r.outbox, changed: async () => undefined });

  it('OFF-03: without a connection a request waits on the phone, is sent once when it returns with its own key, and the phone keeps no text of it', async () => {
    const r = rig(answers);
    const c = controller(r);
    r.state.offline = true;
    expect(await c.sendRequest('general', false, 'private words', 'en')).toEqual({ kind: 'waiting' });
    expect((await c.waiting()).map((i) => i.state)).toEqual(['captured']);
    r.state.offline = false;
    await r.outbox.flush(true);
    await r.outbox.flush(true);
    const posts = r.sent.filter((q) => q.method === 'POST');
    expect(posts).toHaveLength(1);
    expect(JSON.stringify(posts[0]?.headers)).toContain('key-0001');
    expect(JSON.stringify([...r.items.values()])).not.toContain('private words');
    expect(await c.waiting()).toEqual([]);
  });

  it('a letter request is never queued: with no connection it says so and nothing is kept', async () => {
    const r = rig(answers);
    r.state.offline = true;
    expect(await controller(r).sendRequest('salary_certificate', true, '', 'en')).toEqual({ kind: 'offline' });
    expect(r.items.size).toBe(0);
  });

  it('a refusal is shown in plain words and leaves nothing behind', async () => {
    const r = rig({ ...answers, 'POST /api/hrm/me/service-requests': () => json(400, { title: 'errors.hrm.me.service_kind_unknown', receipt: { key: 'key-0001', command: 'hrm.service.request', outcome: 'rejected', errorCode: 'errors.hrm.me.service_kind_unknown', receivedAt: 'x' } }) });
    expect(await controller(r).sendRequest('general', false, 'x', 'en')).toEqual({ kind: 'refused', code: 'errors.hrm.me.service_kind_unknown' });
    expect(r.items.size).toBe(0);
  });

  for (const language of ['en', 'ur'] as const) {
    it(`${language}: the screen lists the person's requests with a status word, in the direction of the language, with no raw key`, async () => {
      const r = rig(answers);
      await wrap(language, <RequestsScreen controller={controller(r)} helpdesk={false} initial={null} />);
      expect(await screen.findByText(translate(language, 'req.status.submitted'))).toBeTruthy();
      expect(rendered()).not.toMatch(/"(req|errors)\.[a-z_.]+"/);
      expect(rendered()).toContain(language === 'ur' ? '"direction":"rtl"' : '"direction":"ltr"');
    });
  }
});

describe('announcements, polls, surveys (S1.71a item 2; FR-HRM-MOB-140, NTF-13, R-1552)', () => {
  const controller = (r: ReturnType<typeof rig>) => new NewsController({ api: () => r.api, store: () => r.store });

  it('announcements are kept for reading without a connection; surveys never are', async () => {
    const r = rig(reads);
    const c = controller(r);
    await c.announcements();
    await c.surveys();
    await c.respond('v1', { q1: 4, q2: 'my secret words' });
    r.state.offline = true;
    const kept = await c.announcements();
    expect(kept).toMatchObject({ kind: 'server', value: { kept: true } });
    expect(await c.surveys()).toEqual({ kind: 'offline' });
    expect([...r.store.data.values()].join('|')).not.toMatch(/Pulse|secret|q1/);
    expect(r.items.size).toBe(0);
  });

  for (const language of ['en', 'ur'] as const) {
    it(`${language}: a critical notice asks for acknowledgement; opening it shows the text and sends the acknowledgement`, async () => {
      const r = rig({ ...reads, 'POST /api/hrm/engagement/my/announcements/a1/acknowledge': () => json(200, {}) });
      await wrap(language, <NewsScreen controller={controller(r)} engagement initialTab="news" initial={null} />);
      expect(await screen.findByText(translate(language, 'nw.ack_needed'))).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(translate(language, 'nw.open', { title: 'Office closed' })));
      expect(screen.getByText('Closed on Friday')).toBeTruthy();
      await fireEvent.press(screen.getByLabelText(translate(language, 'nw.ack')));
      expect(r.sent.some((q) => q.method === 'POST' && q.path.endsWith('/acknowledge'))).toBe(true);
      expect(rendered()).not.toMatch(/"(nw|errors)\.[a-z_.]+"/);
    });
  }

  it('a survey is sent only when every rating is answered, and the screen says the answer is not linked to the name', async () => {
    const r = rig({ ...reads, 'POST /api/hrm/engagement/my/surveys/v1/respond': () => json(200, {}) });
    await wrap('en', <NewsScreen controller={controller(r)} engagement initialTab="surveys" initial={null} />);
    expect(await screen.findByText(translate('en', 'nw.anonymous'))).toBeTruthy();
    expect(screen.queryByLabelText(translate('en', 'nw.surveys.send'))).toBeNull();
    await fireEvent.press(screen.getByLabelText('4'));
    await fireEvent.press(screen.getByLabelText(translate('en', 'nw.surveys.send')));
    const post = r.sent.find((q) => q.method === 'POST');
    expect(typeof post?.body === 'string' ? post.body : new TextDecoder().decode(post?.body as Uint8Array)).toContain('"q1":4');
  });
});

describe('directory and search (S1.71a items 3, 4; FR-HRM-MOB-141, MUX-11)', () => {
  it('the last list is kept for offline; a refusal or a switched-off directory takes the copy away', async () => {
    const r = rig(reads);
    const c = new DirectoryController({ api: () => r.api, store: () => r.store });
    expect((await c.find('')).kind).toBe('server');
    r.state.offline = true;
    expect((await c.find('')).kind).toBe('kept');
    r.state.offline = false;
    const off = rig({ 'GET /api/hrm/directory': () => json(200, { enabled: false, people: [] }) });
    await new DirectoryController({ api: () => off.api, store: () => r.store }).find('');
    expect(r.store.data.has(DirectoryCache.key)).toBe(false);
    await c.find('');
    const denied = rig({ 'GET /api/hrm/directory': () => json(403, { title: 'errors.http.403' }) });
    expect((await new DirectoryController({ api: () => denied.api, store: () => r.store }).find('')).kind).toBe('denied');
    expect(r.store.data.has(DirectoryCache.key)).toBe(false);
  });

  for (const language of ['en', 'ur'] as const) {
    it(`${language}: a colleague shows with work phone and e-mail buttons and no other number`, async () => {
      const r = rig(reads);
      await wrap(language, <DirectoryScreen controller={new DirectoryController({ api: () => r.api, store: () => r.store })} />);
      expect(await screen.findByText('Finance')).toBeTruthy();
      expect(screen.getByLabelText(translate(language, 'dr.call', { number: '+92 42 111' }))).toBeTruthy();
      expect(screen.getByLabelText(translate(language, 'dr.mail', { address: 'a@example.test' }))).toBeTruthy();
      expect(rendered()).not.toMatch(/"dr\.[a-z_.]+"/);
    });
  }

  it('search needs two characters, keeps recent searches on the phone and opens the right screen', async () => {
    const r = rig({ 'GET /api/hrm/me/search': () => json(200, { groups: [{ kind: 'tasks', items: [{ id: 't1', title: 'Visit site' }] }] }) });
    const opened: string[] = [];
    const c = new SearchController({ api: () => r.api, store: () => r.store, open: (l) => opened.push(l) });
    expect(await c.search('a')).toBeNull();
    await wrap('en', <SearchScreen controller={c} />);
    await fireEvent.changeText(screen.getByLabelText(translate('en', 'fnd.search')), 'vis');
    await fireEvent.press(screen.getByLabelText(translate('en', 'fnd.go')));
    await fireEvent.press(await screen.findByLabelText('Visit site'));
    expect(opened).toEqual(['erpmobile://tasks/t1']);
    expect(await c.history()).toEqual(['vis']);
    await c.forget();
    expect(await c.history()).toEqual([]);
  });

  it('MUX-10: every link a search or a notice carries is one the app reads', () => {
    for (const kind of ['people', 'tasks', 'requests', 'helpdesk', 'documents', 'letters']) expect(parseDeepLink(linkOf(kind, '0a1b2c3d-0000-4000-8000-000000000001'))).not.toBeNull();
    const id = '0a1b2c3d-0000-4000-8000-000000000001';
    expect(parseDeepLink(`/helpdesk/${id}`)).toEqual({ destination: 'requests', id });
    expect(parseDeepLink(`/announcements/${id}`)).toEqual({ destination: 'announcements', id });
    expect(parseDeepLink(`/polls/${id}`)).toEqual({ destination: 'announcements.polls', id });
    expect(parseDeepLink(`/surveys/${id}`)).toEqual({ destination: 'announcements.surveys', id });
    expect(parseDeepLink(`/me/letters?policy=${id}`)?.destination).toBe('announcements.policies');
    expect(parseDeepLink(`/me/letters?letter=${id}`)?.destination).toBe('documents.letters');
  });
});
