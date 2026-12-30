// The PIN of the shared check-in screen on the person's own page (slice G21, R-3403, R-3407; FR-HRM-ATT-01), and the PIN fields the shared screen uses too. A PIN lives in the state of the open form only and is
// forgotten with every answer. The fields do not invite the browser to save it: a shared screen must not learn anybody's PIN.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, TextField, useToast } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { pinsApi } from '../../api/attendance-pins';
import { StaleNote, useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import './attendance-messages';
import './attendance-pin.css';

const LONGEST = 12;
/** Digits of an Urdu or Arabic keyboard as the ordinary ones: numbers, codes and PINs are kept in those (R-3836). */
export const plainDigits = (text: string) => text.replace(/[\u0660-\u0669\u06F0-\u06F9]/g, (d) => String(d.charCodeAt(0) % 16));
const digits = (text: string) => plainDigits(text).replace(/\D/g, '');

export function PinField({ label, help, error, value, onChange, isOptional = false }: { label: string; help?: string | undefined; error?: string | null; isOptional?: boolean; value: string; onChange: (value: string) => void }) {
  return <TextField label={label} help={help} error={error} isRequired={!isOptional} type="password" inputMode="numeric" autoComplete="one-time-code" maxLength={LONGEST} value={value} onChange={(v) => onChange(digits(v))} />;
}

/** A new PIN typed twice. `ready` says whether both are there and the same; the rules are the server's. */
export function useNewPin(shortest: number) {
  const { t } = useText();
  const [pin, setPin] = useState('');
  const [again, setAgain] = useState('');
  const [checked, setChecked] = useState(false);
  const different = pin !== again;
  return {
    pin,
    again,
    clear: () => { setPin(''); setAgain(''); setChecked(false); },
    /** Says what is missing; true when the PIN may be sent. */
    check: () => { setChecked(true); return pin.length >= shortest && !different; },
    fields: (
      <>
        <PinField label={t('att.pin.new')} help={t('att.pin.rules', { count: shortest })} value={pin} onChange={setPin} error={checked && pin.length < shortest ? t('att.pin.short', { count: shortest }) : null} />
        <PinField label={t('att.pin.again')} value={again} onChange={setAgain} error={checked && different ? t('att.pin.different') : null} />
      </>
    ),
  };
}

export default function OwnPinCard({ company }: { company: string | null }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const state = useQuery({ queryKey: ['hrm', 'attendance', 'own-pin', company], queryFn: ({ signal }) => pinsApi.own(company, signal) });
  const own = state.data;
  if (!own?.applies) return null;
  const date = own.neededFrom ? formatDate(own.neededFrom, lang, 'UTC', numbers) : null;
  return (
    <section className="erp-card erp-stack erp-pin-card" aria-labelledby="own-pin">
      <h2 id="own-pin">{t('att.pin.title')}</h2>
      <StaleNote query={state} />
      {own.hasPin
        ? <p>{t('att.pin.has', { time: formatDateTime(own.chosenAt ?? '', lang, timeZone, numbers) })}</p>
        : <Banner tone="warning" title={date ? t('att.pin.neededFrom', { date }) : t('att.pin.needed')}>{null}</Banner>}
      <OwnPinForm key={company} company={company} hasPin={own.hasPin} shortest={own.shortest ?? 0} reread={() => state.refetch()} />
    </section>
  );
}

function OwnPinForm({ company, hasPin, shortest, reread }: { company: string | null; hasPin: boolean; shortest: number; reread: () => Promise<unknown> }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const words = useAnswerWords(t('att.pin.failed'));
  const change = useChange(words, reread);
  const [open, setOpen] = useState(false);
  const form = useNewPin(shortest);
  if (!open) return <div><Button variant={hasPin ? 'secondary' : 'primary'} isDisabled={!writable} onPress={() => setOpen(true)}>{t(hasPin ? 'att.pin.change' : 'att.pin.choose')}</Button></div>;
  const close = () => { form.clear(); change.clear(); setOpen(false); };
  const save = () => {
    if (!form.check()) return;
    const { pin } = form;
    void change.run(() => { form.clear(); return pinsApi.chooseOwn(company, pin); }, async () => { setOpen(false); toast.success(t('att.pin.saved')); await reread(); });
  };
  return (
    <div className="erp-stack">
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      {form.fields}
      <div className="erp-row erp-wrap">
        <Button variant="primary" isPending={change.busy} isDisabled={!writable} onPress={save}>{t('att.pin.save')}</Button>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('att.pin.cancel')}</Button>
      </div>
    </div>
  );
}
