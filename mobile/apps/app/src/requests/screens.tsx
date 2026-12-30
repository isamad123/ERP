// The requests screens (slice S1.71a; FR-HRM-MOB-100, -101, MUX-05, MUX-08): HR requests with their status, and the helpdesk tickets of the person with their messages. A new request
// written without a connection is shown as waiting until the server answers. Nothing of a ticket's messages is kept on the phone.
import { useState } from 'react';
import { View } from 'react-native';
import { REQUEST_NOTE_MAX, TICKET_SUBJECT_MAX, TICKET_TEXT_MAX } from '@erp/mobile-api-client';
import type { OutboxItem, RequestCatalogue, ServiceRow } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import { useLoaded } from '../work/useLoaded';
import { Choices, Field, styles } from '../work/ui';
import { actedText, refusalText, word } from '../work/says';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';
import type { RequestsController, Sent } from './controller';

const pick = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? fallback;
const toneOf = (status: string): 'ok' | 'bad' | 'wait' => (['fulfilled', 'resolved', 'closed'].includes(status) ? 'ok' : ['cancelled', 'rejected'].includes(status) ? 'bad' : 'wait');

export function RequestsScreen({ controller, proof, helpdesk, initial, onAsked }: { controller: RequestsController; proof?: ProofController; helpdesk: boolean; initial: string | null; onAsked?: () => void }) {
  const { t } = useLook();
  const [tab, setTab] = useState<'hr' | 'desk'>(initial && helpdesk ? 'desk' : 'hr');
  const [open, setOpen] = useState<string | null>(initial);
  const [tick, setTick] = useState(0);
  const again = () => setTick((n) => n + 1);
  const catalogue = useLoaded(() => controller.catalogue(helpdesk), [controller, helpdesk]);
  if (open && helpdesk) return <Thread controller={controller} proof={proof} id={open} onBack={() => setOpen(null)} />;
  return (
    <View style={styles.gap}>
      {helpdesk ? <Choices value={tab} options={[{ code: 'hr', label: t('req.tab.hr') }, { code: 'desk', label: t('req.tab.desk') }]} onPick={setTab} /> : null}
      <Waiting controller={controller} tick={tick} onChanged={again} />
      {onAsked ? <Button label={t('req.q.title')} secondary onPress={onAsked} /> : null}
      {tab === 'hr'
        ? <HrRequests controller={controller} proof={proof} catalogue={catalogue.value?.kind === 'server' ? catalogue.value.value : null} tick={tick} onChanged={again} />
        : <Desk controller={controller} catalogue={catalogue.value?.kind === 'server' ? catalogue.value.value : null} tick={tick} onChanged={again} onOpen={setOpen} />}
    </View>
  );
}

function Waiting({ controller, tick, onChanged }: { controller: RequestsController; tick: number; onChanged: () => void }) {
  const { t } = useLook();
  const { value } = useLoaded(() => controller.waiting(), [controller, tick]);
  if (!value || value.length === 0) return null;
  return (
    <Card title={t('req.waiting.title')}>
      {value.map((i: OutboxItem) => (
        <View key={i.key} style={styles.item}>
          <Chip label={t(i.state === 'rejected' ? 'req.waiting.refused' : 'req.waiting.sending')} tone={i.state === 'rejected' ? 'bad' : 'wait'} />
          {i.reason && i.state === 'rejected' ? <Body>{refusalText(t, 'req', i.reason)}</Body> : null}
          {i.state !== 'uploading' ? <Button label={t('req.waiting.discard')} secondary onPress={() => void controller.discard(i.key).then(onChanged)} /> : null}
        </View>
      ))}
    </Card>
  );
}

function useSend(onDone: () => void) {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const send = async (run: () => Promise<Sent>, clear: () => void) => {
    setBusy(true);
    try {
      const out = await run();
      if (out.kind === 'sent' || out.kind === 'waiting') {
        clear();
        setMessage(t(out.kind === 'sent' ? 'req.sent' : 'req.saved'));
        onDone();
      } else if (out.kind === 'refused') setMessage(refusalText(t, 'req', out.code));
      else if (out.kind === 'offline') setMessage(t('req.needs_connection'));
    } finally {
      setBusy(false);
    }
  };
  return { message, setMessage, busy, send };
}

