// The profile screens of the app (slice S1.68c Build items 12 to 15; FR-HRM-MOB-60 to -63, EMP-08, SSP-04, OFF-01, MUX-05, MUX-08, MSEC-11, FR-XM-32). They show what the controller and the
// server say: the person's profile in sections, their own payment accounts masked with a reveal that needs a fresh proof and hides itself, the change form of each kind with the drafts kept on
// the phone, the requests with their status chips, and the profile photo. All text from the catalogues (English and Urdu), logical layout only, status as text plus a mark, large touch
// targets. A refusal is shown in plain words, never as a code; nothing sensitive is written to a log or copied to the clipboard.
import { useCallback, useEffect, useState } from 'react';
import { Image, StyleSheet, View } from 'react-native';
import { changeChip, profileReasonCode, toBase64 } from '@erp/mobile-api-client';
import type { BankAccount, ChangeInput, ChangeKind, ChangeRow, ChangeRules, PhotoProblem, ProfileSummary } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { Body, Button, Card, Chip, Row, colours, useLook, TextInput } from '../shell/ui';
import type { Translate } from '../shell/ui';
import type { PickedFile } from '../files/port';
import type { Loaded } from '../leave/controller';
import { textOf } from '../leave/screens';
import type { PhotoOutcome, ProfileController, ProfileData, RevealOutcome, SendOutcome } from './controller';
import { ProofSection } from '../files/ProofSection';
import type { ProofController } from '../files/proof';

type Section = 'overview' | 'bank' | 'requests';
type Form = { kind: ChangeKind; entityId: string | null; initial: Record<string, unknown>; draftId: string | null; again?: { id: string; rowVersion: number } } | { kind: 'photo' };

/** The kinds that normally carry a proof (R-900). */
const PROOF_KINDS = ['address', 'dependent', 'marital_status'];

const textFor = textOf;

const nameOf = (name: Record<string, string>, language: Language, fallback: string) => name[language] ?? name.en ?? Object.values(name)[0] ?? fallback;

export function ProfileScreen({ controller, proof }: { controller: ProfileController; proof?: ProofController }) {
  const { t } = useLook();
  const [section, setSection] = useState<Section>('overview');
  const [notice, setNotice] = useState<string | null>(null);
  const tabs: [Section, MessageKey][] = [['overview', 'pf.tab.overview'], ['bank', 'pf.tab.bank'], ['requests', 'pf.tab.requests']];
  return (
    <View style={styles.gap}>
      <View accessibilityRole="tablist" style={styles.row}>
        {tabs.map(([code, label]) => <Button key={code} label={t(label)} secondary={section !== code} role="tab" selected={section === code} onPress={() => { setNotice(null); setSection(code); }} />)}
      </View>
      {notice ? <Body>{notice}</Body> : null}
      {section === 'overview' ? <OverviewScreen controller={controller} onNotice={(text, go) => { setNotice(text); if (go) setSection(go); }} /> : section === 'bank' ? <BankScreen controller={controller} /> : <RequestsScreen controller={controller} proof={proof} onNotice={setNotice} />}
    </View>
  );
}

function useLoaded<T>(load: () => Promise<Loaded<T>>, deps: readonly unknown[]): { state: Loaded<T> | null; reload: () => void } {
  const [state, setState] = useState<Loaded<T> | null>(null);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    setState(null);
    void load().then((v) => { if (live) setState(v); });
    return () => { live = false; };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [...deps, tick]);
  return { state, reload: () => setTick((n) => n + 1) };
}

const reasonText = (t: Translate, code: string | null) => textFor(t, `pf.reason.${profileReasonCode(code)}`, 'pf.reason.generic');

