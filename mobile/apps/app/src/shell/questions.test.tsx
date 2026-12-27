// Slice S1.71d (R-2644; FR-KRN-WFL-07, FR-HRM-MUX-05, -08; R-2810): an approver's question on the phone. The requester reads and answers it, online only, and never loses what was typed;
// the approver sees questions and answers and may ask. The server is a fake transport; the real server is exercised by the contract tests.
import { act, fireEvent, render, screen } from '@testing-library/react-native';
import { ApiClient, askQuestion, fetchAskedRequests, readQuestions } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { AskedScreen, QuestionTrail, askRequester } from './questions';
import { openLink, parseDeepLink, ScreenRegistry } from './navigation';
import { LookProvider } from './ui';
import type { Translate } from './ui';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const ID = '0192a000-0000-7000-8000-000000000001';

const open = [{ id: ID, title: { en: 'Annual leave', ur: 'سالانہ رخصت' }, questions: [{ question: 'Who covers you?', askedAt: '2026-12-26T06:00:00Z' }] }];
const history = [
  { event: 'submitted', details: { amount: 5 } },
  { event: 'info_requested', at: '2026-12-26T06:00:00Z', details: { question: 'Who covers you?' } },
  { event: 'info_answered', at: '2026-12-26T07:00:00Z', details: { answer: 'Bilal' } },
];

