// The documents and letters screens of the app (slice S1.68c Build items 16 and 17; FR-HRM-MOB-70 to -73, DOC-01 to -05, MUX-05, MUX-08, MSEC-10). They show what the controller and the server say:
// the person's own documents with their status, the ones HR asked for, handing a file in (camera or file), the issued letters opened in the in-app viewer, asking for a letter or certificate, and
// what the person kept on the device. A sensitive file opens in a secure window; keeping and handing on follow the company's setting and the document's class, shown only when allowed. All text
// from the catalogues (English and Urdu), logical layout only, status as text plus a mark. A refusal is shown in plain words, never as a code.
import { useCallback, useEffect, useState } from 'react';
import { StyleSheet, View } from 'react-native';
import { documentChip, documentReasonCode, letterChip, letterIsReadable, needsAction } from '@erp/mobile-api-client';
import type { DocumentType, KeptFile, LetterEntry, VaultEntry } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, Row, colours, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { FileViewer } from '../files/viewer';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';
import type { Loaded } from '../leave/controller';
import { textOf } from '../leave/screens';
import { ProofForm } from '../work/proof';
import { STEP_UP } from '../work/base';
import type { DocumentsController, Opened, Shelf, SubjectRef } from './controller';

type Tab = 'documents' | 'letters' | 'device';
type View_ = { kind: 'list' } | { kind: 'open'; subject: SubjectRef } | { kind: 'kept'; item: KeptFile } | { kind: 'handin'; entry: VaultEntry } | { kind: 'new' };

const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;
const reasonText = (t: Translate, code: string | null) => textOf(t, `dc.reason.${documentReasonCode(code)}`, 'dc.reason.generic');

function useInput() {
  const { themeName } = useLook();
  const c = colours(themeName);
  return [styles.input, { borderColor: c.colorBorder, color: c.colorText }];
}

export function DocumentsScreen({ controller, proof, initial = null }: { controller: DocumentsController; proof: ProofController; initial?: string | null }) {
  const { t } = useLook();
  const [tab, setTab] = useState<Tab>(initial === 'letters' ? 'letters' : 'documents');
  const [view, setView] = useState<View_>({ kind: 'list' });
  const [notice, setNotice] = useState<string | null>(null);
  const [shelf, setShelf] = useState<Loaded<Shelf> | null>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    void controller.shelf().then(async (s) => {
      // With no connection what was kept on the device is still there to open.
      if (live) setShelf(s);
    });
    return () => { live = false; };
  }, [controller, tick]);
  const reload = () => setTick((n) => n + 1);
  const tabs: [Tab, MessageKey][] = [['documents', 'dc.tab.documents'], ['letters', 'dc.tab.letters'], ['device', 'dc.tab.device']];
  if (view.kind === 'open') return <OpenScreen controller={controller} subject={view.subject} policy={shelf?.kind === 'server' ? shelf.value.policy : { documentsCacheAllowed: false, downloadAllowedTypes: [] }} onBack={() => { setView({ kind: 'list' }); reload(); }} />;
  if (view.kind === 'kept') return <KeptScreen controller={controller} item={view.item} onBack={() => setView({ kind: 'list' })} />;
  if (view.kind === 'handin' || view.kind === 'new') {
    return <HandInScreen controller={controller} proof={proof} entry={view.kind === 'handin' ? view.entry : null} types={shelf?.kind === 'server' ? shelf.value.types : []} onDone={(text) => { setNotice(text); setView({ kind: 'list' }); reload(); }} onBack={() => { setView({ kind: 'list' }); reload(); }} />;
  }
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([code, label]) => <Button key={code} label={t(label)} secondary={tab !== code} role="tab" selected={tab === code} onPress={() => { setNotice(null); setTab(code); }} />)}
      </View>
      {notice ? <Body>{notice}</Body> : null}
      {tab === 'device' ? <DeviceTab controller={controller} onOpen={(item) => setView({ kind: 'kept', item })} onChanged={reload} /> : (
        !shelf || shelf.kind !== 'server' ? <ShelfState shelf={shelf} onRetry={reload} onDevice={() => setTab('device')} />
          : tab === 'documents' ? <DocumentsTab shelf={shelf.value} onOpen={(entry) => setView({ kind: 'open', subject: { source: 'document', entry } })} onHandIn={(entry) => setView({ kind: 'handin', entry })} onNew={() => setView({ kind: 'new' })} />
            : <LettersTab controller={controller} shelf={shelf.value} onOpen={(letter) => setView({ kind: 'open', subject: { source: 'letter', letter } })} onNotice={(text) => { setNotice(text); reload(); }} />
      )}
    </View>
  );
}