function LoadState({ state, onRetry }: { state: Loaded<unknown> | null; onRetry: () => void }) {
  const { t } = useLook();
  if (state === null) return <Body muted>{t('pf.loading')}</Body>;
  if (state.kind === 'offline') {
    return (
      <Card title={t('pf.tab.overview')}>
        <Body muted>{t('pf.needs_connection')}</Body>
        <Button label={t('pf.retry')} secondary onPress={onRetry} />
      </Card>
    );
  }
  if (state.kind === 'error') return <Body>{reasonText(t, state.code)}</Body>;
  return null;
}

function useInput() {
  const { themeName } = useLook();
  const c = colours(themeName);
  return [styles.input, { borderColor: c.colorBorder, color: c.colorText }];
}

// ------------------------------------------------------------------ overview (item 12)
function OverviewScreen({ controller, onNotice }: { controller: ProfileController; onNotice: (text: string | null, go?: Section) => void }) {
  const { t, language } = useLook();
  const [form, setForm] = useState<Form | null>(null);
  const { state, reload } = useLoaded(() => controller.load(), [controller]);
  if (form) {
    return form.kind === 'photo' ? (
      <PhotoForm controller={controller} summary={state?.kind === 'server' ? state.value.summary : null} onDone={(text) => { setForm(null); onNotice(text, 'requests'); }} onCancel={() => setForm(null)} />
    ) : (
      <ChangeForm controller={controller} form={form} rules={state?.kind === 'server' ? state.value.rules : null} onDone={(text) => { setForm(null); onNotice(text, 'requests'); }} onCancel={() => setForm(null)} />
    );
  }
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  return <ProfileCards controller={controller} data={state.value} language={language} onChange={(kind, entityId, initial) => setForm({ kind, entityId, initial, draftId: null })} onPhoto={() => setForm({ kind: 'photo' })} t={t} />;
}

function Pair({ label, value }: { label: string; value: string | null | undefined }) {
  const { t } = useLook();
  return <Body>{`${label}: ${value && value.length > 0 ? value : t('pf.none')}`}</Body>;
}