function HrRequests({ controller, proof, catalogue, tick, onChanged }: { controller: RequestsController; proof?: ProofController; catalogue: RequestCatalogue | null; tick: number; onChanged: () => void }) {
  const [filesFor, setFilesFor] = useState<string | null>(null);
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.requests(), [controller, tick]);
  const [kind, setKind] = useState<string | null>(null);
  const [note, setNote] = useState('');
  const { message, setMessage, busy, send } = useSend(onChanged);
  const chosen = catalogue?.kinds.find((k) => k.code === kind);
  const cancel = async (r: ServiceRow) => {
    const said = actedText(t, 'req', await controller.cancel(r.id), 'req.needs_connection');
    setMessage(said);
    if (!said) reload();
  };
  return (
    <View style={styles.gap}>
      <Card title={t('req.new')}>
        {!catalogue ? <Body muted>{t('req.needs_connection')}</Body> : (
          <>
            <Choices value={kind} options={catalogue.kinds.map((k) => ({ code: k.code, label: pick(k.label, language, k.code) }))} onPick={setKind} />
            {chosen?.isLetter ? <Body muted>{t('req.letter_note')}</Body> : null}
            <Field label={t('req.note')} value={note} onChange={setNote} multiline maxLength={REQUEST_NOTE_MAX} />
            {chosen ? <Button label={t('req.send')} busy={busy} onPress={() => void send(() => controller.sendRequest(chosen.code, chosen.isLetter, note, language), () => { setKind(null); setNote(''); })} /> : null}
          </>
        )}
        {message ? <Body>{message}</Body> : null}
      </Card>
      <Card title={t('req.mine')}>
        {value === null ? <Body muted>{t('req.loading')}</Body> : value.kind !== 'server' ? <Body muted>{t('req.needs_connection')}</Body> : value.value.length === 0 ? <Body muted>{t('req.none')}</Body> : value.value.map((r) => (
          <View key={r.id} style={styles.item}>
            <Body>{`${r.requestNo} · ${pick(catalogue?.kinds.find((k) => k.code === r.kind)?.label ?? {}, language, r.kind)}`}</Body>
            <Body muted>{formatDay(language, r.createdAt.slice(0, 10))}</Body>
            <Chip label={word(t, 'req.status', r.status)} tone={toneOf(r.status)} />
            {r.note ? <Body muted>{r.note}</Body> : null}
            {r.reason ? <Body>{r.reason}</Body> : null}
            {proof ? <Button label={t('fl.title')} secondary onPress={() => setFilesFor(filesFor === r.id ? null : r.id)} /> : null}
            {proof && filesFor === r.id ? <ProofSection proof={proof} ownerType="hrm.service_requests" ownerId={r.id} canAdd={['submitted', 'in_progress'].includes(r.status)} sensitive /> : null}
            {r.canCancel ? <Button label={t('req.cancel')} secondary onPress={() => void cancel(r)} /> : null}
          </View>
        ))}
      </Card>
    </View>
  );
}

