// The letter that belongs to an event on an employee's timeline (slice S1.99; FR-HRM-DOC-04, -08, R-3045): a confirmation, a transfer. The button names the letter the server would make, which is the first active type that lists
// the kind of event; a letter of the event that was not cancelled is shown instead of a second one. The draft is finished under Letters.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, Link, RadioGroupField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { lettersApi } from '../../api/letters';
import { useShell } from '../../shell/context';
import { LETTERS_KEY, typeName, useRefusal } from './letters';

const LETTERS_PATH = '/people/letters';

interface Event { id: string; kind: string; status: string; replacedBy?: string | null }

/** Shown to somebody who may make letters in the company; nothing for everybody else. */
export default function EventLetter({ event, employmentId, companyId }: { event: Event; employmentId: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [making, setMaking] = useState(false);
  const allowed = can('hrm.employee_letters.create', companyId) && can('hrm.employee_letters.read', companyId);
  const types = useQuery({ queryKey: ['hrm', 'letter-types'], queryFn: ({ signal }) => lettersApi.types(signal), enabled: allowed, retry: false });
  const letters = useQuery({ queryKey: [...LETTERS_KEY, 'employment', employmentId], queryFn: ({ signal }) => lettersApi.list({ employmentId }, signal), enabled: allowed, retry: false });
  if (!types.data || !letters.data) return null;
  const letter = letters.data.items.find((l) => l.sourceId === event.id && l.status !== 'cancelled');
  if (letter) return <p>{t('letters.event.made', { type: typeName({ label: letter.typeLabel, code: letter.letterType }, lang), state: t(`letters.status.${letter.status}` as MessageKey) })} <Link href={LETTERS_PATH}>{t('letters.event.open')}</Link></p>;
  const type = types.data.filter((x) => x.isActive && x.eventKinds.includes(event.kind)).sort((a, b) => (a.code < b.code ? -1 : 1))[0];
  const stands = ['approved', 'effective'].includes(event.status) && !event.replacedBy;
  if (!stands || !type || (type.containsSalary && !can('hrm.pay.compensation.read', companyId))) return null;
  return (
    <>
      <Button variant="quiet" isDisabled={!writable} onPress={() => setMaking(true)}>{t('letters.event.make', { type: typeName(type, lang) })}</Button>
      {making && <MakeDialog eventId={event.id} type={typeName(type, lang)} onClose={() => setMaking(false)} />}
    </>
  );
}

function MakeDialog({ eventId, type, onClose }: { eventId: string; type: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const [language, setLanguage] = useState('en');
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const make = async () => {
    setBusy(true);
    setProblem(null);
    try {
      await lettersApi.fromEvent(eventId, language);
      toast.success(t('letters.event.done', { type }));
      onClose();
    } catch (e) {
      setProblem(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : unclear(e) ? t('letters.event.unsure') : refusal(e));
    } finally {
      setBusy(false);
      void client.invalidateQueries({ queryKey: LETTERS_KEY });
    }
  };
  return (
    <Dialog title={t('letters.event.make', { type })} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('letters.dialog.cancel')}</Button><Button variant="primary" isPending={busy} onPress={() => { void make(); }}>{t('letters.draft.create')}</Button></>)}>
      <div className="erp-stack">
        <p>{t('letters.event.help')}</p>
        <RadioGroupField label={t('letters.draft.language')} value={language} onChange={setLanguage} options={[{ id: 'en', label: t('letters.language.en') }, { id: 'ur', label: t('letters.language.ur') }]} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