function ShelfState({ shelf, onRetry, onDevice }: { shelf: Loaded<Shelf> | null; onRetry: () => void; onDevice: () => void }) {
  const { t } = useLook();
  if (shelf === null) return <Body muted>{t('dc.loading')}</Body>;
  if (shelf.kind === 'offline') {
    return (
      <Card title={t('dc.tab.documents')}>
        <Body muted>{t('dc.needs_connection')}</Body>
        <Button label={t('dc.retry')} secondary onPress={onRetry} />
        <Button label={t('dc.tab.device')} secondary onPress={onDevice} />
      </Card>
    );
  }
  if (shelf.kind === 'error') return <Body>{reasonText(t, shelf.code)}</Body>;
  return null;
}

// ------------------------------------------------------------------ documents (item 16)
function DocumentsTab({ shelf, onOpen, onHandIn, onNew }: { shelf: Shelf; onOpen: (e: VaultEntry) => void; onHandIn: (e: VaultEntry) => void; onNew: () => void }) {
  const { t, language } = useLook();
  const waiting = shelf.entries.filter(needsAction);
  return (
    <View style={styles.gap}>
      {waiting.length > 0 ? <Card title={t('dc.waiting.title', { count: waiting.length })}>{waiting.map((e) => <Entry key={e.id} entry={e} language={language} onOpen={onOpen} onHandIn={onHandIn} />)}</Card> : null}
      <Card title={t('dc.mine.title')}>
        {shelf.entries.filter((e) => !needsAction(e)).length === 0 ? <Body muted>{t('dc.mine.empty')}</Body> : shelf.entries.filter((e) => !needsAction(e)).map((e) => <Entry key={e.id} entry={e} language={language} onOpen={onOpen} onHandIn={onHandIn} />)}
        {shelf.types.length > 0 ? <Button label={t('dc.new.button')} secondary onPress={onNew} /> : null}
      </Card>
    </View>
  );
}

function Entry({ entry, language, onOpen, onHandIn }: { entry: VaultEntry; language: Language; onOpen: (e: VaultEntry) => void; onHandIn: (e: VaultEntry) => void }) {
  const { t } = useLook();
  const chip = documentChip(entry);
  return (
    <View style={styles.listRow}>
      <Body>{entry.title ?? nameOf(entry.typeLabel, language, entry.documentType)}</Body>
      <Body muted>{nameOf(entry.typeLabel, language, entry.documentType)}</Body>
      <Chip label={textOf(t, `dc.chip.${chip.code}`, 'dc.chip.other')} tone={chip.tone} />
      {entry.requestedDueDate && entry.status === 'requested' ? <Body muted>{t('dc.due', { date: formatDay(language, entry.requestedDueDate) })}</Body> : null}
      {entry.expiryDate ? <Body muted>{t('dc.expires', { date: formatDay(language, entry.expiryDate) })}</Body> : null}
      {entry.requestNote ? <Body>{entry.requestNote}</Body> : null}
      {entry.status === 'rejected' && entry.rejectedReason ? <Body>{t('dc.rejected_reason', { reason: entry.rejectedReason })}</Body> : null}
      <Row>
        {needsAction(entry) ? <Button label={t('dc.handin.button')} onPress={() => onHandIn(entry)} /> : null}
        {entry.fileId && entry.status !== 'requested' ? <Button label={t('dc.open')} secondary onPress={() => onOpen(entry)} /> : null}
      </Row>
    </View>
  );
}