function Desk({ controller, catalogue, tick, onChanged, onOpen }: { controller: RequestsController; catalogue: RequestCatalogue | null; tick: number; onChanged: () => void; onOpen: (id: string) => void }) {
  const { t, language } = useLook();
  const { value } = useLoaded(() => controller.tickets(), [controller, tick]);
  const [category, setCategory] = useState<string | null>(null);
  const [subject, setSubject] = useState('');
  const [text, setText] = useState('');
  const { message, busy, send } = useSend(onChanged);
  const ready = category !== null && subject.trim().length > 0 && text.trim().length > 0;
  return (
    <View style={styles.gap}>
      <Card title={t('req.ticket.new')}>
        {!catalogue ? <Body muted>{t('req.needs_connection')}</Body> : (
          <>
            <Choices value={category} options={catalogue.categories.map((c) => ({ code: c.id, label: pick(c.name, language, c.id) }))} onPick={setCategory} />
            <Field label={t('req.ticket.subject')} value={subject} onChange={setSubject} maxLength={TICKET_SUBJECT_MAX} />
            <Field label={t('req.ticket.text')} value={text} onChange={setText} multiline maxLength={TICKET_TEXT_MAX} />
            <Body muted>{t('req.ticket.not_cases')}</Body>
            {ready ? <Button label={t('req.send')} busy={busy} onPress={() => void send(() => controller.sendTicket(category, subject, text), () => { setSubject(''); setText(''); })} /> : null}
          </>
        )}
        {message ? <Body>{message}</Body> : null}
      </Card>
      <Card title={t('req.ticket.mine')}>
        {value === null ? <Body muted>{t('req.loading')}</Body> : value.kind !== 'server' ? <Body muted>{t('req.needs_connection')}</Body> : value.value.length === 0 ? <Body muted>{t('req.none')}</Body> : value.value.map((r) => (
          <View key={r.id} style={styles.item}>
            <Body>{`${r.ticketNo} · ${r.subject}`}</Body>
            <Chip label={word(t, 'req.ticket.status', r.status)} tone={toneOf(r.status)} />
            <Button label={t('req.ticket.open', { number: r.ticketNo })} secondary onPress={() => onOpen(r.id)} />
          </View>
        ))}
      </Card>
    </View>
  );
}

function Thread({ controller, proof, id, onBack }: { controller: RequestsController; proof?: ProofController; id: string; onBack: () => void }) {
  const { t, language } = useLook();
  const { value, reload } = useLoaded(() => controller.thread(id), [controller, id]);
  const [text, setText] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async (action: () => ReturnType<RequestsController['reply']>, done: () => void) => {
    setBusy(true);
    try {
      const said = actedText(t, 'req', await action(), 'req.needs_connection');
      setMessage(said);
      if (!said) {
        done();
        reload();
      }
    } finally {
      setBusy(false);
    }
  };
  return (
    <View style={styles.gap}>
      <Button label={t('req.back')} secondary onPress={onBack} />
      {value === null ? <Body muted>{t('req.loading')}</Body> : value.kind !== 'server' ? <Body muted>{t('req.needs_connection')}</Body> : (
        <>
          <Card title={`${value.value.ticket.ticketNo} · ${value.value.ticket.subject}`}>
            <Chip label={word(t, 'req.ticket.status', value.value.ticket.status)} tone={toneOf(value.value.ticket.status)} />
            {value.value.messages.map((m) => (
              <View key={m.id} style={styles.item} accessible>
                <Body muted>{`${t(m.kind === 'requester' ? 'req.ticket.you' : 'req.ticket.hr')} · ${formatDay(language, m.at.slice(0, 10))}`}</Body>
                <Body>{m.body}</Body>
              </View>
            ))}
          </Card>
          {proof ? <ProofSection proof={proof} ownerType="hrm.helpdesk_tickets" ownerId={id} canAdd={!['closed', 'merged'].includes(value.value.ticket.status)} sensitive /> : null}
          {!['closed', 'merged'].includes(value.value.ticket.status) ? (
            <Card title={t('req.ticket.reply')}>
              <Field label={t('req.ticket.text')} value={text} onChange={setText} multiline maxLength={TICKET_TEXT_MAX} />
              {text.trim() ? <Button label={t('req.send')} busy={busy} onPress={() => void run(() => controller.reply(id, text), () => setText(''))} /> : null}
            </Card>
          ) : null}
          {['resolved', 'closed'].includes(value.value.ticket.status) ? (
            <Card title={t('req.ticket.rate')}>
              {value.value.rated !== null ? <Body>{t('req.ticket.rated', { score: value.value.rated })}</Body> : (
                <Choices value={null} options={['1', '2', '3', '4', '5'].map((n) => ({ code: n, label: n }))} onPick={(n) => void run(() => controller.rate(id, Number(n)), () => undefined)} />
              )}
            </Card>
          ) : null}
        </>
      )}
      {message ? <Body>{message}</Body> : null}
    </View>
  );
}
