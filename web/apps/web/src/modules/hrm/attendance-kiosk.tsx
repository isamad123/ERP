// Attendance kiosk (slice S1.27a Build item 4; FR-HRM-ATT-01): a shared screen signed in as a station user. The employee types a badge or PIN number and chooses in or out; the server finds the person from the
// mapping (R-155: without a PIN the number alone identifies the person). G21 (R-3403 to R-3407): while the company asks for a PIN the person types their own as well, or chooses one with a start code from HR.
// The screen forgets the number, the PIN and the name a few seconds after the answer, so the next person sees nothing of the last. A PIN stands in the state of this page only, never in a query or a mutation,
// and is gone with every answer; what somebody typed and left is gone after half a minute.
import { useEffect, useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, PageHeader, SelectField, TextField } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { attendanceApi, newKey } from '../../api/attendance';
import { pinsApi } from '../../api/attendance-pins';
import { ApiProblem } from '../../api/client';
import { useAnswerWords } from '../../app/answer';
import { companyName, useShell } from '../../shell/context';
import { ScreenAccountNote, directionKey, useRefusal } from './attendance-parts';
import { PinField, plainDigits, useNewPin } from './attendance-pin';
import './attendance-messages';

const FORGET_AFTER_MS = 8000;
const READ_AFTER_MS = 15000; // an answer that also says from when a PIN is needed
const LEFT_AFTER_MS = 30000;
const PIN_REQUIRED = 'errors.hrm.attendance.kiosk_pin_required';

type Note = { tone: 'success' | 'warning' | 'danger'; text: string; more?: string };

export default function KioskScreen() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { can, writable, me, activeCompany } = useShell();
  const refusal = useRefusal();
  useDocumentTitle(t('att.kiosk.title'));
  const lang = locale === 'ur' ? 'ur' : 'en';
  const allowed = can('hrm.attendance.kiosk');
  const [company, setCompany] = useState<string | null>(activeCompany?.id ?? me.companies[0]?.id ?? null);
  const [badge, setBadge] = useState('');
  const [pin, setPin] = useState('');
  const [message, setMessage] = useState<Note | null>(null);
  const [busy, setBusy] = useState<'in' | 'out' | null>(null);
  const [choosing, setChoosing] = useState(false);
  const running = useRef(false);
  const key = useRef<{ of: string; value: string } | null>(null); // kept for a repeat of the same check-in only (R-3835)
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  // Asked again every minute: the screen stays open for days, and a company may switch the PIN on or off meanwhile. The server decides at every check-in whatever this says.
  const rule = useQuery({ queryKey: ['hrm', 'attendance', 'kiosk', company], queryFn: ({ signal }) => pinsApi.kiosk(company ?? '', signal), enabled: allowed && !!company, refetchInterval: 60_000 });
  const mode = rule.data?.pin ?? 'off';
  const asks = mode === 'changeover' || mode === 'required';
  const clear = () => { setBadge(''); setPin(''); setMessage(null); key.current = null; };
  const forgetIn = (ms: number) => { if (timer.current) clearTimeout(timer.current); timer.current = setTimeout(clear, ms); };
  useEffect(() => () => { if (timer.current) clearTimeout(timer.current); }, []);
  const typed = (set: (v: string) => void) => (v: string) => { forgetIn(LEFT_AFTER_MS); set(v); };
  const punch = async (direction: 'in' | 'out') => {
    if (running.current) return;
    running.current = true;
    setBusy(direction);
    const of = `${company ?? ''}/${badge.trim()}/${direction}`;
    if (key.current?.of !== of) key.current = { of, value: newKey() };
    try {
      const result = await attendanceApi.kioskPunch(company ?? '', badge.trim(), direction, key.current.value, asks ? pin : undefined);
      const time = formatDateTime(result.punch.eventAt, lang, timeZone, numbers);
      const from = result.pinNeededFrom;
      setMessage({ tone: from ? 'warning' : 'success', text: t('att.kiosk.done', { name: result.firstName, direction: t(directionKey(result.punch.direction)), time }),
        ...(from ? { more: t('att.kiosk.noPin', { date: formatDate(from, lang, 'UTC', numbers) }) } : {}) });
      key.current = null;
      setBadge('');
      forgetIn(from ? READ_AFTER_MS : FORGET_AFTER_MS);
    } catch (error) {
      if (!(error instanceof ApiProblem) || error.status !== 0) key.current = null; // a lost answer keeps the key, so the same check-in is recorded once
      setMessage({ tone: 'danger', text: refusal(error) });
      forgetIn(LEFT_AFTER_MS);
      if (error instanceof ApiProblem && error.key === PIN_REQUIRED) await rule.refetch();
    } finally {
      setPin('');
      setBusy(null);
      running.current = false;
    }
  };
  if (!allowed) return <div className="erp-page"><PageHeader title={t('att.kiosk.title')} /><EmptyState title={t('att.denied')} /></div>;
  const options = me.companies.map((c) => ({ id: c.id, label: companyName(c, lang) }));
  const ready = !!company && badge.trim().length > 0 && writable && busy === null && (mode !== 'required' || pin.length > 0);
  return (
    <div className="erp-page">
      <PageHeader title={t('att.kiosk.title')} description={t(asks ? 'att.kiosk.description.pin' : 'att.kiosk.description')} />
      <div className="erp-stack">
        <ScreenAccountNote />
        {message && <Banner tone={message.tone} title={message.text}>{message.more ?? null}</Banner>}
        {options.length > 1 && <SelectField label={t('att.company')} options={options} value={company} onChange={(v) => { clear(); setChoosing(false); setCompany(v); }} />}
        {choosing && asks && company
          ? <ChooseWithCode key={company} company={company} shortest={rule.data?.shortest ?? 0} close={(note) => { clear(); setChoosing(false); if (note) { setMessage({ tone: 'success', text: note }); forgetIn(READ_AFTER_MS); } }} />
          : (
            <>
              <TextField label={t(asks ? 'att.kiosk.number' : 'att.kiosk.badge')} value={badge} onChange={typed((v) => setBadge(plainDigits(v)))} isCode inputMode="numeric" autoComplete="off" maxLength={40} />
              {asks && <PinField label={t('att.pin.label')} help={mode === 'changeover' ? t('att.kiosk.pin.empty') : undefined} value={pin} onChange={typed(setPin)} isOptional={mode === 'changeover'} />}
              <div className="erp-row erp-wrap">
                <Button variant="primary" isPending={busy === 'in'} isDisabled={!ready} onPress={() => { void punch('in'); }}>{t('att.checkIn')}</Button>
                <Button variant="secondary" isPending={busy === 'out'} isDisabled={!ready} onPress={() => { void punch('out'); }}>{t('att.checkOut')}</Button>
                <Button variant="quiet" onPress={clear}>{t('att.kiosk.clear')}</Button>
              </div>
              {asks && <div><Button variant="quiet" isDisabled={!writable || busy !== null} onPress={() => { clear(); setChoosing(true); }}>{t('att.kiosk.haveCode')}</Button></div>}
            </>
          )}
      </div>
    </div>
  );
}