/** `lost` answers: the request reaches the server (or not) and the reply never comes. */
function rig(state: { rows?: unknown[]; reply?: 'ok' | 'lost_arrived' | 'lost' | 'gone' | 'broken'; offline?: boolean } = {}) {
  const sent: HttpRequest[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (state.offline) throw new Error('network');
      sent.push(request);
      const path = request.path.split('?')[0];
      if (request.method === 'GET' && path === '/api/wf/my-requests') return json(200, state.rows ?? open);
      if (request.method === 'GET') return json(200, { history: state.rows?.length === 0 ? history : [] });
      if (state.reply === 'lost') throw new Error('network');
      if (state.reply === 'lost_arrived') {
        state.rows = [];
        throw new Error('network');
      }
      if (state.reply === 'gone') {
        state.rows = [];
        return json(409, { title: 'errors.workflow.no_question' });
      }
      if (state.reply === 'broken') return json(500, { title: 'errors.http.500' });
      state.rows = [];
      return json(200, {});
    },
    clock: { now: () => new Date('2026-12-27T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  return { api, sent, state, of: () => api };
}

const show = async (language: Language, ui: React.ReactElement) => await render(<LookProvider language={language} themeName="light" primary={null}>{ui}</LookProvider>);
const press = async (name: string) => { await act(async () => { await fireEvent.press(screen.getByRole('button', { name })); }); };
const type = async (label: string, value: string) => { await act(async () => { await fireEvent.changeText(screen.getByLabelText(label), value); }); };

describe('an approver question on the phone (S1.71d, R-2644)', () => {
  it('FR-KRN-WFL-07: the client reads only requests with a waiting question, and only questions and answers of a history', async () => {
    const r = rig({ rows: [...open, { id: 'other', title: {}, questions: [] }] });
    expect((await fetchAskedRequests(r.api)).map((x) => x.id)).toEqual([ID]);
    expect(r.sent[0]?.path).toBe('/api/wf/my-requests?openQuestion=true');
    expect(readQuestions(history)).toEqual([{ answer: false, text: 'Who covers you?', at: '2026-12-26T06:00:00Z' }, { answer: true, text: 'Bilal', at: '2026-12-26T07:00:00Z' }]);
    expect(readQuestions(undefined)).toEqual([]);
    await askQuestion(r.api, 't1', '  Why? ');
    expect(r.sent[1]?.path).toBe('/api/wf/tasks/t1/ask');
    expect(JSON.parse(String(r.sent[1]?.body))).toEqual({ question: 'Why?' });
  });

  it('R-2901: the notice link opens the answer page of that request where the build has it', () => {
    const link = parseDeepLink(`/sent-requests/${ID}`);
    expect(link).toEqual({ destination: 'requests.sent', id: ID });
    const registry = new ScreenRegistry();
    registry.register('requests', () => null);
    registry.register('requests.sent', () => null);
    const policy = { features: new Set(['hrm.core']), trustedFunctions: [] } as unknown as Parameters<typeof openLink>[0];
    expect(openLink(policy, registry, link!).destination).toBe('requests.sent');
    expect(openLink(policy, new ScreenRegistry(), link!).destination).toBe('home');
  });

  for (const language of ['en', 'ur'] as const) {
    const t = (key: Parameters<typeof translate>[1], values?: Record<string, string>) => translate(language, key, values);
    it(`FR-KRN-WFL-07, FR-HRM-MUX-08 ${language}: the question is read in its request, answered and gone; an empty answer is not sent`, async () => {
      const r = rig();
      await show(language, <AskedScreen api={r.of} id={ID} />);
      expect(await screen.findByText(language === 'ur' ? 'سالانہ رخصت' : 'Annual leave')).toBeTruthy();
      expect(screen.getByText(/Who covers you\?/)).toBeTruthy();
      await press(t('req.q.send'));
      expect(screen.getByText(t('req.reason.body_invalid'))).toBeTruthy();
      await type(t('req.q.answer'), ' Bilal ');
      await press(t('req.q.send'));
      expect(screen.getByText(t('req.q.sent'))).toBeTruthy();
      expect(screen.getByText(t('req.q.none'))).toBeTruthy();
      const post = r.sent.find((x) => x.method === 'POST');
      expect(post?.path).toBe(`/api/wf/instances/${ID}/answer`);
      expect(JSON.parse(String(post?.body))).toEqual({ answer: 'Bilal' });
    });
  }

  const t = (key: Parameters<typeof translate>[1]) => translate('en', key);
  const answer = async (reply: NonNullable<Parameters<typeof rig>[0]>['reply']) => {
    const r = rig({ reply });
    await show('en', <AskedScreen api={r.of} id={null} />);
    await type(t('req.q.answer'), 'Bilal');
    await press(t('req.q.send'));
    return r;
  };

  it('R-2810: a lost reply is read again: an answer that is in the history is told as sent', async () => {
    await answer('lost_arrived');
    expect(screen.getByText(t('req.q.sent'))).toBeTruthy();
    expect(screen.queryByLabelText(t('req.q.answer'))).toBeNull();
  });

  it.each(['lost', 'broken'] as const)('R-2810: %s: it is not known whether it was sent, and what was typed stays', async (reply) => {
    await answer(reply);
    expect(screen.getByText(t('req.q.unknown'))).toBeTruthy();
    expect(screen.getByLabelText(t('req.q.answer')).props.value).toBe('Bilal');
  });

  it('R-3000: a question settled meanwhile keeps the typed text and offers no send', async () => {
    await answer('gone');
    expect(screen.getAllByText(t('req.reason.not_pending')).length).toBeGreaterThan(0);
    expect(screen.getByLabelText(t('req.q.answer')).props.value).toBe('Bilal');
    expect(screen.queryByRole('button', { name: t('req.q.send') })).toBeNull();
  });

  it('online only: without a connection nothing is sent or kept, and the page says so', async () => {
    const r = rig({ offline: true });
    await show('en', <AskedScreen api={r.of} id={null} />);
    expect(await screen.findByText(t('req.needs_connection'))).toBeTruthy();
    r.state.offline = false;
    await press(t('lv.retry'));
    expect(screen.getByText('Annual leave')).toBeTruthy();
  });

  it('the approver sees what was asked and answered, and asking needs words', async () => {
    await show('en', <QuestionTrail items={readQuestions(history)} />);
    expect(screen.getByText(translate('en', 'lv.q.question', { text: 'Who covers you?' }))).toBeTruthy();
    expect(screen.getByText(translate('en', 'lv.q.answer', { text: 'Bilal' }))).toBeTruthy();
    const say = ((key: Parameters<typeof translate>[1]) => translate('en', key)) as Translate;
    const asked: string[] = [];
    const ask = async (q: string) => { asked.push(q); return { kind: 'done' }; };
    expect(await askRequester(say, '  ', ask, String)).toEqual({ said: t('lv.q.need'), asked: false, again: false });
    expect(await askRequester(say, ' Why? ', ask, String)).toEqual({ said: t('lv.q.asked'), asked: true, again: true });
    expect(await askRequester(say, 'Why?', async () => ({ kind: 'offline' }), String)).toEqual({ said: t('req.q.unknown'), asked: false, again: true });
    expect(await askRequester(say, 'Why?', async () => ({ kind: 'refused', code: 'x' }), String)).toEqual({ said: 'x', asked: false, again: false });
    expect(asked).toEqual(['Why?']);
  });
});