// ------------------------------------------------------------------ handing a document in
function HandInScreen({ controller, proof, entry, types, onDone, onBack }: { controller: DocumentsController; proof: ProofController; entry: VaultEntry | null; types: DocumentType[]; onDone: (text: string) => void; onBack: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [current, setCurrent] = useState<VaultEntry | null>(entry);
  const [typeCode, setTypeCode] = useState(entry?.documentType ?? '');
  const [title, setTitle] = useState(entry?.title ?? '');
  const [issue, setIssue] = useState(entry?.issueDate ?? '');
  const [expiry, setExpiry] = useState(entry?.expiryDate ?? '');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const type = types.find((x) => x.code === typeCode) ?? null;
  const input = () => ({ documentType: typeCode, title, issueDate: issue || null, expiryDate: expiry || null });
  const gapText = (gap: string) => textOf(t, `dc.gap.${gap}`, 'dc.reason.generic');
  const start = async () => {
    setBusy(true);
    setMessage(null);
    try {
      const out = await controller.startDocument(input(), type);
      if (out.kind === 'started') setCurrent(out.entry);
      else if (out.kind === 'gaps') setMessage(gapText(out.gaps[0] as string));
      else if (out.kind === 'offline') setMessage(t('dc.needs_connection'));
      else setMessage(reasonText(t, out.code));
    } finally { setBusy(false); }
  };
  const handIn = async () => {
    if (!current) return;
    setBusy(true);
    setMessage(null);
    try {
      const out = await controller.handIn(current, input(), type);
      if (out.kind === 'done') onDone(t('dc.handin.done'));
      else if (out.kind === 'gaps') setMessage(gapText(out.gaps[0] as string));
      else if (out.kind === 'offline') setMessage(t('dc.needs_connection'));
      else setMessage(reasonText(t, out.code));
    } finally { setBusy(false); }
  };
  return (
    <View style={styles.gap}>
      <Card title={t(entry ? 'dc.handin.title' : 'dc.new.title')}>
        {entry ? <Body>{nameOf(entry.typeLabel, language, entry.documentType)}</Body> : (
          <View accessibilityRole="tablist" accessibilityLabel={t('dc.field.type')} style={styles.row}>
            {types.map((x) => <Button key={x.code} label={nameOf(x.label, language, x.code)} secondary={x.code !== typeCode} role="tab" selected={x.code === typeCode} onPress={() => { if (!current) setTypeCode(x.code); }} />)}
          </View>
        )}
        <TextInput accessibilityLabel={t('dc.field.title')} placeholder={t('dc.field.title')} value={title} onChangeText={setTitle} maxLength={200} style={inputStyle} />
        <TextInput accessibilityLabel={t('dc.field.issue')} placeholder={t('dc.field.issue')} value={issue} onChangeText={setIssue} autoCapitalize="none" keyboardType="numbers-and-punctuation" style={inputStyle} />
        {type?.expires || entry?.expiryDate !== undefined ? <TextInput accessibilityLabel={t('dc.field.expiry')} placeholder={t('dc.field.expiry')} value={expiry} onChangeText={setExpiry} autoCapitalize="none" keyboardType="numbers-and-punctuation" style={inputStyle} /> : null}
        {!current ? <Button label={t('dc.new.start')} busy={busy} onPress={() => void start()} /> : null}
        {message ? <Body>{message}</Body> : null}
      </Card>
      {current ? (
        <>
          <ProofSection proof={proof} ownerType={controller.ownerType} ownerId={current.id} canAdd sensitive />
          <Button label={t('dc.handin.send')} busy={busy} onPress={() => void handIn()} />
        </>
      ) : null}
      <Button label={t('dc.back')} secondary onPress={onBack} />
    </View>
  );
}

// ------------------------------------------------------------------ opening a file (item 16)
function OpenScreen({ controller, subject, policy, onBack }: { controller: DocumentsController; subject: SubjectRef; policy: Shelf['policy']; onBack: () => void }) {
  const { t } = useLook();
  const [state, setState] = useState<Loaded<Opened> | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [keptNow, setKeptNow] = useState(false);
  const [proven, setProven] = useState(0);
  const id = subject.source === 'document' ? subject.entry.id : subject.letter.id;
  useEffect(() => {
    let live = true;
    void controller.open(subject).then((o) => { if (live) setState(o); });
    void controller.keptOnDevice().then((k) => { if (live) setKeptNow(k.some((x) => x.id === id)); });
    return () => { live = false; };
  }, [controller, subject, id, proven]);
  const opened = state?.kind === 'server' ? state.value : null;
  const keep = async () => {
    if (!opened) return;
    const out = await controller.keep(policy, subject, opened);
    setMessage(t(`dc.keep.${out}` as MessageKey));
    if (out === 'kept') setKeptNow(true);
  };
  const share = async () => {
    if (!opened) return;
    const out = await controller.handOn(policy, subject, opened);
    setMessage(out === 'shared' ? null : t('dc.share.failed'));
  };
  if (state?.kind === 'error' && state.code === STEP_UP) { // a letter that states the salary opens like the pay screens: after the password (S1.76b, R-2318)
    return (
      <View style={styles.gap}>
        <ProofForm words="py" send={(proof) => controller.prove(proof)} onProved={() => { setState(null); setProven((n) => n + 1); }} reason={(code) => reasonText(t, code)} />
        <Button label={t('dc.back')} secondary onPress={onBack} />
      </View>
    );
  }
  return (
    <View style={styles.gap}>
      <Card title={t(opened?.secure ? 'dc.view.secure_title' : 'dc.view.title')}>
        {state === null ? <Body muted>{t('dc.loading')}</Body>
          : state.kind === 'offline' ? <Body muted>{t('dc.needs_connection')}</Body>
            : state.kind === 'error' ? <Body>{reasonText(t, state.code)}</Body>
              : <FileViewer bytes={state.value.bytes} kind={state.value.kind} secure={state.value.secure} />}
        {opened?.secure ? <Body muted>{t('dc.view.secure_note')}</Body> : null}
        {opened?.fromDevice ? <Body muted>{t('dc.view.from_device')}</Body> : null}
      </Card>
      {opened && controller.mayKeep(policy, subject) && !keptNow ? <Button label={t('dc.keep.button')} secondary onPress={() => void keep()} /> : null}
      {opened && keptNow ? <Button label={t('dc.keep.remove')} secondary onPress={() => void controller.unkeep(id).then(() => setKeptNow(false))} /> : null}
      {opened && controller.mayHandOn(policy, subject, opened.kind) ? <Button label={t('dc.share.button')} secondary onPress={() => void share()} /> : null}
      {message ? <Body>{message}</Body> : null}
      <Button label={t('dc.back')} secondary onPress={onBack} />
    </View>
  );
}

function KeptScreen({ controller, item, onBack }: { controller: DocumentsController; item: KeptFile; onBack: () => void }) {
  const [state, setState] = useState<Loaded<Opened> | null>(null);
  const { t } = useLook();
  useEffect(() => {
    let live = true;
    // A kept file is never sensitive (it is refused at keeping), so it is shown without the secure window; its class is checked again by `open` through the stored copy.
    const subject: SubjectRef = item.kind === 'document'
      ? { source: 'document', entry: { id: item.id, documentType: '', typeLabel: {}, category: '', fieldClass: 'public', status: 'verified', title: item.title, issueDate: null, expiryDate: null, requestedDueDate: null, requestNote: null, rejectedReason: null, fileId: null, overdue: false, expiresInDays: null, rowVersion: 0 } }
      : { source: 'letter', letter: { id: item.id, letterType: '', typeLabel: {}, letterNo: item.title, status: 'issued', language: null, containsSalary: false, issuedAt: null, acknowledgedAt: null, rowVersion: 0 } };
    void controller.open(subject).then((o) => { if (live) setState(o); });
    return () => { live = false; };
  }, [controller, item]);
  return (
    <View style={styles.gap}>
      <Card title={item.title || item.fileName}>
        {state === null ? <Body muted>{t('dc.loading')}</Body> : state.kind !== 'server' ? <Body>{t('dc.kept.unreadable')}</Body> : <FileViewer bytes={state.value.bytes} kind={state.value.kind} secure={state.value.secure} />}
      </Card>
      <Button label={t('dc.back')} secondary onPress={onBack} />
    </View>
  );
}

// ------------------------------------------------------------------ letters (items 16 and 17)
function LettersTab({ controller, shelf, onOpen, onNotice }: { controller: DocumentsController; shelf: Shelf; onOpen: (l: LetterEntry) => void; onNotice: (text: string) => void }) {
  const { t, language } = useLook();
  const [busy, setBusy] = useState(false);
  const ask = async (code: string) => {
    setBusy(true);
    try {
      const out = await controller.askForLetter(code);
      onNotice(out.kind === 'done' ? t(out.letter.status === 'issued' ? 'dc.letter.issued_now' : 'dc.letter.asked') : out.kind === 'offline' ? t('dc.needs_connection') : reasonText(t, out.code));
    } finally { setBusy(false); }
  };
  const acknowledge = async (l: LetterEntry) => {
    const out = await controller.acknowledge(l);
    onNotice(out.kind === 'done' ? t('dc.letter.acknowledged') : out.kind === 'offline' ? t('dc.needs_connection') : reasonText(t, out.code));
  };
  return (
    <View style={styles.gap}>
      <Card title={t('dc.letters.title')}>
        {shelf.letters.length === 0 ? <Body muted>{t('dc.letters.empty')}</Body> : shelf.letters.map((l) => {
          const chip = letterChip(l.status);
          return (
            <View key={l.id} style={styles.listRow}>
              <Body>{nameOf(l.typeLabel, language, l.letterType)}</Body>
              {l.letterNo ? <Body muted>{l.letterNo}</Body> : null}
              <Chip label={textOf(t, `dc.letter.chip.${chip.code}`, 'dc.chip.other')} tone={chip.tone} />
              {l.issuedAt ? <Body muted>{formatDay(language, l.issuedAt.slice(0, 10))}</Body> : null}
              <Row>
                {letterIsReadable(l.status) ? <Button label={t('dc.open')} secondary onPress={() => onOpen(l)} /> : null}
                {l.status === 'issued' ? <Button label={t('dc.letter.acknowledge')} secondary onPress={() => void acknowledge(l)} /> : null}
              </Row>
            </View>
          );
        })}
      </Card>
      {shelf.letterTypes.length > 0 ? (
        <Card title={t('dc.letters.ask')}>
          <Body muted>{t('dc.letters.ask_note')}</Body>
          <Row>{shelf.letterTypes.map((x) => <Button key={x.code} label={nameOf(x.label, language, x.code)} secondary busy={busy} onPress={() => void ask(x.code)} />)}</Row>
        </Card>
      ) : null}
    </View>
  );
}

// ------------------------------------------------------------------ kept on the device (MOB-72)
function DeviceTab({ controller, onOpen, onChanged }: { controller: DocumentsController; onOpen: (k: KeptFile) => void; onChanged: () => void }) {
  const { t, language } = useLook();
  const [items, setItems] = useState<KeptFile[] | null>(null);
  const refresh = useCallback(async () => setItems(await controller.keptOnDevice()), [controller]);
  useEffect(() => { void refresh(); }, [refresh]);
  return (
    <Card title={t('dc.device.title')}>
      <Body muted>{t('dc.device.note')}</Body>
      {items === null ? <Body muted>{t('dc.loading')}</Body> : items.length === 0 ? <Body muted>{t('dc.device.empty')}</Body> : items.map((k) => (
        <View key={k.id} style={styles.listRow}>
          <Body>{k.title || k.fileName}</Body>
          <Body muted>{formatDay(language, k.savedAt.slice(0, 10))}</Body>
          <Row>
            <Button label={t('dc.open')} secondary onPress={() => onOpen(k)} />
            <Button label={t('dc.keep.remove')} secondary danger onPress={() => void controller.unkeep(k.id).then(async () => { await refresh(); onChanged(); })} />
          </Row>
        </View>
      ))}
    </Card>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space2 },
  input: { borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, padding: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
});