function ProfileCards({ controller, data, language, onChange, onPhoto, t }: { controller: ProfileController; data: ProfileData; language: Language; onChange: (kind: ChangeKind, entityId: string | null, initial: Record<string, unknown>) => void; onPhoto: () => void; t: Translate }) {
  const { profile, summary, rules } = data;
  const mode = (kind: string) => rules?.kinds.find((k) => k.kind === kind)?.mode ?? 'not_allowed';
  const changeable = (kind: ChangeKind) => mode(kind) !== 'not_allowed';
  const p = profile.person;
  const fullName = [p.firstName, p.middleName, p.lastName].filter(Boolean).join(' ');
  const job = summary.job;
  const gender = p.gender ? textFor(t, `pf.gender.${p.gender}`, 'pf.none') : null;
  const marital = p.maritalStatus ? (rules?.maritalStatuses.find((m) => m.code === p.maritalStatus)?.name ? nameOf(rules.maritalStatuses.find((m) => m.code === p.maritalStatus)?.name ?? {}, language, p.maritalStatus) : p.maritalStatus) : null;
  const emergency = profile.relations.filter((r) => r.isEmergencyContact);
  const dependents = profile.relations.filter((r) => r.isDependent);
  const relationName = (code: string) => nameOf(rules?.relations.find((r) => r.code === code)?.name ?? {}, language, code);
  return (
    <View style={styles.gap}>
      <PhotoCard controller={controller} summary={summary} name={fullName} onPhoto={onPhoto} />
      <Card title={fullName || t('pf.tab.overview')}>
        <Pair label={t('pf.f.employee_no')} value={profile.employeeNo} />
        <Pair label={t('pf.f.local_name')} value={p.nameLocal} />
        <Pair label={t('pf.f.gender')} value={gender} />
        <Pair label={t('pf.f.dob')} value={p.dateOfBirth ? formatDay(language, p.dateOfBirth) : null} />
        <Pair label={t('pf.f.marital')} value={marital} />
        <Pair label={t('pf.f.nationality')} value={p.nationalityCode} />
        {changeable('marital_status') ? <Button label={t('pf.change.marital_status')} secondary onPress={() => onChange('marital_status', null, { maritalStatus: p.maritalStatus ?? '' })} /> : null}
      </Card>
      <Card title={t('pf.sec.job')}>
        {job ? (
          <>
            <Pair label={t('pf.f.title')} value={job.title} />
            <Pair label={t('pf.f.position')} value={job.position?.title ?? null} />
            <Pair label={t('pf.f.grade')} value={job.grade ? nameOf(job.grade.name, language, job.grade.code) : null} />
            <Pair label={t('pf.f.unit')} value={job.orgUnit ? nameOf(job.orgUnit.name, language, job.orgUnit.code) : null} />
            <Pair label={t('pf.f.manager')} value={job.manager?.name ?? null} />
            <Pair label={t('pf.f.branch')} value={job.branch ? nameOf(job.branch.name, language, job.branch.code) : null} />
            <Pair label={t('pf.f.location')} value={job.location ? nameOf(job.location.name, language, job.location.code) : null} />
          </>
        ) : <Body muted>{t('pf.none')}</Body>}
        <Pair label={t('pf.f.status')} value={textFor(t, `pf.status.${profile.status}`, 'pf.none')} />
        <Pair label={t('pf.f.joined')} value={profile.joiningDate ? formatDay(language, profile.joiningDate) : null} />
        <Body muted>{t('pf.job_note')}</Body>
      </Card>
      <Card title={t('pf.sec.contacts')}>
        {profile.contacts.length === 0 ? <Body muted>{t('pf.none')}</Body> : profile.contacts.map((c) => (
          <View key={c.id} style={styles.listRow}>
            <Body>{`${textFor(t, `pf.contact.${c.kind}`, 'pf.contact.other')}: ${c.value}${c.isPrimary ? ` (${t('pf.primary')})` : ''}`}</Body>
            {changeable('contact') && rules?.contactKinds.includes(c.kind) ? <Button label={t('pf.change.edit')} secondary onPress={() => onChange('contact', c.id, { kind: c.kind, value: c.value, isPrimary: c.isPrimary })} /> : null}
          </View>
        ))}
        {changeable('contact') ? <Button label={t('pf.change.add_contact')} secondary onPress={() => onChange('contact', null, { kind: rules?.contactKinds[0] ?? 'mobile', value: '' })} /> : null}
      </Card>
      <Card title={t('pf.sec.addresses')}>
        {profile.addresses.length === 0 ? <Body muted>{t('pf.none')}</Body> : profile.addresses.map((a) => <Body key={a.id}>{`${textFor(t, `pf.address.${a.kind}`, 'pf.address.other')}: ${Object.values(a.address).filter(Boolean).join(', ')}`}</Body>)}
        {changeable('address') ? <Button label={t('pf.change.address')} secondary onPress={() => onChange('address', null, { kind: rules?.addressKinds[0] ?? 'current', address: {} })} /> : null}
      </Card>
      <Card title={t('pf.sec.emergency')}>
        {emergency.length === 0 ? <Body muted>{t('pf.none')}</Body> : emergency.map((r) => (
          <View key={r.id} style={styles.listRow}>
            <Body>{`${r.fullName} (${relationName(r.relation)})${r.phone ? `, ${r.phone}` : ''}`}</Body>
            {changeable('emergency_contact') ? <Button label={t('pf.change.edit')} secondary onPress={() => onChange('emergency_contact', r.id, { relation: r.relation, fullName: r.fullName, phone: r.phone ?? '' })} /> : null}
          </View>
        ))}
        {changeable('emergency_contact') ? <Button label={t('pf.change.add_emergency')} secondary onPress={() => onChange('emergency_contact', null, { relation: rules?.relations[0]?.code ?? '', fullName: '', phone: '' })} /> : null}
      </Card>
      <Card title={t('pf.sec.dependents')}>
        {dependents.length === 0 ? <Body muted>{t('pf.none')}</Body> : dependents.map((r) => <Body key={r.id}>{`${r.fullName} (${relationName(r.relation)})${r.dateOfBirth ? `, ${formatDay(language, r.dateOfBirth)}` : ''}`}</Body>)}
        {changeable('dependent') ? <Button label={t('pf.change.add_dependent')} secondary onPress={() => onChange('dependent', null, { relation: rules?.relations[0]?.code ?? '', fullName: '', phone: '' })} /> : null}
      </Card>
      <Card title={t('pf.sec.ids')}>
        {profile.identifiers.length === 0 ? <Body muted>{t('pf.none')}</Body> : profile.identifiers.map((i) => <Body key={i.id}>{`${i.kind.toUpperCase()}: ${i.last4 ? `••••${i.last4}` : t('pf.masked')}`}</Body>)}
        <Body muted>{t('pf.ids_note')}</Body>
      </Card>
      <Card title={t('pf.sec.qualifications')}>
        {summary.qualifications.length === 0 ? <Body muted>{t('pf.none')}</Body> : summary.qualifications.map((q) => (
          <View key={q.id} style={styles.listRow}>
            <Body>{`${textFor(t, `pf.qual.${q.kind}`, 'pf.qual.other')}: ${q.title}`}</Body>
            {q.institution ? <Body muted>{q.institution}</Body> : null}
          </View>
        ))}
      </Card>
      <Card title={t('pf.sec.documents')}>
        <Body muted>{t('pf.documents_note')}</Body>
      </Card>
    </View>
  );
}

