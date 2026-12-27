// An approver's question and the requester's answer (slice S1.71d, R-2644; FR-KRN-WFL-07, FR-HRM-MUX-05, -08). Online only: nothing is queued and nothing is kept on the phone; what a person
// typed stays in the box until it was sent. A reply that was lost is "not known": the state is read again and the screen says what it finds (R-2810).
import { useCallback, useEffect, useMemo, useState } from 'react';
import { View } from 'react-native';
import { ApiError, OfflineError, answerQuestion, fetchAskedRequests, fetchQuestions, pickName } from '@erp/mobile-api-client';
import type { ApiClient, AskedRequest, QuestionEntry } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import { Guarded } from '../work/base';
import { refusalText } from '../work/says';
import { Field, styles } from '../work/ui';
import { Body, Button, Card, useLook } from './ui';
import type { Translate } from './ui';

export type Answered = { kind: 'sent' | 'unknown' | 'offline' | 'busy' } | { kind: 'refused'; code: string };

export class AskedController extends Guarded {
  list() {
    return this.read(fetchAskedRequests);
  }

  async send(id: string, text: string): Promise<Answered> {
    let lost = false;
    const out = await this.act(async (api) => {
      try {
        await answerQuestion(api, id, text);
      } catch (error) {
        if (!(error instanceof OfflineError) && !(error instanceof ApiError && error.status >= 500 && error.status !== 503)) throw error;
        lost = true;
      }
    });
    if (out.kind !== 'done') return out;
    if (!lost) return { kind: 'sent' };
    const open = await this.list();
    const trail = await this.read((api) => fetchQuestions(api, id));
    // It arrived when the question no longer waits and the history holds these words.
    const arrived = open.kind === 'server' && trail.kind === 'server' && !open.value.some((r) => r.id === id) && trail.value.some((q) => q.answer && q.text === text);
    return { kind: arrived ? 'sent' : 'unknown' };
  }
}

/** The person's own requests that wait for an answer; with an id (the notice's link), only that one. */
export function AskedScreen({ api, id }: { api: () => ApiClient | null; id: string | null }) {
  const { t, language } = useLook();
  const controller = useMemo(() => new AskedController(api), [api]);
  const [rows, setRows] = useState<AskedRequest[] | null>(null);
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [offline, setOffline] = useState(false);
  const [said, setSaid] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const load = useCallback(async () => {
    const read = await controller.list();
    setOffline(read.kind !== 'server');
    // A request whose question is gone stays while something is typed for it: the text is never taken away.
    if (read.kind === 'server') setRows((before) => [...read.value, ...(before ?? []).filter((r) => !read.value.some((x) => x.id === r.id)).map((r) => ({ ...r, questions: [] }))]);
  }, [controller]);
  useEffect(() => {
    void load();
  }, [load]);
  const send = async (request: string) => {
    const text = (drafts[request] ?? '').trim();
    if (!text) {
      setSaid(t('req.reason.body_invalid'));
      return;
    }
    setBusy(true);
    const out = await controller.send(request, text);
    if (out.kind === 'sent') setDrafts((d) => ({ ...d, [request]: '' }));
    if (out.kind === 'sent') setSaid(t('req.q.sent'));
    else if (out.kind === 'unknown') setSaid(t('req.q.unknown'));
    else if (out.kind === 'offline') setSaid(t('req.needs_connection'));
    else if (out.kind === 'refused') setSaid(/no_question|not_running/.test(out.code) ? t('req.reason.not_pending') : refusalText(t, 'req', out.code));
    await load();
    setBusy(false);
  };
  const shown = (rows ?? []).filter((r) => (id === null || r.id === id) && (r.questions.length > 0 || !!drafts[r.id]));
  return (
    <View style={styles.gap}>
      {said ? <Body>{said}</Body> : null}
      {offline ? <Body>{t('req.needs_connection')}</Body> : null}
      {offline ? <Button label={t('lv.retry')} secondary onPress={() => void load()} /> : null}
      {rows === null ? (offline ? null : <Body muted>{t('req.loading')}</Body>) : shown.length === 0 ? <Body muted>{t('req.q.none')}</Body> : null}
      {shown.map((r) => (
        <Card key={r.id} title={pickName(r.title, language)}>
          {r.questions.map((q, i) => <Body key={i}>{`${q.at ? `${formatDay(language, q.at.slice(0, 10))}: ` : ''}${q.text}`}</Body>)}
          {r.questions.length === 0 ? <Body muted>{t('req.reason.not_pending')}</Body> : null}
          <Field label={t('req.q.answer')} value={drafts[r.id] ?? ''} onChange={(v) => setDrafts((d) => ({ ...d, [r.id]: v }))} multiline maxLength={2000} />
          {r.questions.length > 0 ? <Button label={t('req.q.send')} busy={busy} onPress={() => void send(r.id)} /> : null}
        </Card>
      ))}
    </View>
  );
}

/** What was asked and answered, for the person who decides. */
export function QuestionTrail({ items = [] }: { items?: readonly QuestionEntry[] }) {
  const { t } = useLook();
  return <>{items.map((q, i) => <Body key={i}>{t(q.answer ? 'lv.q.answer' : 'lv.q.question', { text: q.text })}</Body>)}</>;
}

/** Sends the comment box's text as a question. `asked`: it went; `again`: read the request again. */
export async function askRequester(t: Translate, question: string, ask: (question: string) => Promise<{ kind: string; code?: string }>, reason: (code: string) => string): Promise<{ said: string | null; asked: boolean; again: boolean }> {
  if (!question.trim()) return { said: t('lv.q.need'), asked: false, again: false };
  const out = await ask(question.trim());
  if (out.kind === 'done') return { said: t('lv.q.asked'), asked: true, again: true };
  if (out.kind === 'offline') return { said: t('req.q.unknown'), asked: false, again: true };
  return { said: out.kind === 'refused' ? reason(out.code ?? '') : null, asked: false, again: false };
}
