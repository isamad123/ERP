// The person's own grievances on the phone (slice S1.71c Build item 16; FR-HRM-ERL-08, BR-14, MUX-05, MUX-08, MSEC-10). The list holds only what the person raised: its number, kind, status and
// stage, and nothing to open, because a party never sees the case (S1.71 finding 3). Raising names whom it is about, warns when the line manager can read the kind, needs a connection, and
// forgets the text the moment it is sent or the screen closes. The screen holds the secure window: no screenshot, blank in the task switcher.
import { useEffect, useState } from 'react';
import { View } from 'react-native';
import { CASE_TEXT_MAX, SEARCH_MIN } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';
import { holdSecureWindow } from '../files/secure';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import { actedText, word } from '../work/says';
import { Choices, Field, styles } from '../work/ui';
import { useLoaded } from '../work/useLoaded';
import type { CasesController } from './controller';

const pick = (name: Record<string, string>, language: Language) => name[language] ?? name.en ?? '';
type About = 'manager' | 'other' | 'none';

export function CasesScreen({ controller }: { controller: CasesController }) {
  const { t, language } = useLook();
  useEffect(() => holdSecureWindow(), []);
  const { value, reload } = useLoaded(() => controller.raised(), [controller]);
  const [raising, setRaising] = useState(false);
  const [done, setDone] = useState<string | null>(null);
  return (
    <View style={styles.gap}>
      {done !== null ? <Card title={t('cs.done')}><Body>{t('cs.done.number', { number: done })}</Body></Card> : null}
      {raising
        ? <Raise controller={controller} onClose={() => setRaising(false)} onSent={(no) => { setRaising(false); setDone(no); reload(); }} onUnknown={reload} />
        : <Card title={t('cs.raise')}><Body muted>{t('cs.intro')}</Body><Button label={t('cs.raise.open')} onPress={() => { setDone(null); setRaising(true); }} /></Card>}
      <Card title={t('cs.mine')}>
        {value === null ? <Body muted>{t('cs.loading')}</Body> : value.kind !== 'server' ? <Body>{t(value.kind === 'offline' ? 'cs.needs_connection' : 'cs.reason.generic')}</Body>
          : value.value.length === 0 ? <Body muted>{t('cs.none')}</Body> : value.value.map((c) => (
            <View key={c.id} style={styles.item} accessible>
              <Body>{`${c.caseNo} · ${pick(c.kind, language)}`}</Body>
              <Body muted>{`${formatDay(language, c.openedAt.slice(0, 10))}${pick(c.stage, language) ? ` · ${pick(c.stage, language)}` : ''}`}</Body>
              <Chip label={word(t, 'cs.status', c.status)} tone={['decided', 'closed'].includes(c.status) ? 'ok' : 'wait'} />
            </View>
          ))}
      </Card>
    </View>
  );
}