// ------------------------------------------------------------------ the photo (item 15)
function PhotoCard({ controller, summary, name, onPhoto }: { controller: ProfileController; summary: ProfileSummary; name: string; onPhoto: () => void }) {
  const { t } = useLook();
  const [bytes, setBytes] = useState<Uint8Array | null>(null);
  useEffect(() => {
    let live = true;
    void controller.photo(summary.photo.fileId).then((b) => { if (live) setBytes(b); });
    return () => { live = false; };
  }, [controller, summary.photo.fileId]);
  return (
    <Card title={t('pf.photo.title')}>
      {bytes ? <Image accessibilityLabel={t('pf.photo.alt', { name })} style={styles.photo} source={{ uri: `data:image/jpeg;base64,${toBase64(bytes)}` }} /> : <Body muted>{summary.photo.fileId ? t('pf.photo.unavailable') : t('pf.photo.none')}</Body>}
      {summary.photo.waiting ? <Chip label={t('pf.photo.waiting')} tone="wait" /> : null}
      <Button label={t('pf.photo.change')} secondary onPress={onPhoto} />
    </Card>
  );
}

const PROBLEM_KEYS: Record<PhotoProblem, MessageKey> = { not_image: 'pf.photo.p.not_image', too_large: 'pf.photo.p.too_large', too_small: 'pf.photo.p.too_small', looks_flat: 'pf.photo.p.looks_flat' };

