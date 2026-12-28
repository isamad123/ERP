// A new letter type (slice S1.99; FR-HRM-DOC-04, -05, R-3044): its code, its names, whether it is approved or made at once for the employee, and the events it belongs to. The server gives a new type every standard field and no
// pay. The type has no text of its own: the dialog names the code its template needs.
import { useEffect, useEffectEvent, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, RadioGroupField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { lettersApi, type LetterTypeRow } from '../../api/letters';
import { useRefusal } from './letters';

const CODE = /^[a-z0-9_]{1,40}$/;

export default function NewLetterType({ types, onClose }: { types: LetterTypeRow[]; onClose: () => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const events = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, retry: false });
  const [en, setEn] = useState('');
  const [ur, setUr] = useState('');
  const [code, setCode] = useState('');
  const [how, setHow] = useState('approval');
  const [kinds, setKinds] = useState<string[]>([]);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<unknown>(null);
  const trimmed = code.trim();
  const taken = types.some((x) => x.code.toLowerCase() === trimmed.toLowerCase());
  const codeError = trimmed === '' ? null : !CODE.test(trimmed) ? t('letters.type.code.bad') : taken ? t('letters.type.code.taken') : null;
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const field = (name: string) => { const key = fields[name]?.[0]; return key ? server(key) ?? key : null; };
  const words = !problem ? null : problem instanceof ApiProblem && problem.key === CANCELLED ? t(CANCELLED) : unclear(problem) ? t('letters.type.unsure') : refusal(problem);
  const ready = en.trim() !== '' && trimmed !== '' && codeError === null;
  const finish = () => { toast.success(t('letters.type.added', { code: `letter_${trimmed}` })); onClose(); };
  const unsure = useRef(false); // an answer was lost: once the list is read again, the type that was sent is known by its code, name, way and events (R-3175)
  const onRead = useEffectEvent(() => {
    const it = unsure.current ? types.find((x) => x.code === trimmed) : undefined;
    if (it && it.label.en === en.trim() && it.needsApproval === (how === 'approval') && it.selfService === (how === 'self') && [...it.eventKinds].sort().join() === [...kinds].sort().join()) finish();
  });
  useEffect(() => { onRead(); }, [types]);
  const save = async () => {
    if (!ready || busy) return;
    setBusy(true);
    setProblem(null);
    try {
      await lettersApi.addType({ code: trimmed, label: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, needsApproval: how === 'approval', selfService: how === 'self', eventKinds: kinds, isActive: true });
      finish();
    } catch (e) { unsure.current ||= unclear(e); setProblem(e); } finally { setBusy(false); void client.invalidateQueries({ queryKey: ['hrm', 'letter-types'] }); }
  };
  return (
    <Dialog title={t('letters.type.add')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('letters.dialog.cancel')}</Button><Button variant="primary" isPending={busy} isDisabled={!ready} onPress={() => { void save(); }}>{t('letters.type.add')}</Button></>)}>
      <form className="erp-stack" noValidate onSubmit={(e) => { e.preventDefault(); void save(); }}>
        <TextField label={t('letters.type.en')} isRequired maxLength={200} value={en} onChange={setEn} error={field('label')} />
        <TextField label={t('letters.type.ur')} maxLength={200} value={ur} onChange={setUr} />
        <TextField label={t('letters.type.code')} help={t('letters.type.code.help')} isRequired isCode maxLength={40} value={code} onChange={setCode} error={codeError ?? field('code')} />
        <RadioGroupField label={t('letters.type.how')} value={how} onChange={setHow} options={['approval', 'direct', 'self'].map((x) => ({ id: x, label: t(`letters.type.how.${x}` as 'letters.type.how.self') }))} />
        {events.data && (
          <fieldset className="erp-fieldset">
            <legend className="erp-label">{t('letters.type.events')}</legend>
            <p className="erp-help">{t('letters.type.events.help')}</p>
            {events.data.kinds.map((k) => <CheckboxField key={k.code} label={k.name[lang] ?? k.name.en ?? k.code} isSelected={kinds.includes(k.code)} onChange={(on) => setKinds(on ? [...kinds, k.code] : kinds.filter((x) => x !== k.code))} />)}
          </fieldset>)}
        {events.isError && <Banner tone="info">{t('letters.type.events.none')}</Banner>}
        <Banner tone="info">{t('letters.type.template', { code: `letter_${trimmed || '…'}` })}</Banner>
        {words && <Banner tone="danger">{words}</Banner>}
        <button type="submit" hidden aria-hidden="true" tabIndex={-1} />
      </form>
    </Dialog>
  );
}
