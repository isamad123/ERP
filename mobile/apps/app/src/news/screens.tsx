// The announcements, polls, surveys and policy screens (slice S1.71a; FR-HRM-MOB-140, NTF-13, DOC-06, MUX-05, MUX-08). A prompt stands out where acknowledgement is required. A vote and a
// survey answer live only in the screen until they are sent.
import { useState } from 'react';
import { View } from 'react-native';
import type { Announcement, FileKind, Poll, Publication, Survey } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import { useLoaded } from '../work/useLoaded';
import { Choices, Field, styles } from '../work/ui';
import { actedText } from '../work/says';
import { FileViewer } from '../files/viewer';
import type { NewsController } from './controller';

export type NewsTab = 'news' | 'polls' | 'surveys' | 'policies';

export function NewsScreen({ controller, engagement, initialTab, initial }: { controller: NewsController; engagement: boolean; initialTab: NewsTab; initial: string | null }) {
  const { t } = useLook();
  const [tab, setTab] = useState<NewsTab>(engagement ? initialTab : 'policies');
  const tabs: NewsTab[] = engagement ? ['news', 'polls', 'surveys', 'policies'] : ['policies'];
  return (
    <View style={styles.gap}>
      {tabs.length > 1 ? <Choices value={tab} options={tabs.map((c) => ({ code: c, label: t(`nw.tab.${c}`) }))} onPick={setTab} /> : null}
      {tab === 'news' ? <Feed controller={controller} initial={initial} /> : null}
      {tab === 'polls' ? <Polls controller={controller} /> : null}
      {tab === 'surveys' ? <Surveys controller={controller} /> : null}
      {tab === 'policies' ? <Policies controller={controller} /> : null}
    </View>
  );
}

function useAct(reload: () => void) {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async (action: () => ReturnType<NewsController['acknowledge']>, done?: string) => {
    setBusy(true);
    try {
      const said = actedText(t, 'nw', await action(), 'nw.needs_connection');
      setMessage(said ?? done ?? null);
      if (!said) reload();
    } finally {
      setBusy(false);
    }
  };
  return { message, busy, run };
}

function Feed({ controller, initial }: { controller: NewsController; initial: string | null }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.announcements(), [controller]);
  const [open, setOpen] = useState<string | null>(initial);
  const [find, setFind] = useState('');
  const { message, busy, run } = useAct(reload);
  if (value === null) return <Body muted>{t('nw.loading')}</Body>;
  if (value.kind !== 'server') return <Body muted>{t('nw.needs_connection')}</Body>;
  const { rows, read, kept } = value.value;
  const needle = find.trim().toLowerCase();
  const shown = rows.filter((r) => !needle || `${r.title} ${r.lines.join(' ')}`.toLowerCase().includes(needle));
  const view = (r: Announcement) => {
    setOpen(r.id);
    void controller.markRead(r.id);
  };
  return (
    <View style={styles.gap}>
      {kept ? <Body muted>{t('nw.kept')}</Body> : null}
      <Field label={t('nw.search')} value={find} onChange={setFind} />
      {shown.length === 0 ? <Body muted>{t('nw.none')}</Body> : shown.map((r) => (
        <Card key={r.id} title={r.title}>
          <View style={styles.row}>
            {!read.has(r.id) && open !== r.id ? <Chip label={t('nw.unread')} tone="info" /> : null}
            {r.requiresAck ? <Chip label={t(r.acknowledgedAt ? 'nw.acknowledged' : 'nw.ack_needed')} tone={r.acknowledgedAt ? 'ok' : 'wait'} /> : null}
          </View>
          <Body muted>{formatDay(language, r.publishedAt.slice(0, 10))}</Body>
          {open === r.id ? (
            <>
              {r.lines.map((line, i) => <Body key={i}>{line}</Body>)}
              {r.requiresAck && !r.acknowledgedAt && !kept ? <Button label={t('nw.ack')} busy={busy} onPress={() => void run(() => controller.acknowledge(r.id))} /> : null}
            </>
          ) : <Button label={t('nw.open', { title: r.title })} secondary onPress={() => view(r)} />}
        </Card>
      ))}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}

function Polls({ controller }: { controller: NewsController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.polls(), [controller]);
  if (value === null) return <Body muted>{t('nw.loading')}</Body>;
  if (value.kind !== 'server') return <Body muted>{t('nw.needs_connection')}</Body>;
  if (value.value.length === 0) return <Body muted>{t('nw.polls.none')}</Body>;
  return <View style={styles.gap}>{value.value.map((p) => <PollCard key={p.id} poll={p} controller={controller} reload={reload} />)}</View>;
}