function PhotoForm({ controller, summary, onDone, onCancel }: { controller: ProfileController; summary: ProfileSummary | null; onDone: (text: string) => void; onCancel: () => void }) {
  const { t } = useLook();
  const [chosen, setChosen] = useState<PickedFile | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const say = (out: PhotoOutcome): void => {
    if (out.kind === 'ready') { setChosen(out.file); setMessage(null); return; }
    setChosen(null);
    if (out.kind === 'problems') setMessage(out.problems.map((p) => t(PROBLEM_KEYS[p])).join(' '));
    else if (out.kind === 'denied') setMessage(t('fl.camera.denied'));
    else if (out.kind === 'too_large') setMessage(t('fl.too_large'));
    else if (out.kind === 'failed') setMessage(t('pf.reason.generic'));
    else setMessage(null);
  };
  const choose = async (source: 'camera' | 'file') => {
    setBusy(true);
    try { say(await controller.choosePhoto(source)); } finally { setBusy(false); }
  };
  const send = async () => {
    if (!chosen || !summary) return;
    setBusy(true);
    try {
      const out = await controller.sendPhoto(summary.photo.personId, chosen);
      if (out.kind === 'sent') onDone(out.status === 'applied' ? t('pf.photo.applied') : t('pf.photo.sent'));
      else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
      else setMessage(t('pf.reason.generic'));
    } finally { setBusy(false); }
  };
  return (
    <Card title={t('pf.photo.title')}>
      <Body muted>{t(summary?.photo.mode === 'direct' ? 'pf.photo.note_direct' : 'pf.photo.note_approval')}</Body>
      <Row>
        <Button label={t('fl.take_photo')} secondary busy={busy} onPress={() => void choose('camera')} />
        <Button label={t('fl.choose_file')} secondary busy={busy} onPress={() => void choose('file')} />
      </Row>
      {chosen ? <Image accessibilityLabel={t('pf.photo.preview')} style={styles.photo} source={{ uri: `data:${chosen.contentType ?? 'image/jpeg'};base64,${toBase64(chosen.bytes)}` }} /> : null}
      {message ? <Body>{message}</Body> : null}
      {chosen ? <Button label={t(summary?.photo.mode === 'direct' ? 'pf.photo.use' : 'pf.photo.send')} busy={busy} onPress={() => void send()} /> : null}
      <Button label={t('pf.cancel')} secondary onPress={onCancel} />
    </Card>
  );
}