function Raise({ controller, onClose, onSent, onUnknown }: { controller: CasesController; onClose: () => void; onSent: (number: string) => void; onUnknown: () => void }) {
  const { t, language } = useLook();
  const { value } = useLoaded(() => controller.choices(), [controller]);
  const [kindId, setKindId] = useState<string | null>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  const [picked, setPicked] = useState<About | null>(null);
  const [other, setOther] = useState<{ id: string; name: string } | null>(null);
  const [text, setText] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const choices = value?.kind === 'server' ? value.value : null;
  const kind = choices?.kinds.find((k) => k.id === kindId);
  const own = kind ? (choices?.employments ?? []).filter((e) => e.companyId === kind.companyId) : [];
  const employment = own.find((e) => e.id === chosen) ?? own[0];
  const manager = useLoaded(() => (employment ? controller.manager(employment.id) : Promise.resolve(null)), [controller, employment?.id]);
  const boss = manager.value?.kind === 'server' ? manager.value.value : null;
  // "My line manager" stands only while the manager is known: after a change of kind the person chooses again, so nothing goes without them.
  const about = picked === 'manager' && !boss ? null : picked;
  const respondent = about === 'manager' ? boss?.id : about === 'other' ? other?.id : undefined;
  const ready = kind && employment && about !== null && text.trim() !== '';
  const send = async () => {
    if (!kind || !employment) return;
    setBusy(true);
    try {
      const out = await controller.raise({ typeId: kind.id, employmentId: employment.id, respondentId: respondent ?? null, text });
      if (out.kind === 'done') { setText(''); onSent(out.value); return; }
      setMessage(actedText(t, 'cs', out, 'cs.no_answer'));
      if (out.kind === 'offline') onUnknown(); // it may have arrived: the list below tells
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('cs.raise')}>
      <Body muted>{t('cs.raise.body')}</Body>
      {value === null ? <Body muted>{t('cs.loading')}</Body> : !choices ? <Body>{t(value.kind === 'offline' ? 'cs.needs_connection' : 'cs.reason.generic')}</Body>
        : choices.kinds.length === 0 ? <Body>{t('cs.no_kinds')}</Body> : <Choices value={kindId} options={choices.kinds.map((k) => ({ code: k.id, label: pick(k.name, language) }))} onPick={setKindId} />}
      {own.length > 1 ? <Choices value={employment?.id ?? null} options={own.map((e) => ({ code: e.id, label: e.employeeNo }))} onPick={setChosen} /> : null}
      {employment ? (
        <>
          <Body>{t('cs.about')}</Body>
          <Choices<About> value={about} onPick={setPicked}
            options={[...(boss ? [{ code: 'manager' as const, label: t('cs.about.manager', { name: boss.name }) }] : []), { code: 'other', label: t('cs.about.other') }, { code: 'none', label: t('cs.about.none') }]} />
          {about === 'other' ? <Person controller={controller} chosen={other} onChoose={setOther} /> : null}
          {about === 'other' && !other ? <Body>{t('cs.nobody_kept_out')}</Body> : null}
          {kind?.lineManagerSees && about !== null && about !== 'manager' ? <Body>{t('cs.manager_sees')}</Body> : null}
          <Field label={t('cs.text')} value={text} onChange={setText} multiline maxLength={CASE_TEXT_MAX} confidential />
        </>
      ) : null}
      {ready ? <Button label={t('cs.send')} busy={busy} onPress={() => void send()} /> : null}
      <Button label={t('cs.cancel')} secondary onPress={onClose} />
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

/** Finds a colleague by name; when the company's directory is closed the person writes the name in the text instead. */
function Person({ controller, chosen, onChoose }: { controller: CasesController; chosen: { id: string; name: string } | null; onChoose: (p: { id: string; name: string } | null) => void }) {
  const { t } = useLook();
  const [term, setTerm] = useState('');
  const [asked, setAsked] = useState('');
  const { value } = useLoaded(() => (asked.length >= SEARCH_MIN ? controller.colleagues(asked) : Promise.resolve(null)), [controller, asked]);
  if (chosen) return <Button label={t('cs.person.change', { name: chosen.name })} secondary onPress={() => onChoose(null)} />;
  const people = value?.kind === 'server' ? value.value : [];
  return (
    <View style={styles.gap}>
      <Field label={t('cs.person')} value={term} onChange={setTerm} onSubmit={() => setAsked(term.trim())} confidential />
      <Button label={t('cs.person.find')} secondary onPress={() => setAsked(term.trim())} />
      {value !== null && value.kind !== 'server' ? <Body>{t(value.kind === 'offline' ? 'cs.needs_connection' : 'cs.reason.generic')}</Body> : null}
      {value?.kind === 'server' && people.length === 0 ? <Body>{t('cs.person.none')}</Body> : null}
      {people.map((p) => ({ id: p.id, name: p.name ?? p.employeeNo ?? '', detail: p.title })).filter((p) => p.name !== '')
        .map((p) => <Button key={p.id} label={p.detail ? `${p.name} · ${p.detail}` : p.name} secondary onPress={() => onChoose(p)} />)}
    </View>
  );
}