function PollCard({ poll, controller, reload }: { poll: Poll; controller: NewsController; reload: () => void }) {
  const { t, language } = useLook();
  const [picked, setPicked] = useState<string[]>([]);
  const { message, busy, run } = useAct(reload);
  const toggle = (code: string) => setPicked((was) => (poll.multiple ? (was.includes(code) ? was.filter((c) => c !== code) : [...was, code]) : [code]));
  return (
    <Card title={poll.question}>
      <Body muted>{t('nw.closes', { day: formatDay(language, poll.closesOn) })}</Body>
      {poll.anonymous ? <Body muted>{t('nw.anonymous')}</Body> : <Body muted>{t('nw.named')}</Body>}
      {poll.voted ? <Chip label={t('nw.polls.voted')} tone="ok" /> : (
        <>
          <View style={styles.row}>{poll.options.map((o) => <Button key={o.code} label={o.text} secondary={!picked.includes(o.code)} role="tab" selected={picked.includes(o.code)} onPress={() => toggle(o.code)} />)}</View>
          {picked.length > 0 ? <Button label={t('nw.polls.vote')} busy={busy} onPress={() => void run(() => controller.vote(poll.id, picked))} /> : null}
        </>
      )}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

function Surveys({ controller }: { controller: NewsController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.surveys(), [controller]);
  if (value === null) return <Body muted>{t('nw.loading')}</Body>;
  if (value.kind !== 'server') return <Body muted>{t('nw.needs_connection')}</Body>;
  const open = value.value.filter((s) => s.status === 'open' || s.completed);
  if (open.length === 0) return <Body muted>{t('nw.surveys.none')}</Body>;
  return <View style={styles.gap}>{open.map((s) => <SurveyCard key={s.id} survey={s} controller={controller} reload={reload} />)}</View>;
}

function SurveyCard({ survey, controller, reload }: { survey: Survey; controller: NewsController; reload: () => void }) {
  const { t, language } = useLook();
  const [answers, setAnswers] = useState<Record<string, string | number>>({});
  const { message, busy, run } = useAct(reload);
  const set = (code: string, v: string | number) => setAnswers((a) => ({ ...a, [code]: v }));
  const given = () => Object.fromEntries(Object.entries(answers).filter(([, v]) => v !== ''));
  const complete = survey.questions.every((q) => q.type === 'text' || answers[q.code] !== undefined);
  return (
    <Card title={survey.title}>
      <Body muted>{t('nw.closes', { day: formatDay(language, survey.closesOn) })}</Body>
      <Body muted>{t('nw.anonymous')}</Body>
      {survey.completed ? <Chip label={t('nw.surveys.answered')} tone="ok" /> : (
        <>
          {survey.questions.map((q) => (
            <View key={q.code} style={styles.item}>
              <Body>{q.text}</Body>
              {q.type === 'rating' ? <Choices value={answers[q.code] === undefined ? null : String(answers[q.code])} options={['1', '2', '3', '4', '5'].map((n) => ({ code: n, label: n }))} onPick={(n) => set(q.code, Number(n))} /> : null}
              {q.type === 'choice' ? <Choices value={(answers[q.code] as string | undefined) ?? null} options={q.options.map((o) => ({ code: o.code, label: o.text }))} onPick={(c) => set(q.code, c)} /> : null}
              {q.type === 'text' ? <Field label={t('nw.surveys.text')} value={(answers[q.code] as string | undefined) ?? ''} onChange={(v) => set(q.code, v)} multiline maxLength={2000} /> : null}
            </View>
          ))}
          {complete ? <Button label={t('nw.surveys.send')} busy={busy} onPress={() => void run(() => controller.respond(survey.id, given()))} /> : <Body muted>{t('nw.surveys.answer_all')}</Body>}
        </>
      )}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

function Policies({ controller }: { controller: NewsController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.publications(), [controller]);
  if (value === null) return <Body muted>{t('nw.loading')}</Body>;
  if (value.kind !== 'server') return <Body muted>{t('nw.needs_connection')}</Body>;
  if (value.value.length === 0) return <Body muted>{t('nw.policies.none')}</Body>;
  return <View style={styles.gap}>{value.value.map((p) => <PolicyCard key={p.id} item={p} controller={controller} reload={reload} />)}</View>;
}

function PolicyCard({ item, controller, reload }: { item: Publication; controller: NewsController; reload: () => void }) {
  const { t, language } = useLook();
  const [file, setFile] = useState<{ bytes: Uint8Array; kind: FileKind } | null>(null);
  const [said, setSaid] = useState<string | null>(null);
  const { message, busy, run } = useAct(reload);
  const title = item.title[language] ?? item.title.en ?? '';
  const open = async () => {
    const out = await controller.open(item.fileId as string);
    if (out.kind === 'done') setFile(out.value);
    else setSaid(actedText(t, 'nw', out, 'nw.needs_connection'));
  };
  return (
    <Card title={title}>
      <Body muted>{t('nw.policies.version', { version: item.version })}</Body>
      {item.requiresAck ? <Chip label={t(item.acknowledged ? 'nw.acknowledged' : 'nw.ack_needed')} tone={item.acknowledged ? 'ok' : 'wait'} /> : null}
      {item.fileId && !file ? <Button label={t('nw.policies.read')} secondary onPress={() => void open()} /> : null}
      {file ? <FileViewer bytes={file.bytes} kind={file.kind} secure={false} /> : null}
      {item.requiresAck && !item.acknowledged ? <Button label={t('nw.policies.accept')} busy={busy} onPress={() => void run(() => controller.accept(item.id))} /> : null}
      {message ?? said ? <Body>{message ?? said}</Body> : null}
    </Card>
  );
}