// ------------------------------------------------------------------ the change form (item 14)
function ChangeForm({ controller, form, rules, onDone, onCancel }: { controller: ProfileController; form: Exclude<Form, { kind: 'photo' }>; rules: ChangeRules | null; onDone: (text: string) => void; onCancel: () => void }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [values, setValues] = useState<Record<string, string>>(() => Object.fromEntries(Object.entries({ ...form.initial, ...((form.initial.address as Record<string, unknown> | undefined) ?? {}) }).filter(([k, v]) => k !== 'address' && typeof v !== 'object').map(([k, v]) => [k, String(v ?? '')])));
  const [primary, setPrimary] = useState(form.initial.isPrimary === true);
  const [message, setMessage] = useState<string | null>(null);
  const [field, setField] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const set = (k: string, v: string) => { setValues((o) => ({ ...o, [k]: v })); setField(null); };
  const text = (k: string, label: MessageKey, kind: 'default' | 'phone-pad' | 'numbers-and-punctuation' = 'default') => (
    <TextInput key={k} accessibilityLabel={t(label)} placeholder={t(label)} value={values[k] ?? ''} onChangeText={(v) => set(k, v)} keyboardType={kind} autoCapitalize="none" style={[...inputStyle, field === k ? styles.bad : null]} maxLength={200} />
  );
  const choices = (k: string, label: MessageKey, items: { code: string; label: string }[]) => (
    <View key={k} accessibilityRole="tablist" accessibilityLabel={t(label)} style={styles.row}>
      <Body>{t(label)}</Body>
      {items.map((o) => <Button key={o.code} label={o.label} secondary={values[k] !== o.code} role="tab" selected={values[k] === o.code} onPress={() => set(k, o.code)} />)}
    </View>
  );
  const input = (): ChangeInput => {
    const proposed: Record<string, unknown> = {};
    if (form.kind === 'contact') Object.assign(proposed, { kind: values.kind, value: values.value, isPrimary: primary });
    else if (form.kind === 'emergency_contact' || form.kind === 'dependent') Object.assign(proposed, { relation: values.relation, fullName: values.fullName, phone: values.phone, ...(form.kind === 'dependent' ? { dateOfBirth: values.dateOfBirth } : {}) });
    else if (form.kind === 'address') Object.assign(proposed, { kind: values.kind, address: { line1: values.line1, line2: values.line2, city: values.city, postalCode: values.postalCode } });
    else Object.assign(proposed, { maritalStatus: values.maritalStatus });
    return { kind: form.kind, entityId: form.entityId, proposed };
  };
  const mode = rules?.kinds.find((k) => k.kind === form.kind)?.mode ?? 'approval';
  const submit = async () => {
    setBusy(true);
    setMessage(null);
    try {
      const out: SendOutcome = form.again ? await controller.resend(form.again.id, form.again.rowVersion, input()) : await controller.send(input(), form.draftId);
      if (out.kind === 'gaps') { setField(out.gaps[0] ?? null); setMessage(t('pf.gap', { field: textFor(t, `pf.field.${out.gaps[0]}`, 'pf.field.other') })); }
      else if (out.kind === 'sent') onDone(out.status === 'applied' ? t('pf.sent.applied') : t('pf.sent.waiting'));
      else if (out.kind === 'kept_on_phone') onDone(t('pf.kept_on_phone'));
      else if (out.kind === 'refused') { setField(out.field); setMessage(reasonText(t, out.code)); }
      else if (out.kind === 'busy') setMessage(null);
      else setMessage(t('pf.reason.generic'));
    } finally { setBusy(false); }
  };
  const relationItems = (rules?.relations ?? []).map((r) => ({ code: r.code, label: nameOf(r.name, language, r.code) }));
  return (
    <Card title={t(`pf.form.${form.kind}` as MessageKey)}>
      <Body muted>{t(mode === 'direct' ? 'pf.form.note_direct' : 'pf.form.note_approval')}</Body>
      {form.kind === 'contact' ? <>
        {choices('kind', 'pf.field.kind', (rules?.contactKinds ?? ['mobile', 'email']).map((k) => ({ code: k, label: textFor(t, `pf.contact.${k}`, 'pf.contact.other') })))}
        {text('value', 'pf.field.value', 'phone-pad')}
        <Button label={t(primary ? 'pf.primary_on' : 'pf.primary_off')} secondary role="tab" selected={primary} onPress={() => setPrimary((p) => !p)} />
      </> : null}
      {form.kind === 'emergency_contact' || form.kind === 'dependent' ? <>
        {choices('relation', 'pf.field.relation', relationItems)}
        {text('fullName', 'pf.field.fullName')}
        {text('phone', 'pf.field.phone', 'phone-pad')}
        {form.kind === 'dependent' ? text('dateOfBirth', 'pf.field.dateOfBirth', 'numbers-and-punctuation') : null}
      </> : null}
      {form.kind === 'address' ? <>
        {choices('kind', 'pf.field.kind', (rules?.addressKinds ?? ['current', 'permanent']).map((k) => ({ code: k, label: textFor(t, `pf.address.${k}`, 'pf.address.other') })))}
        {text('line1', 'pf.field.line1')}{text('line2', 'pf.field.line2')}{text('city', 'pf.field.city')}{text('postalCode', 'pf.field.postalCode')}
      </> : null}
      {form.kind === 'marital_status' ? choices('maritalStatus', 'pf.field.marital', (rules?.maritalStatuses ?? []).map((m) => ({ code: m.code, label: nameOf(m.name, language, m.code) }))) : null}
      {message ? <Body>{message}</Body> : null}
      <Button label={t('pf.send')} busy={busy} onPress={() => void submit()} />
      <Button label={t('pf.cancel')} secondary onPress={onCancel} />
    </Card>
  );
}