/** Choosing a PIN with the start code HR gave: it registers no time. Left alone for a minute, everything typed is gone. */
function ChooseWithCode({ company, shortest, close }: { company: string; shortest: number; close: (note?: string) => void }) {
  const { t } = useText();
  const words = useAnswerWords(t('att.pin.failed'));
  const [number, setNumber] = useState('');
  const [code, setCode] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const running = useRef(false);
  const form = useNewPin(shortest);
  const leave = useRef(close);
  leave.current = close;
  useEffect(() => {
    if (busy) return undefined;
    const left = setTimeout(() => leave.current(), 2 * LEFT_AFTER_MS);
    return () => clearTimeout(left);
  }, [number, code, form.pin, form.again, busy]);
  const save = async () => {
    if (!form.check() || running.current) return;
    running.current = true;
    setBusy(true);
    setProblem(null);
    const { pin } = form;
    form.clear();
    try {
      await pinsApi.chooseAtKiosk(company, number.trim(), code, pin);
      close(t('att.kiosk.chosen'));
    } catch (error) {
      setProblem(error instanceof ApiProblem && error.status === 0 ? t('att.kiosk.unsure') : words(error));
    } finally {
      running.current = false;
      setBusy(false);
    }
  };
  return (
    <section className="erp-card erp-stack erp-pin-card" aria-labelledby="kiosk-choose">
      <h2 id="kiosk-choose">{t('att.kiosk.choose')}</h2>
      <p className="erp-muted">{t('att.kiosk.choose.body')}</p>
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      <TextField label={t('att.kiosk.number')} isRequired value={number} onChange={(v) => setNumber(plainDigits(v))} isCode inputMode="numeric" autoComplete="off" maxLength={40} />
      <TextField label={t('att.kiosk.code')} isRequired value={code} onChange={(v) => setCode(plainDigits(v))} isCode inputMode="numeric" autoComplete="off" maxLength={12} />
      {form.fields}
      <div className="erp-row erp-wrap">
        <Button variant="primary" isPending={busy} isDisabled={!number.trim() || !code.trim()} onPress={() => { void save(); }}>{t('att.pin.save')}</Button>
        <Button variant="quiet" isDisabled={busy} onPress={() => close()}>{t('att.pin.cancel')}</Button>
      </div>
    </section>
  );
}
