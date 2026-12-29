// The salary structure of a hire from an offer, chosen by its name (G15, R-3466, R-3528; FR-HRM-REC-11): HR hires, a payroll manager approves the pay. A structure the offer does not fit into says why,
// and when none fits the page says who can help. Used by the hire page and, after a refused request, from the offer.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, SelectField, Skeleton } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { canAskPay, offerHireApi, type HirePrefill, type PayState, type StructureChoice } from '../../api/employee-offer';
import { useAnswerWords, useChange } from '../../app/answer';
import { IsoDateField, nameOf } from './employee-pickers';
import './employees-messages';

export function OfferStructureField({ structures, value, onChange, error }: { structures: StructureChoice[]; value: string; onChange: (id: string) => void; error?: string | null }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const fit = structures.filter((s) => !s.problem);
  const others = structures.filter((s) => s.problem);
  return (
    <div className="erp-stack">
      <p>{t('emp.offer.pay.intro')}</p>
      {fit.length === 0
        ? <Banner tone="warning" title={t(structures.length === 0 ? 'emp.offer.pay.noStructures' : 'emp.offer.pay.noneFits')}>{t('emp.offer.pay.help')}</Banner>
        : <SelectField label={t('emp.field.structure')} isRequired options={fit.map((s) => ({ id: s.id, label: nameOf(s.name, lang, s.code), detail: s.code }))} value={value} onChange={onChange} error={error ?? null} />}
      {others.length > 0 && (
        <details>
          <summary>{t('emp.offer.pay.others')}</summary>
          <ul>{others.map((s) => <li key={s.id}><bdi>{nameOf(s.name, lang, s.code)}</bdi>: {server(s.problem ?? '')}</li>)}</ul>
        </details>
      )}
    </div>
  );
}

/** Another salary change of the person stands in the way: said before anything is sent, with the day the pay of the offer starts instead (R-3574). */
export function LaterPayField({ pay, value, onChange, error }: { pay: NonNullable<HirePrefill['pay']>; value: string; onChange: (day: string) => void; error?: string | null }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  if (!pay.later) return null;
  return (
    <div className="erp-stack">
      <Banner tone="warning" title={t('emp.offer.later')}>
        {pay.laterFrom ? t('emp.offer.later.from', { date: formatDate(`${pay.laterFrom}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) }) : t('emp.offer.later.help')}
      </Banner>
      <IsoDateField label={t('emp.field.payFrom')} isRequired value={value} onChange={onChange} error={error ?? null} />
    </div>
  );
}

/** Asks payroll for the pay again, with the same or another structure. `state` is what the offer says now: after an answer that did not come it is read again, and a request that is there is not sent twice (R-3575). */
export default function AskPayAgain({ offerId, state, onClose }: { offerId: string; state: PayState | null; onClose: () => void }) {
  const { t } = useText();
  const client = useQueryClient();
  const prefill = useQuery({ queryKey: ['hrm', 'offer-hire', offerId], queryFn: ({ signal }) => offerHireApi.prefill(offerId, null, signal), gcTime: 0 });
  const [structure, setStructure] = useState('');
  const [from, setFrom] = useState('');
  const change = useChange(useAnswerWords(t('emp.error.generic')), async () => { await Promise.all([prefill.refetch(), client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] })]); });
  const pay = prefill.data?.pay;
  const open = canAskPay(state);
  const send = () => change.run(() => offerHireApi.askPay(offerId, { hire: null, structureId: structure, reasonCode: null, payFrom: pay?.later ? from : null, rowVersion: prefill.data?.rowVersion ?? 0 }),
    async () => { await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); onClose(); });
  return (
    <Dialog title={t('emp.offer.askAgain')} isOpen onOpenChange={(v) => { if (!v && !change.busy) onClose(); }}
      actions={() => (open ? <Button variant="primary" isPending={change.busy} isDisabled={structure === '' || (!!pay?.later && from === '')} onPress={() => { void send(); }}>{t('emp.offer.ask')}</Button> : <Button onPress={onClose}>{t('emp.offer.close')}</Button>)}>
      {prefill.isPending && <Skeleton lines={3} />}
      {prefill.isError && <ErrorPanel message={t('emp.error.load')} />}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      {!open && <Banner tone="info">{t('emp.offer.asked')}</Banner>}
      {open && pay && <OfferStructureField structures={pay.structures} value={structure} onChange={setStructure} />}
      {open && pay && <LaterPayField pay={pay} value={from} onChange={setFrom} />}
    </Dialog>
  );
}