// ------------------------------------------------------------------ own payment accounts (item 13)
function BankScreen({ controller }: { controller: ProfileController }) {
  const { t } = useLook();
  const { state, reload } = useLoaded(() => controller.bank(), [controller]);
  const [seconds, setSeconds] = useState(15);
  useEffect(() => { void controller.load().then((l) => { if (l.kind === 'server') setSeconds(l.value.summary.mobile.bankRevealSeconds); }); }, [controller]);
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  return (
    <View style={styles.gap}>
      <Body muted>{t('pf.bank.note')}</Body>
      {state.value.length === 0 ? <Body muted>{t('pf.bank.empty')}</Body> : state.value.map((a) => <AccountCard key={a.id} controller={controller} account={a} seconds={seconds} />)}
    </View>
  );
}

function AccountCard({ controller, account, seconds }: { controller: ProfileController; account: BankAccount; seconds: number }) {
  const { t, language } = useLook();
  const inputStyle = useInput();
  const [shown, setShown] = useState<{ accountNumber: string | null; iban: string | null } | null>(null);
  const [asking, setAsking] = useState(false);
  const [password, setPassword] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  // The full value hides itself after the company's number of seconds, and when the person leaves the screen: it is never kept in a place the screen does not own (MSEC-11).
  useEffect(() => {
    if (!shown) return undefined;
    const timer = setTimeout(() => setShown(null), seconds * 1000);
    return () => clearTimeout(timer);
  }, [shown, seconds]);
  const say = (out: RevealOutcome) => {
    if (out.kind === 'revealed') { setShown(out.value); setAsking(false); setPassword(''); setMessage(null); }
    else if (out.kind === 'needs_proof') { setAsking(true); setMessage(null); }
    else if (out.kind === 'proof_failed') setMessage(t('pf.reveal.failed'));
    else if (out.kind === 'offline') setMessage(t('pf.needs_connection'));
    else if (out.kind === 'refused') setMessage(reasonText(t, out.code));
  };
  const reveal = useCallback(async (proof?: { password: string }) => {
    setBusy(true);
    try { say(await controller.reveal(account.id, proof)); } finally { setBusy(false); }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [controller, account.id]);
  return (
    <Card title={account.accountTitle ?? t('pf.bank.account')}>
      <Body>{`${textFor(t, `pf.bank.mode.${account.paymentMode}`, 'pf.bank.mode.other')}`}</Body>
      <Body>{shown ? `${shown.iban ?? shown.accountNumber ?? ''}` : `${account.iban ?? account.accountNumber ?? t('pf.masked')}`}</Body>
      {account.validFrom ? <Body muted>{t('pf.bank.since', { date: formatDay(language, account.validFrom) })}</Body> : null}
      {shown ? <Body muted>{t('pf.reveal.hides', { seconds })}</Body> : null}
      {asking ? (
        <View style={styles.gap}>
          <Body>{t('pf.reveal.ask')}</Body>
          <TextInput accessibilityLabel={t('pf.reveal.password')} placeholder={t('pf.reveal.password')} value={password} onChangeText={setPassword} secureTextEntry autoCapitalize="none" autoCorrect={false} style={inputStyle} />
          <Button label={t('pf.reveal.confirm')} busy={busy} onPress={() => void reveal({ password })} />
        </View>
      ) : shown ? <Button label={t('pf.reveal.hide')} secondary onPress={() => setShown(null)} /> : <Button label={t('pf.reveal.show')} secondary busy={busy} onPress={() => void reveal()} />}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ requests and drafts (item 14)
function RequestsScreen({ controller, proof, onNotice }: { controller: ProfileController; proof?: ProofController; onNotice: (text: string | null) => void }) {
  const [filesFor, setFilesFor] = useState<string | null>(null);
  const { t, language } = useLook();
  const { state, reload } = useLoaded(() => controller.load(), [controller]);
  const [drafts, setDrafts] = useState<Awaited<ReturnType<ProfileController['phoneDrafts']>>>([]);
  const [form, setForm] = useState<Form | null>(null);
  const refresh = useCallback(async () => setDrafts(await controller.phoneDrafts()), [controller]);
  useEffect(() => { void refresh(); }, [refresh]);
  if (form && form.kind !== 'photo') {
    return <ChangeForm controller={controller} form={form} rules={state?.kind === 'server' ? state.value.rules : null} onDone={(text) => { setForm(null); onNotice(text); reload(); void refresh(); }} onCancel={() => setForm(null)} />;
  }
  if (!state || state.kind !== 'server') return <LoadState state={state} onRetry={reload} />;
  const rows: ChangeRow[] = state.value.changes;
  const withdraw = async (row: ChangeRow) => {
    const out = await controller.withdraw(row);
    onNotice(out.kind === 'done' ? t('pf.withdrawn') : out.kind === 'offline' ? t('pf.needs_connection') : reasonText(t, out.code));
    if (out.kind === 'done') reload();
  };
  return (
    <View style={styles.gap}>
      {drafts.length > 0 ? (
        <Card title={t('pf.drafts.title')}>
          <Body muted>{t('pf.drafts.note')}</Body>
          {drafts.map((d) => (
            <View key={d.id} style={styles.listRow}>
              <Body>{textFor(t, `pf.form.${d.kind}`, 'pf.reason.generic')}</Body>
              <Row>
                <Button label={t('pf.drafts.use')} secondary onPress={() => setForm({ kind: d.kind, entityId: d.entityId, initial: d.proposed, draftId: d.id })} />
                <Button label={t('pf.drafts.delete')} secondary danger onPress={() => void controller.deletePhoneDraft(d.id).then(refresh)} />
              </Row>
            </View>
          ))}
        </Card>
      ) : null}
      <Card title={t('pf.requests.title')}>
        {rows.length === 0 ? <Body muted>{t('pf.requests.empty')}</Body> : rows.map((r) => {
          const chip = changeChip(r);
          return (
            <View key={r.id} style={styles.listRow}>
              <Body>{textFor(t, `pf.form.${r.kind}`, 'pf.reason.generic')}</Body>
              {r.kind === 'photo' ? null : <Body muted>{r.summary}</Body>}
              <Chip label={textFor(t, `pf.chip.${chip.code}`, 'pf.chip.other')} tone={chip.tone} />
              {r.returned && r.returnReason ? <Body>{t('pf.requests.returned', { reason: r.returnReason })}</Body> : null}
              {r.createdAt ? <Body muted>{formatDay(language, r.createdAt.slice(0, 10))}</Body> : null}
              {proof && PROOF_KINDS.includes(r.kind) ? <Button label={t('fl.title')} secondary onPress={() => setFilesFor(filesFor === r.id ? null : r.id)} /> : null}
              {proof && filesFor === r.id ? <ProofSection proof={proof} ownerType="hrm.change_requests" ownerId={r.id} canAdd={r.status === 'submitted'} sensitive /> : null}
              {r.canResend && r.kind !== 'photo' ? <Button label={t('pf.requests.resend')} secondary onPress={() => setForm({ kind: r.kind as ChangeKind, entityId: null, initial: r.proposed, draftId: null, again: { id: r.id, rowVersion: r.rowVersion } })} /> : null}
              {r.status === 'submitted' && r.instanceId ? <Button label={t('pf.requests.withdraw')} secondary onPress={() => void withdraw(r)} /> : null}
            </View>
          );
        })}
      </Card>
    </View>
  );
}

const styles = StyleSheet.create({
  gap: { gap: theme.scale.space3 },
  row: { flexDirection: 'row', alignItems: 'center', gap: theme.scale.space2, flexWrap: 'wrap' },
  listRow: { gap: theme.scale.space1, paddingVertical: theme.scale.space1 },
  input: { borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, padding: theme.scale.space3, fontSize: theme.scale.fontSizeMd },
  bad: { borderWidth: theme.scale.focusWidth },
  photo: { width: theme.scale.space8 * 2.5, height: theme.scale.space8 * 2.5, borderRadius: theme.scale.radiusControl },
});
